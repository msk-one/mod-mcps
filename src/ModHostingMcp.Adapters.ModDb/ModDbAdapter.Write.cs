using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using ModHostingMcp.Core.Models;
using ModHostingMcp.Core.Services;

namespace ModHostingMcp.Adapters.ModDb;

/// <summary>
/// A ModDB write that stopped before anything was posted: an expired session, a changed page,
/// or values the form would refuse. <see cref="Problems"/> lists each refused value.
/// </summary>
public sealed class ModDbWriteException(string message, IReadOnlyList<string>? problems = null)
    : InvalidOperationException(message)
{
    public IReadOnlyList<string> Problems { get; } = problems ?? [];
}

/// <summary>A file to send as one part of a form post.</summary>
internal sealed record ModDbFilePart(string FieldName, string Path);

/// <summary>
/// Writes through ModDB's own web forms with a signed-in session. Every flow follows the same steps:
/// open a session (signed-in check), load the form (fresh formhash), check every value against the
/// form's limits, then on a live run upload if needed, post the round-tripped form with overrides and
/// read the result page.
/// </summary>
public sealed partial class ModDbAdapter
{
    internal const string SessionExpiredMessage =
        "ModDB session expired or not signed in; sign in again and update MODDB_FREEMAN_COOKIE";

    private const string FileFormName = "downloadsform";
    private const int FileNameMaxLength = 80;
    private const int FileSummaryMaxLength = 1000;
    private const long LocalUploadCeilingBytes = 30_000_000_000;

