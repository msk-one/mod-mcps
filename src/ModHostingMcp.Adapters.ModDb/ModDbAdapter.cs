using System.Text.Json;
using ModHostingMcp.Core.Adapters;
using ModHostingMcp.Core.Models;
using ModHostingMcp.Core.Services;

namespace ModHostingMcp.Adapters.ModDb;

/// <summary>
/// ModDB adapter: public HTML/RSS reads, form-based writes through a signed-in web session
/// (MODDB_FREEMAN_COOKIE), and Release Staging Kits when no session cookie is set.
/// Refuses any URL containing /downloads/start/ (the download links) and never bypasses anti-bot or
/// CAPTCHA challenges.
/// </summary>
public sealed partial class ModDbAdapter : IModSiteAdapter
{
    private readonly HttpClient _http;
    private readonly ReleaseStager _stager;
    private readonly ModDbOptions _options;
    private readonly ICredentialResolver _credentials;
    private readonly HttpClient _uploadHttp;
    private readonly ModDbPacer _pacer;

    /// <param name="uploadHttp">Client for ModDB's upload host. It carries no cookie and should have no
    /// timeout of its own (ModDbOptions.UploadTimeout bounds uploads). Defaults to <paramref name="http"/>.</param>
    public ModDbAdapter(
        HttpClient http,
        ReleaseStager stager,
        ModDbOptions? options = null,
        ICredentialResolver? credentials = null,
        HttpClient? uploadHttp = null)
    {
        _http = http;
        _uploadHttp = uploadHttp ?? http;
        _stager = stager;
        _options = options ?? new ModDbOptions();
        _credentials = credentials ?? new CredentialResolver();
        _pacer = new ModDbPacer(_options);
    }

    public string SiteId => "moddb";
    public string DisplayName => "ModDB";
    public string HomepageUrl => "https://www.moddb.com";

    public SiteCapabilities Capabilities { get; } = new()
    {
        CanReadMod = true,
        CanListFiles = true,
        CanCreateModPage = false,
        CanEditModMetadata = true,
        CanUploadNewFile = true,
        CanPushFileVersion = true,
        CanUpdateChangelog = true,
        CanManageDependencies = false,
        SupportsStagedReleaseKit = true,
        CanPublishFromUrl = true,
        AuthType = "ModDB session cookie (freeman)",
        AuthEnvVar = ModDbOptions.SessionCookieEnvVar,
        MarkupFormat = "html",
        Notes = "ModDB has no public write API. With MODDB_FREEMAN_COOKIE set, writes go through ModDB's own web forms as the signed-in member: each run loads the form, checks every value against the form's limits, uploads the build to ModDB's upload host (from disk, or from archive_url) and posts the form. A new release is always a new file entry. Dry runs only read the forms. Without the cookie, publishing generates a Release Staging Kit for browser submission. Public reads use mod pages and RSS feeds."
    };

