using System.Globalization;
using System.Text.Json;
using HtmlAgilityPack;
using ModHostingMcp.Core.Models;

namespace ModHostingMcp.Adapters.ModDb;

/// <summary>Registers a new mod page through ModDB's add-mod form, as the signed-in member.</summary>
public sealed partial class ModDbAdapter
{
    private const int ModNameMaxLength = 80;

    /// <summary>
    /// Named controls of ModDB's add-mod form (read on 2026-12-10). The add is refused when one is missing, as a
    /// sign that ModDB changed the page or its markup could not be read in full.
    /// </summary>
    private static readonly string[] AddModExpectedFields =
    [
        "formhash", "tbd", "year", "month", "day", "genre", "theme", "players", "game", "gamenamer",
        "developer", "developernamer", "homepage", "tags", "name", "summary", "description", "mods"
    ];

    /// <summary>Release states of the add-mod form's "tbd" select.</summary>
    private static readonly IReadOnlyDictionary<string, string> ReleaseStates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["released"] = "0",
        ["early_access"] = "50",
        ["tbd"] = "99"
    };

    private async Task<SiteActionResult> CreateModPageAsync(JsonElement parameters, bool dryRun, CancellationToken ct)
    {
        const string action = "create_mod_page";
        var name = RequireParam(parameters, "name").Trim();
        var summary = RequireParam(parameters, "summary").Trim();
        var gameRequested = RequireParam(parameters, "game").Trim();
        var logoPath = RequireParam(parameters, "logo_path");
        var descriptionPath = Blank(GetOptionalParam(parameters, "description_path"));
        var genre = Blank(GetOptionalParam(parameters, "genre"));
        var theme = Blank(GetOptionalParam(parameters, "theme"));
        var players = Blank(GetOptionalParam(parameters, "players"));
        var developer = Blank(GetOptionalParam(parameters, "developer"));
        var homepage = Blank(GetOptionalParam(parameters, "homepage"));
        var tags = Blank(GetOptionalParam(parameters, "tags"));
        var release = Blank(GetOptionalParam(parameters, "release")) ?? "tbd";
        var releaseDate = Blank(GetOptionalParam(parameters, "release_date"));
        var iconPath = Blank(GetOptionalParam(parameters, "icon_path"));
        var headerPath = Blank(GetOptionalParam(parameters, "header_path"));
        var addUrl = $"{_options.BaseUrl}/mods/add";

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

        var cookie = _credentials.GetSecret(ModDbOptions.SessionCookieEnvVar);
        if (cookie is null)
        {
            return Failed(
                $"Creating a ModDB mod page needs a signed-in session. Set {ModDbOptions.SessionCookieEnvVar} to the freeman cookie from your browser.", []);
        }

        return await GuardWriteAsync(async () =>
        {
            var (session, member) = await OpenSessionAsync(cookie, ct);
            var myModsUrl = $"{_options.BaseUrl}/members/{Uri.EscapeDataString(member)}/mods";
            var form = await LoadFormAsync(session, addUrl, ModFormName, "register a mod", ct);
            var missing = AddModExpectedFields.Where(n => form.Fields.All(f => f.Name != n)).ToList();
            if (missing.Count > 0)
            {
                throw new ModDbWriteException(
                    $"Nothing was sent to ModDB. The add-mod form is missing fields this action fills or sends back: {string.Join(", ", missing)}. " +
                    "ModDB may have changed the page, or its markup could not be read in full.",
                    missing);
            }

            var problems = new List<string>();

            // A rerun after an unclear result must not register the mod twice.
            var existing = await FindMemberModAsync(session, myModsUrl, name, ct);
            if (existing is not null)
            {
                problems.Add($"You already have a ModDB mod named '{name}': {existing}. Edit it with update_mod_page instead of creating another.");
            }

            CheckText(form, "name", name, ModNameMaxLength, problems);
            CheckText(form, "summary", summary, ModSummaryMaxLength, problems);
            if (homepage is not null)
            {
                CheckText(form, "homepage", homepage, 150, problems);
                if (!Uri.TryCreate(homepage, UriKind.Absolute, out var hp) || (hp.Scheme != Uri.UriSchemeHttp && hp.Scheme != Uri.UriSchemeHttps))
                {
                    problems.Add($"The homepage '{homepage}' is not an http or https link.");
                }
            }

            if (tags is not null)
            {
                CheckText(form, "tags", tags, 400, problems);
            }

            string? description = null;
            if (descriptionPath is not null)
            {
                var full = Path.GetFullPath(descriptionPath);
                var markdown = File.Exists(full) ? await File.ReadAllTextAsync(full, ct) : null;
                if (markdown is null)
                {
                    problems.Add($"The description file '{full}' does not exist.");
                }
                else if (string.IsNullOrWhiteSpace(markdown))
                {
                    problems.Add($"The description file '{full}' is empty.");
                }
                else
                {
                    description = ModDbHtml.FromMarkdown(markdown);
                }
            }

            var game = await ResolveGameAsync(session, form, gameRequested, problems, ct);
            var genreOption = ResolveOption(form, "genre", genre, "genre", problems);
            var themeOption = ResolveOption(form, "theme", theme, "theme", problems);
            var playersOption = ResolveOption(form, "players", players, "player mode", problems);
            var developerOption = developer is null
                ? DefaultDeveloper(form)
                : ResolveOption(form, "developer", developer, "developer", problems);

            if (!ReleaseStates.TryGetValue(release, out var releaseState))
            {
                problems.Add($"release '{release}' is not one of: released, early_access, tbd.");
            }

            DateOnly? date = null;
            if (releaseState is "0" or "50")
            {
                if (releaseDate is null)
                {
                    problems.Add($"release '{release}' needs release_date (YYYY-MM-DD).");
                }
                else if (DateOnly.TryParseExact(releaseDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                {
                    date = parsed;
                    if (!HasOption(form, "year", parsed.Year.ToString(CultureInfo.InvariantCulture)))
                    {
                        problems.Add($"ModDB's release year list has no {parsed.Year}.");
                    }
                }
                else
                {
                    problems.Add($"release_date '{releaseDate}' is not a date in the form YYYY-MM-DD.");
                }
            }

            var logo = Path.GetFullPath(logoPath);
            var images = new List<ModDbFilePart>();
            if (CheckFile("logo", logo, FileLimit(form, "logo"), problems))
            {
                images.Add(new ModDbFilePart("logo", logo));
            }

            foreach (var (field, path) in new[] { ("icon", iconPath), ("header", headerPath) })
            {
                if (path is null)
                {
                    continue;
                }

                var full = Path.GetFullPath(path);
                if (CheckFile(field, full, FileLimit(form, field), problems))
                {
                    images.Add(new ModDbFilePart(field, full));
                }
            }

            ThrowIfProblems(problems);

            var overrides = new List<KeyValuePair<string, string>>
            {
                new("name", name),
                new("summary", summary),
                new("game", game!.Value.Id),
                new("genre", genreOption!.Value.Value),
                new("theme", themeOption!.Value.Value),
                new("players", playersOption!.Value.Value),
                new("developer", developerOption!.Value.Value),
                new("tbd", releaseState!)
            };
            if (game.Value.FromSearch)
            {
                // The browser fills the game box when the game is not in the short list.
                overrides.Add(new("gamenamer", game.Value.Name));
            }

            if (description is not null) overrides.Add(new("description", description));
            if (homepage is not null) overrides.Add(new("homepage", homepage));
            if (tags is not null) overrides.Add(new("tags", tags));
            if (date is { } d)
            {
                overrides.Add(new("year", d.Year.ToString(CultureInfo.InvariantCulture)));
                overrides.Add(new("month", d.Month.ToString("00", CultureInfo.InvariantCulture)));
                overrides.Add(new("day", d.Day.ToString(CultureInfo.InvariantCulture)));
            }

            var posted = WithOverrides(form.RoundTripValues(), overrides).ToList();
            if (releaseState == "99")
            {
                // ModDB's page disables the date selects for TBD, so a browser does not send them.
                posted.RemoveAll(p => p.Key is "year" or "month" or "day");
            }

            var data = new
            {
                name,
                summary,
                description_preview = description is null ? null : Preview(description),
                game = new { id = game.Value.Id, name = game.Value.Name },
                genre = genreOption.Value.Text,
                theme = themeOption.Value.Text,
                players = playersOption.Value.Text,
                developer = developerOption.Value.Text,
                release = release.ToLowerInvariant(),
                release_date = date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                homepage,
                tags,
                images = images.Select(i => new { field = i.FieldName, file = Path.GetFileName(i.Path) }).ToList(),
                round_trip_fields = posted.Select(p => p.Key).ToList(),
                check_url = myModsUrl
            };

            if (dryRun)
            {
                return new SiteActionResult
                {
                    Site = SiteId,
                    Action = action,
                    Success = true,
                    DryRun = true,
                    Summary = $"[DRY RUN] Signed in to ModDB as '{member}'. Would register '{name}' for {game.Value.Name} through the add-mod form, " +
                              $"with {images.Count} image(s). New mod pages wait for ModDB staff approval before they appear publicly. " +
                              "To apply, run again with dry_run=false.",
                    Data = JsonSerializer.SerializeToElement(data)
                };
            }

            var outcome = await PostFormAsync(session, form, posted, images, ct);
            var reading = ReadPost(outcome, new PostWording(
                Form: "add-mod form",
                NothingDone: "No mod page was created.",
                Unsure: "The mod page may or may not have been created.",
                CheckUrl: myModsUrl,
                CheckFor: $" for '{name}'",
                Thing: "mod page"));
            if (reading.Failure is { } failure)
            {
                return Failed(failure, outcome.Errors, data);
            }

            var slug = SlugAfter(outcome.FinalUrl, "mods");
            var webUrl = slug is null ? myModsUrl : $"{_options.BaseUrl}/mods/{Uri.EscapeDataString(slug)}";
            var warnings = new List<string>();
            if (reading.AwaitingWarning is { } awaiting)
            {
                warnings.Add(awaiting);
            }

            if (slug is null)
            {
                warnings.Add($"ModDB's answer did not name the new page; find it at {myModsUrl}.");
            }

            return new SiteActionResult
            {
                Site = SiteId,
                Action = action,
                Success = true,
                DryRun = false,
                Summary = $"Registered '{name}' on ModDB as '{member}': {webUrl}",
                Data = JsonSerializer.SerializeToElement(new { mod_slug = slug, web_url = webUrl, request = data }),
                Warnings = warnings
            };
        }, (text, details) => Failed(text, details));
    }

    /// <summary>
    /// Finds the game for the add-mod form: an option of the short list (by value or name), a numeric game id,
    /// or a lookup through ModDB's own game search, the one the form uses when the game is not listed.
    /// </summary>
    private async Task<(string Id, string Name, bool FromSearch)?> ResolveGameAsync(
        ModDbSession session, ModDbForm form, string requested, List<string> problems, CancellationToken ct)
    {
        var listed = (form.Fields.FirstOrDefault(f => f.Name == "game")?.Options ?? [])
            .Where(o => o.Value.Length > 0 && o.Value != "0")
            .ToList();
        foreach (var o in listed)
        {
            if (o.Value == requested || SameName(o.Text, requested))
            {
                return (o.Value, o.Text, false);
            }
        }

        if (requested.All(char.IsAsciiDigit))
        {
            return (requested, requested, true);
        }

        var url = $"{_options.BaseUrl}/html/scripts/autocomplete.php?a=link&p=modsgame&q={Uri.EscapeDataString(requested)}";
        var page = await session.GetAsync(url, ct);
        var found = page.Html
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split('|'))
            .Where(p => p.Length == 2 && p[1].Trim().All(char.IsAsciiDigit) && p[1].Trim().Length > 0)
            .Select(p => (Id: p[1].Trim(), Name: WebUtilityDecode(p[0].Trim())))
            .ToList();

        var exact = found.Where(g => SameName(g.Name, requested)).ToList();
        if (exact.Count == 1)
        {
            return (exact[0].Id, exact[0].Name, true);
        }

        problems.Add(found.Count == 0
            ? $"ModDB's game search found nothing for '{requested}'. Pass the game's name as ModDB lists it, or its numeric id."
            : $"ModDB's game search for '{requested}' found: {string.Join("; ", found.Take(8).Select(g => $"{g.Name} (id {g.Id})"))}. Pass the exact name or the id.");
        return null;
    }

    /// <summary>Picks a select option by value or by its visible text.</summary>
    private static (string Value, string Text)? ResolveOption(ModDbForm form, string field, string? requested, string label, List<string> problems)
    {
        var options = (form.Fields.FirstOrDefault(f => f.Name == field)?.Options ?? [])
            .Where(o => o.Value.Length > 0)
            .ToList();
        var choices = string.Join(", ", options.Select(o => o.Text));
        if (requested is null)
        {
            problems.Add($"Pass a {label} ('{field}'). ModDB offers: {choices}.");
            return null;
        }

        foreach (var o in options)
        {
            if (o.Value == requested || SameName(o.Text, requested))
            {
                return (o.Value, o.Text);
            }
        }

        problems.Add($"'{requested}' is not a ModDB {label}. ModDB offers: {choices}.");
        return null;
    }

    /// <summary>The member's own development group when the form lists one, otherwise "No development group".</summary>
    private static (string Value, string Text)? DefaultDeveloper(ModDbForm form)
    {
        var options = form.Fields.FirstOrDefault(f => f.Name == "developer")?.Options ?? [];
        foreach (var o in options)
        {
            if (o.Value.Length > 0 && o.Value != "0")
            {
                return (o.Value, o.Text);
            }
        }

        foreach (var o in options)
        {
            if (o.Value == "0")
            {
                return (o.Value, o.Text);
            }
        }

        return ("0", "No development group");
    }

    private static bool HasOption(ModDbForm form, string field, string value) =>
        (form.Fields.FirstOrDefault(f => f.Name == field)?.Options ?? []).Any(o => o.Value == value);

    /// <summary>Compares names by letters and digits only, ignoring case and a leading "The".</summary>
    private static bool SameName(string a, string b)
    {
        static string Key(string s)
        {
            var t = s.Trim();
            if (t.StartsWith("The ", StringComparison.OrdinalIgnoreCase))
            {
                t = t[4..];
            }

            return new string(t.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        }

        return Key(a).Length > 0 && Key(a) == Key(b);
    }

    private static string WebUtilityDecode(string s) => System.Net.WebUtility.HtmlDecode(s);

    /// <summary>Returns the URL of the member's mod with this name, if their mods page lists one.</summary>
    private async Task<string?> FindMemberModAsync(ModDbSession session, string myModsUrl, string name, CancellationToken ct)
    {
        var page = await session.GetAsync(myModsUrl, ct);
        if ((int)page.Status is < 200 or >= 300)
        {
            throw new ModDbWriteException(
                $"ModDB returned HTTP {(int)page.Status} for '{myModsUrl}', so the check for an existing mod with this name could not run. Nothing was sent.");
        }

        var doc = new HtmlDocument();
        doc.LoadHtml(page.Html);
        var links = doc.DocumentNode.SelectNodes("//a[starts-with(@href, '/mods/')]") ?? Enumerable.Empty<HtmlNode>();
        foreach (var a in links)
        {
            var href = a.GetAttributeValue("href", string.Empty).TrimEnd('/');
            var parts = href.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && SameName(System.Net.WebUtility.HtmlDecode(a.InnerText), name))
            {
                return $"{_options.BaseUrl}{href}";
            }
        }

        return null;
    }
}
