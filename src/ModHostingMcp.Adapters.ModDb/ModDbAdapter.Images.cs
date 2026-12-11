using System.Text.Json;
using HtmlAgilityPack;
using ModHostingMcp.Core.Models;

namespace ModHostingMcp.Adapters.ModDb;

/// <summary>Adds images to a mod's image gallery through ModDB's image form, one post per image.</summary>
public sealed partial class ModDbAdapter
{
    private const string MediaFormName = "mediaform";
    private const int ImageNameMaxLength = 80;
    private const int ImageSummaryMaxLength = 2000;
    private static readonly string[] ImageExtensions = ["jpg", "jpeg", "png", "gif"];

    private sealed record ImageRequest(string Path, string Title, string Summary);

    private async Task<SiteActionResult> AddImagesAsync(JsonElement parameters, bool dryRun, CancellationToken ct)
    {
        const string action = "add_images";
        var slug = RequireParam(parameters, "mod_slug");
        var tags = Blank(GetOptionalParam(parameters, "tags")) ?? string.Empty;
        var images = ReadImageRequests(parameters);
        var addUrl = $"{_options.BaseUrl}/mods/{Uri.EscapeDataString(slug)}/images/add";
        var galleryUrl = $"{_options.BaseUrl}/mods/{Uri.EscapeDataString(slug)}/images";

        SiteActionResult Result(bool success, string text, IReadOnlyList<string> warnings, object? data = null) => new()
        {
            Site = SiteId,
            Action = action,
            Success = success,
            DryRun = dryRun,
            Summary = text,
            Data = data is null ? null : JsonSerializer.SerializeToElement(data),
            Warnings = warnings
        };

        var cookie = _credentials.GetSecret(ModDbOptions.SessionCookieEnvVar);
        if (cookie is null)
        {
            return Result(false,
                $"Adding images on ModDB needs a signed-in session. Set {ModDbOptions.SessionCookieEnvVar} to the freeman cookie from your browser.", []);
        }

        return await GuardWriteAsync(async () =>
        {
            var (session, member) = await OpenSessionAsync(cookie, ct);
            var form = await LoadFormAsync(session, addUrl, MediaFormName, $"add images to {slug}", ct);
            var problems = new List<string>();
            foreach (var field in new[] { "formhash", "filedata[]", "name", "summary", "tags", "media" })
            {
                if (form.Fields.All(f => f.Name != field))
                {
                    problems.Add($"The image form has no '{field}' field. ModDB may have changed the page.");
                }
            }

            ThrowIfProblems(problems);

            if (tags.Length > 0)
            {
                CheckText(form, "tags", tags, 400, problems);
            }

            // A rerun after an unclear answer must not add the same image twice: skip titles the gallery already has.
            var existing = await ReadGalleryTitlesAsync(session, galleryUrl, ct);
            var toAdd = new List<ImageRequest>();
            var skipped = new List<string>();
            foreach (var image in images)
            {
                if (existing.Contains(image.Title))
                {
                    skipped.Add(image.Title);
                    continue;
                }

                if (image.Title.Length > ImageNameMaxLength)
                {
                    problems.Add($"The title '{image.Title}' is {image.Title.Length} characters; ModDB allows at most {ImageNameMaxLength}.");
                }

                if (image.Summary.Length > ImageSummaryMaxLength)
                {
                    problems.Add($"The description of '{image.Title}' is {image.Summary.Length} characters; ModDB allows at most {ImageSummaryMaxLength}.");
                }

                CheckFile($"image '{image.Title}'", image.Path, (0, ImageExtensions), problems);
                toAdd.Add(image);
            }

            if (toAdd.Select(i => i.Title).Distinct(StringComparer.OrdinalIgnoreCase).Count() != toAdd.Count)
            {
                problems.Add("Two images have the same title. Give each image its own title.");
            }

            ThrowIfProblems(problems);

            var warnings = skipped.Select(t => $"Skipped '{t}': the gallery already has an image with this title.").ToList();
            var planned = toAdd.Select(i => new { title = i.Title, summary = i.Summary, file = Path.GetFileName(i.Path) }).ToList();
            if (dryRun)
            {
                return Result(true,
                    $"[DRY RUN] Signed in to ModDB as '{member}'. Would add {toAdd.Count} image(s) to '{slug}' through the image form, one post each" +
                    (skipped.Count > 0 ? $", and skip {skipped.Count} the gallery already has." : ".") +
                    " To apply, run again with dry_run=false.",
                    warnings, new { mod_slug = slug, gallery_url = galleryUrl, images = planned, skipped });
            }

            var added = new List<string>();
            foreach (var image in toAdd)
            {
                // Each post needs the formhash of its own page load.
                var pageForm = added.Count == 0 ? form : await LoadFormAsync(session, addUrl, MediaFormName, $"add images to {slug}", ct);
                var posted = WithOverrides(pageForm.RoundTripValues(),
                [
                    new("name", image.Title),
                    new("summary", image.Summary),
                    new("tags", tags)
                ]);
                var outcome = await PostFormAsync(session, pageForm, posted, [new ModDbFilePart("filedata[]", image.Path)], ct);
                var reading = ReadPost(outcome, new PostWording(
                    Form: $"image form for '{image.Title}'",
                    NothingDone: "That image was not added.",
                    Unsure: "That image may or may not have been added.",
                    CheckUrl: galleryUrl,
                    CheckFor: string.Empty,
                    Thing: "image",
                    AfterCheck: "; a rerun skips titles the gallery already has"));
                if (reading.Failure is { } failure)
                {
                    var done = added.Count == 0 ? "No image was added before it." : $"Added before it: {string.Join(", ", added)}.";
                    return Result(false, $"{failure} {done}", [.. warnings, .. outcome.Errors],
                        new { mod_slug = slug, gallery_url = galleryUrl, added, failed = image.Title });
                }

                if (reading.AwaitingWarning is { } awaiting && !warnings.Contains(awaiting))
                {
                    warnings.Add(awaiting);
                }

                added.Add(image.Title);
            }

            return Result(true, $"Added {added.Count} image(s) to '{slug}' on ModDB as '{member}': {galleryUrl}", warnings,
                new { mod_slug = slug, gallery_url = galleryUrl, added, skipped });
        }, (text, details) => Result(false, text, details));
    }