    public IReadOnlyList<SiteActionDescriptor> SiteActions { get; } =
    [
        new()
        {
            Name = "parse_mod_page",
            Description = "Fetch and parse public metadata from a ModDB mod page by slug or URL.",
            IsMutating = false,
            SupportsDryRun = false,
            Parameters =
            [
                new() { Name = "mod_slug", Type = "string", Required = true, Description = "ModDB mod slug (e.g. 'black-mesa') or full mod page URL." }
            ]
        },
        new()
        {
            Name = "list_rss_updates",
            Description = "Fetch and parse a ModDB mod's official RSS feed ('downloads' or 'news').",
            IsMutating = false,
            SupportsDryRun = false,
            Parameters =
            [
                new() { Name = "mod_slug", Type = "string", Required = true, Description = "ModDB mod slug." },
                new() { Name = "feed_type", Type = "string", Required = false, DefaultValue = "downloads", Description = "One of: downloads, news." }
            ]
        },
        new()
        {
            Name = "prepare_release_kit",
            Description = "Validate a local mod archive and generate a complete ModDB Release Staging Kit (BBCode, SHA-256, form fields, and direct addfile URL).",
            IsMutating = false,
            SupportsDryRun = true,
            Parameters =
            [
                new() { Name = "mod_slug", Type = "string", Required = true, Description = "ModDB mod slug." },
                new() { Name = "version", Type = "string", Required = true, Description = "Release version string." },
                new() { Name = "archive_path", Type = "string", Required = true, Description = "Path to local mod archive." },
                new() { Name = "title", Type = "string", Required = false, Description = "Display title for the file entry." },
                new() { Name = "changelog_markdown", Type = "string", Required = false, Description = "Markdown changelog to convert to ModDB BBCode." },
                new() { Name = "description_markdown", Type = "string", Required = false, Description = "Optional Markdown description to convert to ModDB BBCode." },
                new() { Name = "output_dir", Type = "string", Required = false, Description = "Optional staging directory root." }
            ]
        },
        new()
        {
            Name = "update_mod_page",
            Description = "Edit a ModDB mod's description and summary through its edit form, as the signed-in member (needs MODDB_FREEMAN_COOKIE). The form is posted back whole with only those two fields changed. A dry run reads the form and returns form_sha256, a fingerprint of every editable field, and the before and after of each field it would change. A live run needs that value as expected_form_sha256 and stops if the page changed since, so edits made on the website are never overwritten unseen. Images are left as they are.",
            IsMutating = true,
            SupportsDryRun = true,
            Parameters =
            [
                new() { Name = "mod_slug", Type = "string", Required = true, Description = "ModDB mod slug." },
                new() { Name = "description_path", Type = "string", Required = false, Description = "Path to a Markdown file; it is converted to the HTML ModDB accepts. Give this or 'summary' (or both)." },
                new() { Name = "summary", Type = "string", Required = false, Description = "Plain-text summary, 50 to 1000 characters. Omit to leave it as it is." },
                new() { Name = "expected_form_sha256", Type = "string", Required = false, Description = "form_sha256 from the dry run you reviewed. Required when dry_run is false." }
            ]
        },
        new()
        {
            Name = "create_mod_page",
            Description = "Register a new mod page on ModDB through its add-mod form, as the signed-in member (needs MODDB_FREEMAN_COOKIE). A dry run reads the form, looks the game up with ModDB's own game search, checks every value and image against the form's limits, and refuses when you already have a mod with the same name. It sends nothing. New mod pages wait for ModDB staff approval before they appear publicly.",
            IsMutating = true,
            SupportsDryRun = true,
            Parameters =
            [
                new() { Name = "name", Type = "string", Required = true, Description = "Mod name, at most 80 characters." },
                new() { Name = "summary", Type = "string", Required = true, Description = "Plain-text summary, 50 to 1000 characters." },
                new() { Name = "game", Type = "string", Required = true, Description = "The game, by its ModDB name (looked up with ModDB's game search) or its numeric ModDB id." },
                new() { Name = "logo_path", Type = "string", Required = true, Description = "Logo image shown when browsing mods: gif, jpg or png, up to 8 MB, 1024x768 or larger recommended." },
                new() { Name = "genre", Type = "string", Required = true, Description = "Genre by name or id, for example 'Role Playing'." },
                new() { Name = "theme", Type = "string", Required = true, Description = "Theme by name or id, for example 'Fantasy'." },
                new() { Name = "players", Type = "string", Required = true, Description = "Player mode by name or id, for example 'Multiplayer & Co-op'." },
                new() { Name = "description_path", Type = "string", Required = false, Description = "Path to a Markdown file; it is converted to the HTML ModDB accepts." },
                new() { Name = "developer", Type = "string", Required = false, Description = "Development group by name or id. Defaults to your own group when the form lists one." },
                new() { Name = "release", Type = "string", Required = false, DefaultValue = "tbd", Description = "One of: released, early_access, tbd." },
                new() { Name = "release_date", Type = "string", Required = false, Description = "YYYY-MM-DD. Required for released and early_access." },
                new() { Name = "homepage", Type = "string", Required = false, Description = "Homepage URL." },
                new() { Name = "tags", Type = "string", Required = false, Description = "Comma-separated tags, at most 400 characters." },
                new() { Name = "icon_path", Type = "string", Required = false, Description = "Icon image, 64x64 or larger, up to 1 MB." },
                new() { Name = "header_path", Type = "string", Required = false, Description = "Header image for the top of the page, 950x150 recommended, up to 1 MB." }
            ]
        },
        new()
        {
            Name = "add_images",
            Description = "Add images to a ModDB mod's image gallery through its image form, one post per image, as the signed-in member (needs MODDB_FREEMAN_COOKIE). A dry run checks every file and title and lists what it would add. It skips images whose title the gallery already has, so a rerun does not add them twice.",
            IsMutating = true,
            SupportsDryRun = true,
            Parameters =
            [
                new() { Name = "mod_slug", Type = "string", Required = true, Description = "ModDB mod slug." },
                new() { Name = "images", Type = "array", Required = true, Description = "List of { path, title, description }: a jpg, png or gif file, a title of at most 80 characters and an optional description of at most 2000." },
                new() { Name = "tags", Type = "string", Required = false, Description = "Comma-separated tags for every image." }
            ]
        },
        new()
        {
            Name = "validate_archive",
            Description = "Validate a local mod archive against ModDB format and size recommendations and compute SHA-256.",
            IsMutating = false,
            SupportsDryRun = false,
            Parameters =
            [
                new() { Name = "archive_path", Type = "string", Required = true, Description = "Path to local mod archive." }
            ]
        }
    ];

