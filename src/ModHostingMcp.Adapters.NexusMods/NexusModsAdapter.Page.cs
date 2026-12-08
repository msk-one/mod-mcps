using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ModHostingMcp.Core.Models;

namespace ModHostingMcp.Adapters.NexusMods;

/// <summary>
/// Mod page actions: read the live description and gallery, diff a local BBCode file against the
/// live description, and replace the description and summary through PATCH /v3/mods/{id}.
/// Image uploads to the gallery are not in the v3 API, so they stay on the website.
/// </summary>
public sealed partial class NexusModsAdapter
{
    private const int SummaryMaxLength = 350;

    internal static IReadOnlyList<SiteActionDescriptor> PageActions { get; } =
    [
        new()
        {
            Name = "get_mod_page",
            Description = "Read a mod page through GET /v3/games/{game_domain}/mods/{mod_id} and GraphQL v2: the description as editor BBCode, the summary, live_sha256 (a fingerprint of both), and the gallery images with titles and URLs. Works without an API key for public mods.",
            IsMutating = false,
            SupportsDryRun = false,
            Parameters =
            [
                new() { Name = "game_domain", Type = "string", Required = true, Description = "Game domain slug from the page URL (e.g. skyrimspecialedition)." },
                new() { Name = "mod_id", Type = "string", Required = true, Description = "The mod number from the page URL (game-scoped ID, e.g. 12604)." },
                new() { Name = "output_path", Type = "string", Required = false, Description = "Write the description BBCode to this file instead of returning it inline." }
            ]
        },
        new()
        {
            Name = "diff_mod_description",
            Description = "Compare a local BBCode description with the live one, ignoring the line breaks the Nexus editor adds or drops around block tags. Read-only.",
            IsMutating = false,
            SupportsDryRun = false,
            Parameters =
            [
                new() { Name = "game_domain", Type = "string", Required = true, Description = "Game domain slug." },
                new() { Name = "mod_id", Type = "string", Required = true, Description = "The mod number from the page URL." },
                new() { Name = "local_path", Type = "string", Required = true, Description = "Path to the local BBCode description." }
            ]
        },
        new()
        {
            Name = "update_mod_description",
            Description = "Replace the mod page description and/or summary via PATCH /v3/mods/{id}. A dry run reads the live page and returns the diff and live_sha256, a fingerprint of the live description and summary. A live run needs that live_sha256 as expected_live_sha256 and stops if either field changed since, so edits made on the website are never overwritten unseen.",
            IsMutating = true,
            SupportsDryRun = true,
            Parameters =
            [
                new() { Name = "game_domain", Type = "string", Required = true, Description = "Game domain slug." },
                new() { Name = "mod_id", Type = "string", Required = true, Description = "The mod number from the page URL." },
                new() { Name = "local_path", Type = "string", Required = false, Description = "Path to the BBCode description to publish. Give this or 'description'." },
                new() { Name = "description", Type = "string", Required = false, Description = "BBCode description to publish, inline." },
                new() { Name = "summary", Type = "string", Required = false, Description = "New short summary, up to 350 characters. Omit to leave it as it is." },
                new() { Name = "expected_live_sha256", Type = "string", Required = false, Description = "live_sha256 from the dry run you reviewed. Required when dry_run is false." }
            ]
        }
    ];