    private static List<ImageRequest> ReadImageRequests(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("images", out var list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() == 0)
        {
            throw new ArgumentException("Pass 'images': a list of { path, title, description }.");
        }

        var result = new List<ImageRequest>();
        foreach (var item in list.EnumerateArray())
        {
            string? Str(string name) =>
                item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                    ? Blank(v.GetString())
                    : null;

            var path = Str("path") ?? throw new ArgumentException("Every image needs a 'path'.");
            var title = Str("title") ?? throw new ArgumentException($"The image '{path}' needs a 'title'; ModDB requires a name for each image.");
            result.Add(new ImageRequest(Path.GetFullPath(path), title, Str("description") ?? string.Empty));
        }

        return result;
    }

    /// <summary>Titles of the images the mod's gallery lists (its first page).</summary>
    private async Task<HashSet<string>> ReadGalleryTitlesAsync(ModDbSession session, string galleryUrl, CancellationToken ct)
    {
        var page = await session.GetAsync(galleryUrl, ct);
        if ((int)page.Status is < 200 or >= 300)
        {
            throw new ModDbWriteException(
                $"ModDB returned HTTP {(int)page.Status} for '{galleryUrl}', so the check for images already added could not run. Nothing was sent.");
        }

        var doc = new HtmlDocument();
        doc.LoadHtml(page.Html);
        var path = new Uri(galleryUrl).AbsolutePath.TrimEnd('/') + "/";
        var titles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in doc.DocumentNode.SelectNodes("//a[@title]") ?? Enumerable.Empty<HtmlNode>())
        {
            var href = a.GetAttributeValue("href", string.Empty);
            if (href.StartsWith(path, StringComparison.OrdinalIgnoreCase) && !href.Contains("/add", StringComparison.OrdinalIgnoreCase))
            {
                titles.Add(System.Net.WebUtility.HtmlDecode(a.GetAttributeValue("title", string.Empty)).Trim());
            }
        }

        return titles;
    }
}