    public async Task<AuthStatusResult> ValidateAuthAsync(CancellationToken ct = default)
    {
        var cookie = _credentials.GetSecret(ModDbOptions.SessionCookieEnvVar);
        if (cookie is null)
        {
            return new AuthStatusResult
            {
                Site = SiteId,
                Configured = true,
                Valid = true,
                Identity = "public-read / staged-publish",
                AuthType = Capabilities.AuthType,
                MaskedCredential = "n/a",
                Message = "ModDB public read (HTML/RSS) and local Release Staging Kits require no API key. Publishing staged kits uses your signed-in web browser session on moddb.com. " +
                          $"Set {ModDbOptions.SessionCookieEnvVar} to publish directly."
            };
        }

        var masked = _credentials.Mask(cookie);
        try
        {
            var session = new ModDbSession(_http, _options, cookie, pacer: _pacer);
            var member = await session.GetSignedInMemberAsync(ct);
            return new AuthStatusResult
            {
                Site = SiteId,
                Configured = true,
                Valid = member is not null,
                Identity = member,
                AuthType = Capabilities.AuthType,
                MaskedCredential = masked,
                Message = member is not null
                    ? $"Signed in to ModDB as '{member}'."
                    : $"{ModDbOptions.SessionCookieEnvVar} is set but ModDB shows no signed-in member. The freeman cookie may have expired; copy a fresh one from your browser."
            };
        }
        catch (ModDbChallengeException ex)
        {
            return new AuthStatusResult
            {
                Site = SiteId,
                Configured = true,
                Valid = false,
                AuthType = Capabilities.AuthType,
                MaskedCredential = masked,
                Message = ex.Message
            };
        }
    }

    public async Task<ModSummary> GetModAsync(ModTarget target, CancellationToken ct = default)
    {
        var (slug, pageUrl) = ResolveModPageUrl(target);
        EnsureRobotsAllowed(pageUrl);

        var html = await FetchTextAsync(pageUrl, "text/html,application/xhtml+xml", ct);
        return ModDbHtmlParser.ParseModPage(html, slug, pageUrl);
    }

    public async Task<IReadOnlyList<ModFileRecord>> ListFilesAsync(ModTarget target, CancellationToken ct = default)
    {
        var (slug, _) = ResolveModPageUrl(target);
        var feedUrl = $"{_options.BaseUrl}/mods/{Uri.EscapeDataString(slug)}/downloads/feed/rss.xml";
        EnsureRobotsAllowed(feedUrl);

        var xml = await FetchTextAsync(feedUrl, "application/rss+xml,application/xml,text/xml", ct);
        var items = ModDbHtmlParser.ParseRssFeed(xml);
        return ModDbHtmlParser.RssItemsToFileRecords(items);
    }