    [GeneratedRegex(@"\{\{\s*img:[^}]*\}\}")]
    private static partial Regex UnfilledPlaceholder();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"^[a-z0-9]+$")]
    private static partial Regex GameDomainPattern();

    private async Task<SiteActionResult> GetModPageActionAsync(JsonElement parameters, CancellationToken ct)
    {
        var gameDomain = RequireParam(parameters, "game_domain");
        var modId = RequireParam(parameters, "mod_id");
        var outputPath = GetOptionalParam(parameters, "output_path");

        var page = await FetchModPageAsync(gameDomain, modId, ct);
        string? writtenTo = null;
        if (!string.IsNullOrWhiteSpace(outputPath))
        {
            writtenTo = Path.GetFullPath(outputPath);
            Directory.CreateDirectory(Path.GetDirectoryName(writtenTo)!);
            await File.WriteAllTextAsync(writtenTo, page.Description, new UTF8Encoding(false), ct);
        }

        var gallery = new List<object>();
        if (page.Data.TryGetProperty("gallery_images", out var images) && images.ValueKind == JsonValueKind.Array)
        {
            foreach (var image in images.EnumerateArray())
            {
                gallery.Add(new { id = GetString(image, "id"), title = GetString(image, "title"), url = GetString(image, "url") });
            }
        }

        return new SiteActionResult
        {
            Site = SiteId,
            Action = "get_mod_page",
            Success = true,
            DryRun = false,
            Summary = $"Read '{page.Name}' ({page.UniqueId}): description {page.Description.Length:N0} characters, {gallery.Count} gallery images."
                + (writtenTo is null ? string.Empty : $" Description written to {writtenTo}."),
            Data = JsonSerializer.SerializeToElement(new
            {
                mod_id = page.UniqueId,
                game_scoped_id = modId,
                name = page.Name,
                summary = page.Summary,
                version = GetString(page.Data, "version"),
                status = GetString(page.Data, "status"),
                web_url = $"https://www.nexusmods.com/{gameDomain}/mods/{modId}",
                live_sha256 = page.Sha256,
                description_bbcode = writtenTo is null ? page.Description : null,
                description_path = writtenTo,
                primary_image = GetNestedString(page.Data, "primary_image", "url"),
                gallery_images = gallery
            })
        };
    }

    private async Task<SiteActionResult> DiffModDescriptionActionAsync(JsonElement parameters, CancellationToken ct)
    {
        var gameDomain = RequireParam(parameters, "game_domain");
        var modId = RequireParam(parameters, "mod_id");
        var local = await ReadLocalDescriptionAsync(parameters, ct);

        var page = await FetchModPageAsync(gameDomain, modId, ct);
        var diff = NexusBbCode.Diff(page.Description, local);

        return new SiteActionResult
        {
            Site = SiteId,
            Action = "diff_mod_description",
            Success = true,
            DryRun = false,
            Summary = diff.Equivalent
                ? "The local description renders the same as the live one."
                : $"Live and local differ: {diff.LinesRemoved} live lines not in the local file, {diff.LinesAdded} local lines not on the live page.",
            Data = JsonSerializer.SerializeToElement(new { mod_id = page.UniqueId, live_sha256 = page.Sha256, diff })
        };
    }

    private async Task<SiteActionResult> UpdateModDescriptionActionAsync(JsonElement parameters, bool dryRun, CancellationToken ct)
    {
        var gameDomain = RequireParam(parameters, "game_domain");
        var modId = RequireParam(parameters, "mod_id");
        var expectedSha = GetOptionalParam(parameters, "expected_live_sha256")?.Trim().ToLowerInvariant();

        var hasDescription = !string.IsNullOrWhiteSpace(GetOptionalParam(parameters, "local_path"))
            || !string.IsNullOrWhiteSpace(GetOptionalParam(parameters, "description"));
        var local = hasDescription ? await ReadLocalDescriptionAsync(parameters, ct) : null;

        string? summary = null;
        if (GetOptionalParam(parameters, "summary") is { } rawSummary)
        {
            summary = Whitespace().Replace(rawSummary, " ").Trim();
            if (summary.Length is 0 or > SummaryMaxLength)
            {
                throw new ArgumentException($"summary must be 1 to {SummaryMaxLength} characters once whitespace is collapsed (got {summary.Length}).");
            }
        }

        if (local is null && summary is null)
        {
            throw new ArgumentException("Nothing to update: pass 'local_path', 'description' or 'summary'.");
        }

        if (!dryRun && string.IsNullOrWhiteSpace(expectedSha))
        {
            throw new ArgumentException("expected_live_sha256 is required for a live update. Run with dry_run=true, review the diff, and pass its live_sha256.");
        }

        var page = await FetchModPageAsync(gameDomain, modId, ct);
        var diff = local is null ? null : NexusBbCode.Diff(page.Description, local);
        var changeDescription = diff is { Equivalent: false };

        if (dryRun)
        {
            var parts = new List<string>();
            if (diff is not null)
            {
                parts.Add(changeDescription
                    ? $"replace the description ({diff.LinesRemoved} lines out, {diff.LinesAdded} lines in)"
                    : "leave the description as it is (it already renders the same)");
            }
            if (summary is not null)
            {
                parts.Add("set the summary");
            }

            return new SiteActionResult
            {
                Site = SiteId,
                Action = "update_mod_description",
                Success = true,
                DryRun = true,
                Summary = $"[DRY RUN] Would {string.Join(" and ", parts)} on '{page.Name}' via PATCH /v3/mods/{page.UniqueId}. To apply, run again with dry_run=false and expected_live_sha256={page.Sha256}.",
                Data = JsonSerializer.SerializeToElement(new { mod_id = page.UniqueId, live_sha256 = page.Sha256, summary, diff })
            };
        }

        if (!string.Equals(page.Sha256, expectedSha, StringComparison.Ordinal))
        {
            return new SiteActionResult
            {
                Site = SiteId,
                Action = "update_mod_description",
                Success = false,
                DryRun = false,
                Summary = $"Not updated: the live description or summary changed since the dry run (expected {expectedSha}, found {page.Sha256}). Someone edited the page; run diff_mod_description or a new dry run and review before publishing.",
                Data = JsonSerializer.SerializeToElement(new { mod_id = page.UniqueId, live_sha256 = page.Sha256, diff })
            };
        }

        if (!changeDescription && summary is null)
        {
            return new SiteActionResult
            {
                Site = SiteId,
                Action = "update_mod_description",
                Success = true,
                DryRun = false,
                Summary = "Nothing sent: the live description already renders the same as the local one.",
                Data = JsonSerializer.SerializeToElement(new { mod_id = page.UniqueId, live_sha256 = page.Sha256 })
            };
        }

        await _v3.EditModAsync(page.UniqueId, new NexusEditModRequest
        {
            Description = changeDescription ? local : null,
            Summary = summary
        }, RequireApiKey(), ct);

        var after = await FetchModPageAsync(gameDomain, modId, ct);
        var verified = !changeDescription || NexusBbCode.RenderEquivalent(after.Description, local!);
        var warnings = verified
            ? Array.Empty<string>()
            : ["Nexus accepted the update, but the description read back differs from the local file. Run diff_mod_description to see where."];

        return new SiteActionResult
        {
            Site = SiteId,
            Action = "update_mod_description",
            Success = true,
            DryRun = false,
            Summary = $"Updated '{page.Name}' ({(changeDescription ? "description" : string.Empty)}{(changeDescription && summary is not null ? " and " : string.Empty)}{(summary is not null ? "summary" : string.Empty)})."
                + (verified ? " The live description now matches the local file." : string.Empty),
            Data = JsonSerializer.SerializeToElement(new
            {
                mod_id = page.UniqueId,
                previous_sha256 = page.Sha256,
                live_sha256 = after.Sha256,
                verified,
                diff
            }),
            Warnings = warnings
        };
    }

    private async Task<ModPage> FetchModPageAsync(string gameDomain, string modId, CancellationToken ct)
    {
        var root = await _v3.GetModPageAsync(gameDomain, modId, _credentials.GetSecret(NexusModsOptions.ApiKeyEnvVar), ct);
        var data = root.TryGetProperty("data", out var d) ? d : root;
        var raw = GetString(data, "description") ?? string.Empty;
        var uniqueId = GetString(data, "id")
            ?? throw new InvalidDataException($"Nexus Mods returned no mod id for '{gameDomain}/{modId}'.");

        // v3 does not return the summary, so it comes from GraphQL v2. The fingerprint covers both
        // fields, so an edit to either one on the website between a dry run and a live run is caught.
        var summary = await FetchSummaryAsync(gameDomain, modId, ct);

        return new ModPage(
            data.Clone(),
            uniqueId,
            GetString(data, "name") ?? $"Mod {modId}",
            NexusBbCode.FromStored(raw),
            summary,
            NexusBbCode.Sha256Hex(raw + "\u0000" + summary));
    }

    private async Task<string> FetchSummaryAsync(string gameDomain, string modId, CancellationToken ct)
    {
        if (!GameDomainPattern().IsMatch(gameDomain) || !modId.All(char.IsAsciiDigit))
        {
            throw new ArgumentException($"Unexpected game_domain or mod_id: '{gameDomain}/{modId}'. Use the slug and number from the page URL.");
        }

        var query = $"query {{ legacyModsByDomain(ids: [{{gameDomain: \"{gameDomain}\", modId: {modId}}}]) {{ nodes {{ summary }} }} }}";
        using var req = new HttpRequestMessage(HttpMethod.Post, _options.V2GraphQlUrl);
        if (_credentials.GetSecret(NexusModsOptions.ApiKeyEnvVar) is { Length: > 0 } apiKey)
        {
            req.Headers.Add("apikey", apiKey);
        }
        req.Headers.Add("Accept", "application/json");
        req.Headers.UserAgent.ParseAdd(_options.UserAgent);
        req.Content = JsonContent.Create(new { query });

        using var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Nexus GraphQL v2 summary lookup failed ({(int)resp.StatusCode}): {body}");
        }

        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.TryGetProperty("data", out var gqlData)
            && gqlData.TryGetProperty("legacyModsByDomain", out var mods)
            && mods.TryGetProperty("nodes", out var nodes)
            && nodes.ValueKind == JsonValueKind.Array
            && nodes.GetArrayLength() > 0)
        {
            return GetString(nodes[0], "summary") ?? string.Empty;
        }

        throw new InvalidDataException($"Nexus GraphQL v2 returned no mod for '{gameDomain}/{modId}', so its summary could not be checked: {body}");
    }

    private static async Task<string> ReadLocalDescriptionAsync(JsonElement parameters, CancellationToken ct)
    {
        var path = GetOptionalParam(parameters, "local_path");
        var inline = GetOptionalParam(parameters, "description");
        if (!string.IsNullOrWhiteSpace(path) && !string.IsNullOrWhiteSpace(inline))
        {
            throw new ArgumentException("Pass either 'local_path' or 'description', not both.");
        }

        string text;
        if (!string.IsNullOrWhiteSpace(path))
        {
            var full = Path.GetFullPath(path);
            if (!File.Exists(full))
            {
                throw new FileNotFoundException($"Description file not found: '{full}'.", full);
            }
            text = await File.ReadAllTextAsync(full, ct);
        }
        else
        {
            text = inline ?? throw new ArgumentException("Missing required parameter 'local_path' or 'description'.");
        }

        text = text.Replace("\r\n", "\n");
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new ArgumentException("The description is empty. Nexus rejects a blank description.");
        }

        if (UnfilledPlaceholder().Match(text) is { Success: true } placeholder)
        {
            throw new ArgumentException($"The description still has an unfilled image placeholder ('{placeholder.Value}'). Publish the built file, not the source.");
        }

        return text;
    }

    private sealed record ModPage(JsonElement Data, string UniqueId, string Name, string Description, string Summary, string Sha256);
}