    private static readonly IReadOnlyDictionary<string, string> FileCategoryAliases =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["main"] = "2",
            ["patch"] = "4",
            ["update"] = "4",
            ["server"] = "5",
            ["optional"] = "24",
            ["miscellaneous"] = "24"
        };

    private async Task<PublishReleaseResult> PublishReleaseLiveAsync(
        PublishReleaseRequest request, string cookie, bool dryRun, CancellationToken ct)
    {
        var slug = ResolveSlug(request.Target);
        var addUrl = $"{_options.BaseUrl}/mods/{Uri.EscapeDataString(slug)}/downloads/add";
        var mode = dryRun ? "dry_run" : "live_web";
        var archiveUrl = Blank(request.ArchiveUrl);
        ArchiveInspection? archive = null;

        PublishReleaseResult Failed(string summary, IReadOnlyList<string> warnings) => new()
        {
            Site = SiteId,
            Success = false,
            DryRun = dryRun,
            Mode = mode,
            Version = request.Version,
            ArchiveSha256 = archive?.Sha256Hex,
            ArchiveSizeBytes = archive?.SizeBytes,
            WebUrl = addUrl,
            Summary = summary,
            Warnings = warnings
        };

        return await GuardWriteAsync(async () =>
        {
            // One session per run, so every request of the run shares the pacing.
            var (session, member) = await OpenSessionAsync(cookie, ct);
            var name = Blank(request.FileDisplayName)
                       ?? $"{await ReadModNameAsync(session, slug, ct)} {request.Version}";

            // The form is loaded last: the upload and the post must use the hash of this page load.
            var form = await LoadFormAsync(session, addUrl, FileFormName, $"add files to {slug}", ct);

            var problems = new List<string>();
            var notes = new List<string>();
            var summary = ChooseFileSummary(form, request.FileDescription, request.ChangelogMarkdown, problems, notes) ?? string.Empty;
            var description = string.IsNullOrWhiteSpace(request.ChangelogMarkdown)
                ? string.Empty
                : ModDbHtml.FromMarkdown(request.ChangelogMarkdown);

            var category = ResolveFileCategory(form, request.Category, problems);
            CheckText(form, "name", name, FileNameMaxLength, problems,
                "Set a shorter file_display_name.");
            var preview = CheckPreviewImage(request.PreviewImagePath, form, problems);
            var uploadUrl = form.UploadUrl;
            if (uploadUrl is null)
            {
                problems.Add("The add-file page has no upload URL, so the build cannot be sent. ModDB may have changed the page.");
            }

            if (archiveUrl is not null)
            {
                CheckArchiveUrl(archiveUrl, problems);
            }
            else if (CheckFile("archive", request.ArchivePath, FileLimit(form, "filedata"), problems))
            {
                if (new FileInfo(request.ArchivePath).Length > LocalUploadCeilingBytes)
                {
                    problems.Add("Files over 30 GB must be uploaded from a URL; pass archive_url.");
                }
            }

            if (archiveUrl is null && File.Exists(request.ArchivePath))
            {
                archive = await _stager.InspectArchiveAsync(request.ArchivePath, ct);
            }

            ThrowIfProblems(problems);

            var overrides = new List<KeyValuePair<string, string>>
            {
                new("name", name),
                new("summary", summary),
                new("description", description),
                new("category", category!),
                new("datechoose", "0")
            };

            var categoryText = form.Fields.First(f => f.Name == "category").Options.First(o => o.Value == category).Text;
            var source = archiveUrl is null
                ? $"Upload '{Path.GetFileName(request.ArchivePath)}' ({archive!.SizeBytes:N0} bytes) to {uploadUrl!.Host}."
                : $"Ask {uploadUrl!.Host} to fetch {archiveUrl}, then wait until ModDB has the whole file.";
            var steps = new List<string>
            {
                $"Signed in to ModDB as '{member}'; loaded the add-file form for '{slug}'.",
                source,
                $"Post the add-file form to {form.Action} with name '{name}', category {category} ({categoryText}), " +
                $"a {summary.Length}-character summary, a {description.Length}-character HTML description, " +
                $"preview image '{Path.GetFileName(preview)}', release now, and the form's current tags and links.",
                "Read the result page and report the new file's address."
            };

            if (dryRun)
            {
                return new PublishReleaseResult
                {
                    Site = SiteId,
                    Success = true,
                    DryRun = true,
                    Mode = mode,
                    Version = request.Version,
                    ArchiveSha256 = archive?.Sha256Hex,
                    ArchiveSizeBytes = archive?.SizeBytes,
                    WebUrl = addUrl,
                    Summary = $"[DRY RUN] Signed in to ModDB as '{member}'. Every value fits the add-file form for '{slug}'. " +
                              "Running with dry_run=false loads a fresh form, uploads the build and posts the form.",
                    PlannedSteps = steps,
                    Warnings = notes
                };
            }

            var uploadedName = await UploadArchiveAsync(uploadUrl!, form, archiveUrl, request.ArchivePath, ct);
            overrides.Add(new("filedataUp", uploadedName));

            var outcome = await PostFormAsync(
                session, form, WithOverrides(form.RoundTripValues(), overrides), [new ModDbFilePart("logo", preview!)], ct);

            if (!outcome.Success && outcome.Refused)
            {
                return Failed(
                    $"ModDB did not accept the add-file form: {string.Join(" ", outcome.Errors)} " +
                    "Nothing was published. Run again to load a fresh form and upload again.",
                    [.. outcome.Errors, .. notes]) with { PlannedSteps = steps };
            }

            if (!outcome.Success)
            {
                // The result page was not recognized, so the file may exist. Running again blindly could add a second entry.
                var downloadsUrl = $"{_options.BaseUrl}/mods/{Uri.EscapeDataString(slug)}/downloads";
                return Failed(
                    $"ModDB's answer to the add-file form was not recognized: {string.Join(" ", outcome.Errors)} The file may or may not have been created. " +
                    $"Check {downloadsUrl} for '{name}' before running again.",
                    [.. outcome.Errors, .. notes]) with { PlannedSteps = steps, WebUrl = downloadsUrl };
            }

            var fileSlug = SlugAfter(outcome.FinalUrl, "downloads");
            var warnings = new List<string>(notes);
            if (outcome.AwaitingAuthorisation)
            {
                warnings.Add("ModDB shows the file as awaiting authorisation; it appears publicly once ModDB staff approve it.");
            }

            if (fileSlug is null)
            {
                warnings.Add($"ModDB accepted the form but the result page '{outcome.FinalUrl}' does not name the new file.");
            }

            return new PublishReleaseResult
            {
                Site = SiteId,
                Success = true,
                DryRun = false,
                Mode = mode,
                Version = request.Version,
                ModFileId = fileSlug,
                ArchiveSha256 = archive?.Sha256Hex,
                ArchiveSizeBytes = archive?.SizeBytes,
                WebUrl = outcome.FinalUrl.ToString(),
                Summary = $"Published '{name}' to ModDB as '{member}': {outcome.FinalUrl}",
                PlannedSteps = steps,
                Warnings = warnings
            };
        }, Failed);
    }

    // ---- Post a changelog as a news article ----

    private const string ArticleFormName = "articlesform";
    private const int ArticleNameMaxLength = 100;
    private const int ArticleSummaryMaxLength = 500;

    private async Task<ModMutationResult> PostChangelogLiveAsync(
        UpdateChangelogRequest request, string cookie, bool dryRun, CancellationToken ct)
    {
        var slug = ResolveSlug(request.Target);
        var addUrl = $"{_options.BaseUrl}/mods/{Uri.EscapeDataString(slug)}/articles/add";
        var mode = dryRun ? "dry_run" : "live_web";

        ModMutationResult Failed(string summary, IReadOnlyList<string> warnings) => new()
        {
            Site = SiteId,
            Operation = "update_changelog",
            Success = false,
            DryRun = dryRun,
            Mode = mode,
            WebUrl = addUrl,
            Summary = summary,
            Warnings = warnings
        };

        return await GuardWriteAsync(async () =>
        {
            var (session, member) = await OpenSessionAsync(cookie, ct);
            var modName = await ReadModNameAsync(session, slug, ct);

            // The form is loaded last so the post uses the newest hash.
            var form = await LoadFormAsync(session, addUrl, ArticleFormName, $"post news on {slug}", ct);

            var problems = new List<string>();
            var notes = new List<string>();
            var markdown = request.ChangelogMarkdown ?? string.Empty;

            var (_, nameMax) = TextRange(form, "name", ArticleNameMaxLength);
            var name = $"{modName} {request.Version}".Trim();
            if (name.Length > nameMax)
            {
                var cut = name.LastIndexOf(' ', nameMax);
                name = (cut > 0 ? name[..cut] : name[..nameMax]).TrimEnd();
                notes.Add($"The article title was shortened to '{name}' to fit ModDB's {nameMax} character limit.");
            }

            var (_, summaryMax) = TextRange(form, "summary", ArticleSummaryMaxLength);
            var summary = ModDbHtml.PlainText(markdown, summaryMax);
            CheckText(form, "summary", summary, ArticleSummaryMaxLength, problems, "Write a longer changelog.");
            var description = ModDbHtml.FromMarkdown(markdown);
            if (description.Length == 0)
            {
                problems.Add("The changelog is empty; ModDB requires an article description.");
            }

            var preview = CheckPreviewImage(request.PreviewImagePath, form, problems, manifestApplies: false);
            ThrowIfProblems(problems);

            var steps = new List<string>
            {
                $"Signed in to ModDB as '{member}'; loaded the news form for '{slug}'.",
                $"Post the news form to {form.Action} with type News, title '{name}', a {summary.Length}-character summary, " +
                $"a {description.Length}-character HTML description, preview image '{Path.GetFileName(preview)}', " +
                "release everywhere, and the form's current tags and links.",
                "Read the result page and report the new article's address."
            };

            if (dryRun)
            {
                return new ModMutationResult
                {
                    Site = SiteId,
                    Operation = "update_changelog",
                    Success = true,
                    DryRun = true,
                    Mode = mode,
                    ResourceId = slug,
                    WebUrl = addUrl,
                    Summary = $"[DRY RUN] Signed in to ModDB as '{member}'. Every value fits the news form for '{slug}'. " +
                              "Running with dry_run=false loads a fresh form and posts the article.",
                    PlannedSteps = steps,
                    Warnings = notes
                };
            }

            var overrides = new List<KeyValuePair<string, string>>
            {
                new("type", "1"),
                new("name", name),
                new("summary", summary),
                new("description", description),
                new("datechoose", "0")
            };
            var outcome = await PostFormAsync(
                session, form, WithOverrides(form.RoundTripValues(), overrides), [new ModDbFilePart("logo", preview!)], ct);

            if (!outcome.Success && outcome.Refused)
            {
                return Failed(
                    $"ModDB did not accept the news form: {string.Join(" ", outcome.Errors)} " +
                    "Nothing was posted. Run again to load a fresh form.",
                    [.. outcome.Errors, .. notes]) with { PlannedSteps = steps };
            }

            if (!outcome.Success)
            {
                // A repeat could publish a second public news item, so the user checks first.
                var articlesUrl = $"{_options.BaseUrl}/mods/{Uri.EscapeDataString(slug)}/articles";
                return Failed(
                    $"ModDB's answer to the news form was not recognized: {string.Join(" ", outcome.Errors)} The article may or may not exist. " +
                    $"Check {articlesUrl} for '{name}' before running again.",
                    [.. outcome.Errors, .. notes]) with { PlannedSteps = steps, WebUrl = articlesUrl };
            }

            var articleSlug = SlugAfter(outcome.FinalUrl, "news");
            var warnings = new List<string>(notes);
            if (outcome.AwaitingAuthorisation)
            {
                warnings.Add("ModDB shows the article as awaiting authorisation; it appears publicly once ModDB staff approve it.");
            }

            if (articleSlug is null)
            {
                warnings.Add($"ModDB accepted the form but the result page '{outcome.FinalUrl}' does not name the new article.");
            }

            return new ModMutationResult
            {
                Site = SiteId,
                Operation = "update_changelog",
                Success = true,
                DryRun = false,
                Mode = mode,
                ResourceId = articleSlug,
                WebUrl = outcome.FinalUrl.ToString(),
                Summary = $"Posted '{name}' to ModDB news as '{member}': {outcome.FinalUrl}",
                PlannedSteps = steps,
                Warnings = warnings
            };
        }, Failed);
    }

    // ---- Update the mod page ----

    private const string ModFormName = "modsform";
    private const int ModSummaryMaxLength = 1000;
    private const int ChangePreviewLength = 400;

    private async Task<SiteActionResult> UpdateModPageAsync(JsonElement parameters, bool dryRun, CancellationToken ct)
    {
        const string action = "update_mod_page";
        var slug = RequireParam(parameters, "mod_slug");
        var descriptionPath = Blank(GetOptionalParam(parameters, "description_path"));
        var summary = GetOptionalParam(parameters, "summary");
        var hasSummary = !string.IsNullOrWhiteSpace(summary);
        var expected = Blank(GetOptionalParam(parameters, "expected_form_sha256"))?.ToLowerInvariant();
        if (descriptionPath is null && !hasSummary)
        {
            throw new ArgumentException("Nothing to update: pass 'description_path' or 'summary'.");
        }

        var editUrl = $"{_options.BaseUrl}/mods/{Uri.EscapeDataString(slug)}/edit";
        var pageUrl = $"{_options.BaseUrl}/mods/{Uri.EscapeDataString(slug)}";

        SiteActionResult Failed(string text, IReadOnlyList<string> warnings, object? data = null) => new()
        {
            Site = SiteId,
            Action = action,
            Success = false,
            DryRun = dryRun,
            Summary = text,
            Data = data is null ? null : JsonSerializer.SerializeToElement(data),
            Warnings = warnings
        };

        if (!dryRun && expected is null)
        {
            return Failed(
                "expected_form_sha256 is required for a live update. Do a dry run first (dry_run=true), review the changes, and pass its form_sha256.", []);
        }

        var cookie = _credentials.GetSecret(ModDbOptions.SessionCookieEnvVar);
        if (cookie is null)
        {
            return Failed(
                $"Editing a ModDB page needs a signed-in session. Set {ModDbOptions.SessionCookieEnvVar} to the freeman cookie from your browser.", []);
        }

        return await GuardWriteAsync(async () =>
        {
            var (session, member) = await OpenSessionAsync(cookie, ct);
            var form = await LoadFormAsync(session, editUrl, ModFormName, $"edit {slug}", ct);
            var fingerprint = form.Fingerprint();

            if (!dryRun && !string.Equals(fingerprint, expected, StringComparison.Ordinal))
            {
                return Failed(
                    $"Not updated: the ModDB edit form changed since the dry run (expected {expected}, found {fingerprint}). " +
                    "Someone edited the page on the website. Run a new dry run, review the changes and pass its form_sha256.",
                    [], new { form_sha256 = fingerprint });
            }

            var problems = new List<string>();
            string? newDescription = null;
            if (descriptionPath is not null)
            {
                var full = Path.GetFullPath(descriptionPath);
                if (!File.Exists(full))
                {
                    problems.Add($"The description file '{full}' does not exist.");
                }
                else
                {
                    var markdown = await File.ReadAllTextAsync(full, ct);
                    if (string.IsNullOrWhiteSpace(markdown))
                    {
                        problems.Add($"The description file '{full}' is empty.");
                    }
                    else
                    {
                        newDescription = ModDbHtml.FromMarkdown(markdown);
                    }
                }
            }

            if (hasSummary)
            {
                CheckText(form, "summary", summary!, ModSummaryMaxLength, problems);
            }

            if (newDescription is not null && form.Fields.All(f => f.Name != "description"))
            {
                problems.Add("The ModDB form has no 'description' field. ModDB may have changed the page.");
            }

            ThrowIfProblems(problems);

            var current = (string Field) => form.Fields.FirstOrDefault(f => f.Name == Field)?.Values.FirstOrDefault() ?? string.Empty;
            var overrides = new List<KeyValuePair<string, string>>();
            var changes = new List<object>();
            void Plan(string field, string? after)
            {
                if (after is null || string.Equals(current(field), after, StringComparison.Ordinal))
                {
                    return;
                }

                overrides.Add(new(field, after));
                changes.Add(new { field, before = Preview(current(field)), after = Preview(after) });
            }

            Plan("description", newDescription);
            Plan("summary", hasSummary ? summary : null);

            var modName = current("name");
            var fields = string.Join(" and ", overrides.Select(o => o.Key));
            var data = new { mod_slug = slug, web_url = pageUrl, form_sha256 = fingerprint, changes };

            if (dryRun)
            {
                return new SiteActionResult
                {
                    Site = SiteId,
                    Action = action,
                    Success = true,
                    DryRun = true,
                    Summary = overrides.Count == 0
                        ? $"[DRY RUN] Signed in to ModDB as '{member}'. Nothing would change on '{modName}': the page already has these values. form_sha256={fingerprint}"
                        : $"[DRY RUN] Signed in to ModDB as '{member}'. Would update the {fields} of '{modName}' through its edit form and send every other field back unchanged. " +
                          $"To apply, run again with dry_run=false and expected_form_sha256={fingerprint}.",
                    Data = JsonSerializer.SerializeToElement(data)
                };
            }

            if (overrides.Count == 0)
            {
                return new SiteActionResult
                {
                    Site = SiteId,
                    Action = action,
                    Success = true,
                    DryRun = false,
                    Summary = $"Nothing sent: '{modName}' already has these values.",
                    Data = JsonSerializer.SerializeToElement(data)
                };
            }

            // The edit form's image inputs are sent as nothing, so the existing images stay.
            var outcome = await PostFormAsync(session, form, WithOverrides(form.RoundTripValues(), overrides), [], ct);
            if (!outcome.Success && outcome.Refused)
            {
                return Failed(
                    $"ModDB did not accept the edit form: {string.Join(" ", outcome.Errors)} Nothing was changed.",
                    outcome.Errors, data);
            }

            if (!outcome.Success)
            {
                return Failed(
                    $"ModDB's answer to the edit form was not recognized: {string.Join(" ", outcome.Errors)} The page may or may not have been changed. " +
                    $"Check {pageUrl} before running again; if it changed, start from a new dry run.",
                    outcome.Errors, data);
            }

            var warnings = new List<string>();
            if (outcome.AwaitingAuthorisation)
            {
                warnings.Add("ModDB shows the change as awaiting authorisation; it appears publicly once ModDB staff approve it.");
            }

            return new SiteActionResult
            {
                Site = SiteId,
                Action = action,
                Success = true,
                DryRun = false,
                Summary = $"Updated the {fields} of '{modName}' on ModDB as '{member}': {pageUrl}",
                Data = JsonSerializer.SerializeToElement(data),
                Warnings = warnings
            };
        }, (text, details) => Failed(text, details));
    }

    /// <summary>Shortens a value for the change list; the comparison itself always uses the full value.</summary>
    private static string Preview(string value) =>
        value.Length <= ChangePreviewLength ? value : value[..ChangePreviewLength] + $"... ({value.Length:N0} characters in all)";

    // ---- Shared steps for the form-based writes ----

    /// <summary>
    /// Runs a write and turns the expected stops (expired session, refused values, a challenge page, a failed
    /// upload) into a failed result built by <paramref name="failed"/> from a summary and a list of details,
    /// so a multi-site publish keeps the other sites' results. Network errors and cancellation still throw.
    /// </summary>
    private static async Task<T> GuardWriteAsync<T>(Func<Task<T>> run, Func<string, IReadOnlyList<string>, T> failed)
    {
        try
        {
            return await run();
        }
        catch (ModDbWriteException ex)
        {
            return failed(ex.Message, ex.Problems);
        }
        catch (ModDbChallengeException ex)
        {
            return failed(ex.Message, []);
        }
        catch (ModDbUploadException ex)
        {
            return failed($"{ex.Message} Nothing was published.", []);
        }
    }

    /// <summary>Opens the session for one operation and confirms a member is signed in.</summary>
    private async Task<(ModDbSession Session, string Member)> OpenSessionAsync(string cookie, CancellationToken ct)
    {
        var session = new ModDbSession(_http, _options, cookie);
        var member = await session.GetSignedInMemberAsync(ct);
        return member is null ? throw new ModDbWriteException(SessionExpiredMessage) : (session, member);
    }

    /// <summary>Reads the mod's display name from its page, through the operation's session.</summary>
    private async Task<string> ReadModNameAsync(ModDbSession session, string slug, CancellationToken ct)
    {
        var url = $"{_options.BaseUrl}/mods/{Uri.EscapeDataString(slug)}";
        EnsureRobotsAllowed(url);
        var page = await session.GetAsync(url, ct);
        if ((int)page.Status is < 200 or >= 300)
        {
            throw new ModDbWriteException($"ModDB returned HTTP {(int)page.Status} for '{url}'. Check modSlug under targets.moddb.");
        }

        return ModDbHtmlParser.ParseModPage(page.Html, slug, page.FinalUrl.ToString()).Name;
    }

    /// <summary>
    /// GETs a form page and parses the named form. ModDB answers 200 with a permission notice and no form
    /// both when the session has lapsed and when the member may not do this; the page's search box tells
    /// them apart. <paramref name="deniedAction"/> completes "this account cannot ...", e.g. "add files to my-mod".
    /// </summary>
    private async Task<ModDbForm> LoadFormAsync(ModDbSession session, string url, string formName, string deniedAction, CancellationToken ct)
    {
        EnsureRobotsAllowed(url);
        var page = await session.GetAsync(url, ct);
        if ((int)page.Status is < 200 or >= 300)
        {
            throw new ModDbWriteException($"ModDB returned HTTP {(int)page.Status} for '{page.FinalUrl}'.");
        }

        var form = ModDbForm.Parse(page.Html, page.FinalUrl, formName);
        if (form is null)
        {
            var member = ModDbSession.ParseSignedInMember(page.Html);
            throw new ModDbWriteException(member is null
                ? SessionExpiredMessage
                : $"Signed in to ModDB as {member}, but this account cannot {deniedAction}.");
        }

        if (form.FormHash.Length == 0)
        {
            throw new ModDbWriteException($"The ModDB form on '{page.FinalUrl}' has no formhash. ModDB may have changed the page.");
        }

        var baseUri = new Uri(_options.BaseUrl);
        if (!string.Equals(form.Action.Host, baseUri.Host, StringComparison.OrdinalIgnoreCase))
        {
            throw new ModDbWriteException($"The ModDB form on '{page.FinalUrl}' posts to '{form.Action.Host}', not to {baseUri.Host}. Nothing was sent.");
        }

        return form;
    }

    /// <summary>Uploads the build from disk or from a URL to the form's upload URL; returns the name for filedataUp.</summary>
    private async Task<string> UploadArchiveAsync(Uri uploadUrl, ModDbForm form, string? archiveUrl, string archivePath, CancellationToken ct)
    {
        var client = new ModDbUploadClient(_uploadHttp, _options);
        if (archiveUrl is null)
        {
            return await client.UploadLocalAsync(uploadUrl, archivePath, form.FileLimits, ct);
        }

        // The upload client has no timeout of its own, so bound every request of the URL upload here.
        using var timeout = new CancellationTokenSource(_options.UploadTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try
        {
            return await client.UploadFromUrlAsync(uploadUrl, archiveUrl, linked.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new ModDbUploadException($"ModDB did not finish fetching the file within {_options.UploadTimeout}.");
        }
    }

    /// <summary>Posts the values and files to the form's action through the session and reads the result page.</summary>
    private static async Task<ModDbPostOutcome> PostFormAsync(
        ModDbSession session,
        ModDbForm form,
        IEnumerable<KeyValuePair<string, string>> values,
        IEnumerable<ModDbFilePart> files,
        CancellationToken ct)
    {
        var action = form.Action.ToString();
        EnsureRobotsAllowed(action);
        using var content = BuildFormContent(values, files);
        var page = await session.PostMultipartAsync(action, content, ct);
        return ModDbForm.ParsePostResult(page, form.Name);
    }

    /// <summary>
    /// Replaces values in a round-tripped field list. Each overridden name keeps the position of its first
    /// occurrence and takes all the override's values (repeat a name for several); other occurrences are
    /// dropped. Names the form does not have are appended.
    /// </summary>
    internal static IReadOnlyList<KeyValuePair<string, string>> WithOverrides(
        IReadOnlyList<KeyValuePair<string, string>> roundTrip,
        IReadOnlyList<KeyValuePair<string, string>> overrides)
    {
        var byName = overrides
            .GroupBy(o => o.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var placed = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<KeyValuePair<string, string>>();

        foreach (var pair in roundTrip)
        {
            if (!byName.TryGetValue(pair.Key, out var replacement))
            {
                result.Add(pair);
            }
            else if (placed.Add(pair.Key))
            {
                result.AddRange(replacement);
            }
        }

        foreach (var (name, replacement) in byName)
        {
            if (placed.Add(name))
            {
                result.AddRange(replacement);
            }
        }

        return result;
    }

    /// <summary>Builds the multipart body the way a browser does: quoted part names, no content type on plain fields.</summary>
    internal static MultipartFormDataContent BuildFormContent(
        IEnumerable<KeyValuePair<string, string>> values, IEnumerable<ModDbFilePart> files)
    {
        var content = new MultipartFormDataContent();
        foreach (var (name, value) in values)
        {
            var part = new ByteArrayContent(Encoding.UTF8.GetBytes(value));
            part.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data") { Name = Quote(name) };
            content.Add(part);
        }

        foreach (var file in files)
        {
            var part = new StreamContent(new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true));
            part.Headers.ContentType = new MediaTypeHeaderValue(MediaTypeFor(file.Path));
            part.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
            {
                Name = Quote(file.FieldName),
                FileName = Quote(AsciiFileName(Path.GetFileName(file.Path)))
            };
            content.Add(part);
        }

        return content;
    }

    /// <summary>
    /// Picks the file summary: the file description when it fits the form's summary limits, else the
    /// changelog as plain text when that fits. When neither does, adds one problem naming both sources.
    /// </summary>
    private static string? ChooseFileSummary(
        ModDbForm form, string? fileDescription, string? changelogMarkdown, List<string> problems, List<string> notes)
    {
        if (form.Fields.All(f => f.Name != "summary"))
        {
            problems.Add("The ModDB form has no 'summary' field. ModDB may have changed the page.");
            return null;
        }

        var (min, max) = TextRange(form, "summary", FileSummaryMaxLength);
        var given = Blank(fileDescription);
        if (given is not null && given.Length >= min && given.Length <= max)
        {
            return given;
        }

        var fromChangelog = ModDbHtml.PlainText(changelogMarkdown ?? string.Empty, max);
        var described = given is null ? "is not set" : $"is {given.Length} characters";
        if (fromChangelog.Length >= Math.Max(min, 1))
        {
            notes.Add($"The file description (the manifest summary) {described}, outside ModDB's {min} to {max}, so the file summary comes from the changelog.");
            return fromChangelog;
        }

        problems.Add(
            $"The file summary must be {min} to {max} characters. The file description (the manifest summary) {described}, " +
            $"and the changelog gives {fromChangelog.Length} characters of text. Write a longer manifest summary or changelog.");
        return null;
    }

    /// <summary>The (min, max) length a form allows for a text field: its counter limits, capped by maxlength.</summary>
    private static (int Min, int Max) TextRange(ModDbForm form, string field, int fallbackMax)
    {
        var formField = form.Fields.FirstOrDefault(f => f.Name == field);
        var (min, max) = form.TextLimits.TryGetValue(field, out var limit)
            ? limit
            : (formField?.Required == true ? 1 : 0, formField?.MaxLength ?? fallbackMax);
        if (formField?.MaxLength is { } maxLength)
        {
            max = Math.Min(max, maxLength);
        }

        return (min, max);
    }

    /// <summary>Checks a text value against the form's counter limits and maxlength; adds a problem when it does not fit.</summary>
    private static void CheckText(ModDbForm form, string field, string value, int fallbackMax, List<string> problems, string? hint = null)
    {
        var formField = form.Fields.FirstOrDefault(f => f.Name == field);
        if (formField is null)
        {
            problems.Add($"The ModDB form has no '{field}' field. ModDB may have changed the page.");
            return;
        }

        var (min, max) = TextRange(form, field, fallbackMax);
        var suffix = hint is null ? string.Empty : $" {hint}";
        if (value.Trim().Length == 0 && (min > 0 || formField.Required))
        {
            problems.Add($"The {field} is empty; ModDB requires it.{suffix}");
        }
        else if (value.Length < min)
        {
            problems.Add($"The {field} is {value.Length} characters; ModDB needs {min} to {max}.{suffix}");
        }
        else if (value.Length > max)
        {
            problems.Add($"The {field} is {value.Length} characters; ModDB allows at most {max}.{suffix}");
        }
    }

    /// <summary>Checks the preview image for the form's "logo" field; returns its full path when it is usable.</summary>
    private static string? CheckPreviewImage(string? path, ModDbForm form, List<string> problems, bool manifestApplies = true)
    {
        var given = Blank(path);
        if (given is null)
        {
            problems.Add(manifestApplies
                ? "ModDB needs a preview image here. Pass preview_image_path, or set previewImage under targets.moddb in the manifest."
                : "ModDB needs a preview image for a news article. Pass preview_image_path; this tool does not read the manifest.");
            return null;
        }

        var full = Path.GetFullPath(given);
        return CheckFile("preview image", full, FileLimit(form, "logo"), problems) ? full : null;
    }

    /// <summary>Checks that a local file exists and fits the form's size and extension limits for its field.</summary>
    private static bool CheckFile(string label, string path, (long MaxKb, IReadOnlyList<string> Extensions)? limit, List<string> problems)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            problems.Add($"The {label} '{path}' does not exist.");
            return false;
        }

        var ok = true;
        if (limit is { } l)
        {
            if (l.MaxKb > 0 && info.Length > l.MaxKb * 1024)
            {
                problems.Add($"The {label} '{info.Name}' is {info.Length:N0} bytes; ModDB allows at most {l.MaxKb * 1024:N0} bytes.");
                ok = false;
            }

            var ext = info.Extension.TrimStart('.');
            if (l.Extensions.Count > 0
                && !l.Extensions.Any(e => string.Equals(e.TrimStart('.'), ext, StringComparison.OrdinalIgnoreCase)))
            {
                problems.Add($"The {label} '{info.Name}' has a file type ModDB does not accept here. Allowed: {string.Join(", ", l.Extensions)}.");
                ok = false;
            }
        }

        return ok;
    }

    private static void CheckArchiveUrl(string archiveUrl, List<string> problems)
    {
        if (!Uri.TryCreate(archiveUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            problems.Add($"archive_url '{archiveUrl}' is not an http or https link. ModDB needs a direct download link.");
        }
    }

    private static (long MaxKb, IReadOnlyList<string> Extensions)? FileLimit(ModDbForm form, string field) =>
        form.FileLimits.TryGetValue(field, out var limit) ? limit : null;

    /// <summary>Maps a category name or number to one of the form's file category values.</summary>
    private static string? ResolveFileCategory(ModDbForm form, string? requested, List<string> problems)
    {
        var options = form.Fields.FirstOrDefault(f => f.Name == "category")?.Options
            .Where(o => o.Value.Length > 0)
            .ToList() ?? [];
        var wanted = Blank(requested) ?? "main";
        var value = FileCategoryAliases.TryGetValue(wanted, out var mapped)
            ? mapped
            : wanted.All(char.IsAsciiDigit) ? wanted : null;

        if (value is not null && options.Any(o => o.Value == value))
        {
            return value;
        }

        problems.Add(
            $"Category '{wanted}' is not a ModDB file category on this form. Use main, patch, update, server, optional, " +
            $"miscellaneous or one of the form's numbers: {string.Join(", ", options.Select(o => $"{o.Value} {o.Text}"))}.");
        return null;
    }

    private static void ThrowIfProblems(List<string> problems)
    {
        if (problems.Count > 0)
        {
            throw new ModDbWriteException($"Nothing was sent to ModDB. {string.Join(" ", problems)}", problems);
        }
    }

    /// <summary>The path segment after <paramref name="section"/> in a result URL, such as the file slug after "downloads".</summary>
    internal static string? SlugAfter(Uri url, string section)
    {
        var segments = url.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var i = Array.FindIndex(segments, s => s.Equals(section, StringComparison.OrdinalIgnoreCase));
        if (i < 0 || i + 1 >= segments.Length)
        {
            return null;
        }

        var slug = Uri.UnescapeDataString(segments[i + 1]);
        return slug is "add" or "edit" ? null : slug;
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string Quote(string value) => $"\"{value.Replace("\"", "%22", StringComparison.Ordinal)}\"";

    private static string AsciiFileName(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            sb.Append(c is >= ' ' and <= '~' and not '\\' ? c : '_');
        }

        return sb.ToString();
    }

    private static string MediaTypeFor(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        _ => "application/octet-stream"
    };
}