    public async Task<ModMutationResult> CreateModAsync(CreateModRequest request, bool dryRun, CancellationToken ct = default)
    {
        var addUrl = $"{_options.BaseUrl}/mods/add";
        var formFields = new Dictionary<string, string>
        {
            ["name"] = request.Name,
            ["summary"] = request.Summary,
            ["game"] = request.GameDomain ?? "(select game on ModDB)",
            ["version"] = request.Version ?? "1.0.0",
            ["license"] = request.License ?? "(select license)"
        };

        var steps = new List<string>
        {
            $"Open {addUrl} while signed in to ModDB.",
            $"Enter mod name '{request.Name}', short summary, and target game '{request.GameDomain ?? "<game>"}'.",
            "Paste the generated BBCode from description.bbcode into the ModDB profile description.",
            "Upload your header/boxart image and submit for ModDB moderation approval.",
            "Record the resulting slug into mod-manifest.json under targets.moddb.modSlug."
        };

        var kit = await _stager.StageAsync(
            site: SiteId,
            operationName: "create_mod_page",
            version: request.Version ?? "1.0.0",
            outputRoot: request.StagingOutputDir,
            title: request.Name,
            summary: request.Summary,
            descriptionMarkdown: request.DescriptionMarkdown,
            changelogMarkdown: null,
            archive: null,
            formFields: formFields,
            deepLinks: [addUrl],
            manualSteps: steps,
            writeFiles: !dryRun,
            ct: ct);

        return new ModMutationResult
        {
            Site = SiteId,
            Operation = "create_mod",
            Success = true,
            DryRun = dryRun,
            Mode = dryRun ? "dry_run" : "staged_kit",
            WebUrl = addUrl,
            Summary = dryRun
                ? $"[DRY RUN] ModDB has no public write API. Running with dry_run=false will stage a ModDB creation kit at '{kit.StagingDirectory}'."
                : $"Staged ModDB mod creation kit at '{kit.StagingDirectory}'. Open {addUrl} to submit.",
            PlannedSteps = steps,
            Warnings = ["ModDB does not expose a public REST API for creating mod pages; generated a validated BBCode staging kit instead."],
            StagedKit = kit
        };
    }

    public async Task<PublishReleaseResult> PublishReleaseAsync(PublishReleaseRequest request, bool dryRun, CancellationToken ct = default)
    {
        var cookie = _credentials.GetSecret(ModDbOptions.SessionCookieEnvVar);
        if (cookie is not null)
        {
            return await PublishReleaseLiveAsync(request, cookie, dryRun, ct);
        }

        if (string.IsNullOrWhiteSpace(request.ArchivePath))
        {
            return new PublishReleaseResult
            {
                Site = SiteId,
                Success = false,
                DryRun = dryRun,
                Mode = "staged_kit",
                Version = request.Version,
                Summary = $"A release kit needs a local archive_path, and none was given. To publish from archive_url instead, set {ModDbOptions.SessionCookieEnvVar} so ModDB can fetch the file itself."
            };
        }

        var staged = await StageReleaseKitAsync(request, dryRun, ct);
        return staged with
        {
            Warnings =
            [
                .. staged.Warnings,
                $"{ModDbOptions.SessionCookieEnvVar} is not set, so nothing was posted to ModDB. To publish directly, sign in at moddb.com, copy the value of the 'freeman' cookie and set it as {ModDbOptions.SessionCookieEnvVar}."
            ]
        };
    }

    private async Task<PublishReleaseResult> StageReleaseKitAsync(PublishReleaseRequest request, bool dryRun, CancellationToken ct)
    {
        var slug = ResolveSlug(request.Target);
        var inspection = await _stager.InspectArchiveAsync(request.ArchivePath, ct);

        var warnings = new List<string>
        {
            "ModDB has no official public upload REST API; generated a Release Staging Kit for browser submission."
        };

        if (!ReleaseStager.SupportedArchiveExtensions.Contains(inspection.Extension))
        {
            warnings.Add($"Uncommon archive extension '{inspection.Extension}'. ModDB recommends .zip, .7z, or .rar.");
        }

        if (inspection.SizeBytes > _options.MaxRecommendedArchiveBytes)
        {
            warnings.Add($"Archive size ({inspection.SizeBytes:N0} bytes) exceeds ModDB's 2 GiB standard web upload guidance.");
        }

        var addFileUrl = $"{_options.BaseUrl}/mods/{Uri.EscapeDataString(slug)}/addfile";
        var editModUrl = $"{_options.BaseUrl}/mods/{Uri.EscapeDataString(slug)}/edit";
        var title = string.IsNullOrWhiteSpace(request.FileDisplayName)
            ? $"{slug} v{request.Version}"
            : request.FileDisplayName;

        var formFields = new Dictionary<string, string>
        {
            ["mod_slug"] = slug,
            ["file_title"] = title,
            ["version"] = request.Version,
            ["category"] = request.Category,
            ["archive_file"] = inspection.FullPath,
            ["sha256"] = inspection.Sha256Hex
        };

        var steps = new List<string>
        {
            $"Open {addFileUrl} while signed in to your ModDB account.",
            $"Select archive '{inspection.FullPath}' (SHA-256: {inspection.Sha256Hex}).",
            $"Set file title to '{title}', version '{request.Version}', and category '{request.Category}'.",
            "Paste changelog.bbcode (and description.bbcode if updating the main mod description) from the staging folder.",
            "Submit the file and wait for ModDB mirror processing."
        };

        var kit = await _stager.StageAsync(
            site: SiteId,
            operationName: "publish_release",
            version: request.Version,
            outputRoot: request.StagingOutputDir,
            title: title,
            summary: request.FileDescription,
            descriptionMarkdown: request.DescriptionMarkdown,
            changelogMarkdown: request.ChangelogMarkdown,
            archive: inspection,
            formFields: formFields,
            deepLinks: [addFileUrl, editModUrl],
            manualSteps: steps,
            writeFiles: !dryRun,
            ct: ct);

        return new PublishReleaseResult
        {
            Site = SiteId,
            Success = true,
            DryRun = dryRun,
            Mode = dryRun ? "dry_run" : "staged_kit",
            Version = request.Version,
            ArchiveSha256 = inspection.Sha256Hex,
            ArchiveSizeBytes = inspection.SizeBytes,
            ChangelogUpdated = false,
            WebUrl = addFileUrl,
            Summary = dryRun
                ? $"[DRY RUN] Validated '{inspection.FileName}' ({inspection.SizeBytes:N0} bytes, SHA-256 {inspection.Sha256Hex[..12]}...). Running with dry_run=false will write the ModDB Release Staging Kit to '{kit.StagingDirectory}'."
                : $"Staged ModDB release kit for '{slug}' v{request.Version} at '{kit.StagingDirectory}'. Upload via {addFileUrl}.",
            PlannedSteps = steps,
            Warnings = warnings,
            StagedKit = kit
        };
    }

    public async Task<ModMutationResult> UpdateChangelogAsync(UpdateChangelogRequest request, bool dryRun, CancellationToken ct = default)
    {
        var cookie = _credentials.GetSecret(ModDbOptions.SessionCookieEnvVar);
        if (cookie is not null)
        {
            return await PostChangelogLiveAsync(request, cookie, dryRun, ct);
        }

        var slug = ResolveSlug(request.Target);
        var newsAddUrl = $"{_options.BaseUrl}/mods/{Uri.EscapeDataString(slug)}/news/add";
        var steps = new List<string>
        {
            $"Open {newsAddUrl} while signed in to ModDB.",
            $"Create a release announcement titled 'Version {request.Version} Released'.",
            "Paste the BBCode content from changelog.bbcode."
        };

        var kit = await _stager.StageAsync(
            site: SiteId,
            operationName: "update_changelog",
            version: request.Version,
            outputRoot: request.StagingOutputDir,
            title: $"{slug} v{request.Version} Changelog",
            summary: $"Release notes for v{request.Version}",
            descriptionMarkdown: null,
            changelogMarkdown: request.ChangelogMarkdown,
            archive: null,
            formFields: new Dictionary<string, string> { ["mod_slug"] = slug, ["version"] = request.Version },
            deepLinks: [newsAddUrl],
            manualSteps: steps,
            writeFiles: !dryRun,
            ct: ct);

        return new ModMutationResult
        {
            Site = SiteId,
            Operation = "update_changelog",
            Success = true,
            DryRun = dryRun,
            Mode = dryRun ? "dry_run" : "staged_kit",
            ResourceId = slug,
            WebUrl = newsAddUrl,
            Summary = dryRun
                ? $"[DRY RUN] Would generate a ModDB BBCode changelog/news kit at '{kit.StagingDirectory}'."
                : $"Generated ModDB BBCode changelog kit at '{kit.StagingDirectory}'. Post at {newsAddUrl}.",
            PlannedSteps = steps,
            Warnings =
            [
                "ModDB has no public API for posting changelogs or news; generated BBCode staging kit instead.",
                $"{ModDbOptions.SessionCookieEnvVar} is not set, so nothing was posted to ModDB. To post the news article directly, sign in at moddb.com, copy the value of the 'freeman' cookie and set it as {ModDbOptions.SessionCookieEnvVar}."
            ],
            StagedKit = kit
        };
    }

    public async Task<SiteActionResult> ExecuteActionAsync(string actionName, JsonElement parameters, bool dryRun, CancellationToken ct = default)
    {
        switch (actionName.Trim().ToLowerInvariant())
        {
            case "parse_mod_page":
            {
                var slugOrUrl = RequireParam(parameters, "mod_slug");
                var target = slugOrUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                    ? new ModTarget { Site = SiteId, Url = slugOrUrl }
                    : new ModTarget { Site = SiteId, ModSlug = slugOrUrl };

                var summary = await GetModAsync(target, ct);
                return new SiteActionResult
                {
                    Site = SiteId,
                    Action = "parse_mod_page",
                    Success = true,
                    DryRun = false,
                    Summary = $"Parsed public ModDB page for '{summary.Name}'.",
                    Data = JsonSerializer.SerializeToElement(summary)
                };
            }

            case "list_rss_updates":
            {
                var slug = RequireParam(parameters, "mod_slug");
                var feedType = (GetOptionalParam(parameters, "feed_type") ?? "downloads").Trim().ToLowerInvariant();
                if (feedType is not ("downloads" or "news"))
                {
                    throw new ArgumentException("ModDB feed_type must be 'downloads' or 'news'.");
                }

                var feedUrl = $"{_options.BaseUrl}/mods/{Uri.EscapeDataString(slug)}/{feedType}/feed/rss.xml";
                EnsureRobotsAllowed(feedUrl);
                var xml = await FetchTextAsync(feedUrl, "application/rss+xml,application/xml,text/xml", ct);
                var items = ModDbHtmlParser.ParseRssFeed(xml);

                return new SiteActionResult
                {
                    Site = SiteId,
                    Action = "list_rss_updates",
                    Success = true,
                    DryRun = false,
                    Summary = $"Parsed {items.Count} item(s) from ModDB {feedType} RSS feed for '{slug}'.",
                    Data = JsonSerializer.SerializeToElement(items)
                };
            }

            case "prepare_release_kit":
            {
                var slug = RequireParam(parameters, "mod_slug");
                var version = RequireParam(parameters, "version");
                var archivePath = RequireParam(parameters, "archive_path");
                var title = GetOptionalParam(parameters, "title");
                var changelog = GetOptionalParam(parameters, "changelog_markdown");
                var desc = GetOptionalParam(parameters, "description_markdown");
                var outDir = GetOptionalParam(parameters, "output_dir");

                var res = await StageReleaseKitAsync(new PublishReleaseRequest
                {
                    Site = SiteId,
                    Target = new ModTarget { Site = SiteId, ModSlug = slug },
                    Version = version,
                    ArchivePath = archivePath,
                    FileDisplayName = title,
                    ChangelogMarkdown = changelog,
                    DescriptionMarkdown = desc,
                    StagingOutputDir = outDir
                }, dryRun, ct);

                return new SiteActionResult
                {
                    Site = SiteId,
                    Action = "prepare_release_kit",
                    Success = res.Success,
                    DryRun = res.DryRun,
                    Summary = res.Summary,
                    Data = JsonSerializer.SerializeToElement(res),
                    Warnings = res.Warnings
                };
            }

            case "update_mod_page":
                return await UpdateModPageAsync(parameters, dryRun, ct);

            case "create_mod_page":
                return await CreateModPageAsync(parameters, dryRun, ct);

            case "add_images":
                return await AddImagesAsync(parameters, dryRun, ct);

            case "validate_archive":
            {
                var archivePath = RequireParam(parameters, "archive_path");
                var inspection = await _stager.InspectArchiveAsync(archivePath, ct);
                var warnings = new List<string>();
                if (!ReleaseStager.SupportedArchiveExtensions.Contains(inspection.Extension))
                {
                    warnings.Add($"Extension '{inspection.Extension}' is uncommon for ModDB releases.");
                }
                if (inspection.SizeBytes > _options.MaxRecommendedArchiveBytes)
                {
                    warnings.Add("File exceeds 2 GiB standard web upload guidance.");
                }

                return new SiteActionResult
                {
                    Site = SiteId,
                    Action = "validate_archive",
                    Success = true,
                    DryRun = false,
                    Summary = $"Validated '{inspection.FileName}' ({inspection.SizeBytes:N0} bytes, SHA-256: {inspection.Sha256Hex}).",
                    Data = JsonSerializer.SerializeToElement(inspection),
                    Warnings = warnings
                };
            }

            default:
                throw new KeyNotFoundException($"Unknown ModDB site action '{actionName}'.");
        }
    }

    private async Task<string> FetchTextAsync(string url, string acceptHeader, CancellationToken ct)
    {
        var (finalUrl, status, body) = await ModDbRedirects.SendAsync(
            _http, HttpMethod.Get, new Uri(url), null, acceptHeader, _options.UserAgent, (_, _, _) => Task.CompletedTask, ct);

        if (ModDbHtmlParser.LooksLikeAntiBotChallenge(status, body))
        {
            throw new InvalidOperationException(
                $"ModDB returned an anti-bot/CAPTCHA challenge ({(int)status}) for '{finalUrl}'. " +
                "ModHosting MCP does not bypass CAPTCHA or Cloudflare gates; inspect or publish via your browser using ModHosting MCP's Release Staging Kit.");
        }

        if ((int)status is < 200 or >= 300)
        {
            throw new HttpRequestException($"ModDB request to '{url}' failed with HTTP {(int)status}.");
        }

        return body;
    }

    private (string Slug, string PageUrl) ResolveModPageUrl(ModTarget target)
    {
        if (!string.IsNullOrWhiteSpace(target.Url))
        {
            var uri = new Uri(target.Url);
            var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var slug = segments.Length >= 2 && segments[0].Equals("mods", StringComparison.OrdinalIgnoreCase)
                ? segments[1]
                : (segments.LastOrDefault() ?? "unknown");
            return (slug, target.Url);
        }

        var resolvedSlug = ResolveSlug(target);
        return (resolvedSlug, $"{_options.BaseUrl}/mods/{Uri.EscapeDataString(resolvedSlug)}");
    }

    private static string ResolveSlug(ModTarget target)
    {
        var slug = target.ModSlug ?? target.ModId;
        if (string.IsNullOrWhiteSpace(slug))
        {
            throw new ArgumentException("ModDB operations require 'modSlug' (or 'modId' set to the ModDB slug).");
        }
        return slug.Trim().Trim('/');
    }

    public static void EnsureRobotsAllowed(string url)
    {
        if (url.Contains("/downloads/start/", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Blocked request to '/downloads/start/': ModHosting MCP does not fetch ModDB download links.");
        }
    }

    private static string RequireParam(JsonElement parameters, string name)
    {
        var val = GetOptionalParam(parameters, name);
        if (string.IsNullOrWhiteSpace(val))
        {
            throw new ArgumentException($"Missing required parameter '{name}'.");
        }
        return val;
    }

    private static string? GetOptionalParam(JsonElement parameters, string name)
    {
        if (parameters.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        if (parameters.TryGetProperty(name, out var prop))
        {
            return prop.ValueKind == JsonValueKind.String ? prop.GetString() : prop.ToString();
        }
        return null;
    }
}
