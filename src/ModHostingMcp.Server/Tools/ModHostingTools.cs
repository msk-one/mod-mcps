using System.ComponentModel;
using System.Text.Encodings.Web;
using System.Text.Json;
using ModHostingMcp.Core.Adapters;
using ModHostingMcp.Core.Models;
using ModHostingMcp.Core.Services;
using ModelContextProtocol.Server;

namespace ModHostingMcp.Server.Tools;

[McpServerToolType]
public sealed class ModHostingTools
{
    private static readonly JsonSerializerOptions OutputJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly SiteAdapterRegistry _registry;
    private readonly ServerOptions _options;

    public ModHostingTools(SiteAdapterRegistry registry, ServerOptions options)
    {
        _registry = registry;
        _options = options;
    }

    [McpServerTool(Name = "list_sites", ReadOnly = true, Idempotent = true)]
    [Description("List all registered mod hosting site adapters (e.g. nexusmods, moddb), their supported capabilities, auth requirements, and available site-specific action names.")]
    public string ListSites()
    {
        var sites = _registry.ListAll().Select(a => new
        {
            siteId = a.SiteId,
            displayName = a.DisplayName,
            homepageUrl = a.HomepageUrl,
            capabilities = a.Capabilities,
            siteActions = a.SiteActions.Select(act => new { act.Name, act.IsMutating, act.SupportsDryRun, act.Description })
        });

        return Serialize(new
        {
            defaultDryRun = _options.DefaultDryRun,
            sites
        });
    }

    [McpServerTool(Name = "validate_auth", ReadOnly = true)]
    [Description("Verify authentication credentials for one target site (or all enabled sites if site is omitted) without exposing secret values.")]
    public async Task<string> ValidateAuth(
        [Description("Optional target site ID (e.g. 'nexusmods', 'moddb'). Omit to validate all enabled sites.")]
        string? site = null,
        CancellationToken ct = default)
    {
        var adapters = string.IsNullOrWhiteSpace(site)
            ? _registry.ListAll()
            : [_registry.GetRequired(site)];

        var results = new List<AuthStatusResult>();
        foreach (var adapter in adapters)
        {
            results.Add(await adapter.ValidateAuthAsync(ct));
        }

        return Serialize(new { results });
    }

    [McpServerTool(Name = "get_mod", ReadOnly = true)]
    [Description("Fetch normalized mod details (title, summary, author, version, stats, URL) from a target mod hosting site.")]
    public async Task<string> GetMod(
        [Description("Target site ID (e.g. 'nexusmods' or 'moddb').")] string site,
        [Description("Mod ID (required for Nexus Mods) or ModDB slug.")] string? mod_id = null,
        [Description("Game domain slug (required for Nexus Mods, e.g. 'skyrimspecialedition').")] string? game_domain = null,
        [Description("Mod slug (for ModDB, e.g. 'black-mesa').")] string? mod_slug = null,
        [Description("Optional full web URL to the mod page.")] string? url = null,
        CancellationToken ct = default)
    {
        var adapter = _registry.GetRequired(site);
        var summary = await adapter.GetModAsync(new ModTarget
        {
            Site = adapter.SiteId,
            GameDomain = game_domain,
            ModId = mod_id,
            ModSlug = mod_slug,
            Url = url
        }, ct);

        return Serialize(summary);
    }

    [McpServerTool(Name = "list_mod_files", ReadOnly = true)]
    [Description("List hosted mod files, versions, or downloads for a mod on a target hosting site.")]
    public async Task<string> ListModFiles(
        [Description("Target site ID ('nexusmods' or 'moddb').")] string site,
        [Description("Mod ID (Nexus Mods unique/scoped mod ID) or ModDB slug.")] string? mod_id = null,
        [Description("Mod slug (ModDB).")] string? mod_slug = null,
        [Description("Optional game domain slug.")] string? game_domain = null,
        CancellationToken ct = default)
    {
        var adapter = _registry.GetRequired(site);
        var files = await adapter.ListFilesAsync(new ModTarget
        {
            Site = adapter.SiteId,
            GameDomain = game_domain,
            ModId = mod_id,
            ModSlug = mod_slug
        }, ct);

        return Serialize(new { site = adapter.SiteId, count = files.Count, files });
    }

    [McpServerTool(Name = "create_mod", Destructive = false)]
    [Description("Generate a validated BBCode Creation Staging Kit with the direct web submission link for a new mod page. On ModDB, the site action create_mod_page (through run_site_action) registers the page directly instead. Defaults to dry_run=true.")]
    public async Task<string> CreateMod(
        [Description("Target site ID ('nexusmods' or 'moddb').")] string site,
        [Description("Mod title.")] string name,
        [Description("Short summary / tagline.")] string summary,
        [Description("Game domain or game name (e.g. 'skyrimspecialedition').")] string? game_domain = null,
        [Description("Initial version string (default '1.0.0').")] string? version = "1.0.0",
        [Description("Optional Markdown README / description to format for the target site.")] string? description_markdown = null,
        [Description("Optional license identifier (e.g. 'MIT').")] string? license = null,
        [Description("Optional staging output root directory.")] string? staging_output_dir = null,
        [Description("Preview without writing files or making live API writes. Defaults to true.")] bool? dry_run = null,
        CancellationToken ct = default)
    {
        var effectiveDryRun = dry_run ?? _options.DefaultDryRun;
        var adapter = _registry.GetRequired(site);
        var result = await adapter.CreateModAsync(new CreateModRequest
        {
            Site = adapter.SiteId,
            Name = name,
            Summary = summary,
            GameDomain = game_domain,
            Version = version,
            DescriptionMarkdown = description_markdown,
            License = license,
            StagingOutputDir = staging_output_dir
        }, effectiveDryRun, ct);

        return Serialize(result);
    }

    [McpServerTool(Name = "publish_release", Destructive = true)]
    [Description("Publish or stage a mod release across one or more target sites. Accepts either a unified mod-manifest.json path (for multi-site publishing) or explicit single-site parameters. Defaults to dry_run=true for safety.")]
    public async Task<string> PublishRelease(
        [Description("Comma-separated target site IDs (e.g. 'nexusmods,moddb'). If omitted with manifest_path, publishes to all enabled targets in the manifest.")] string? sites = null,
        [Description("Path to a unified mod-manifest.json file.")] string? manifest_path = null,
        [Description("Version string (overrides manifest version if provided).")] string? version = null,
        [Description("Local mod archive path (overrides manifest artifact.path if provided). Optional for sites that fetch the file from archive_url, such as ModDB.")] string? archive_path = null,
        [Description("Public URL of the archive, for sites that fetch it themselves such as ModDB (overrides manifest artifact.url if provided).")] string? archive_url = null,
        [Description("Local preview image path, required by ModDB for new files (overrides the manifest target previewImage if provided).")] string? preview_image_path = null,
        [Description("Game domain slug (single-site mode).")] string? game_domain = null,
        [Description("Mod ID (single-site mode, e.g. Nexus Mods mod ID).")] string? mod_id = null,
        [Description("Mod slug (single-site mode, e.g. ModDB slug).")] string? mod_slug = null,
        [Description("Existing file ID / update chain ID (Nexus Mods file update).")] string? file_id = null,
        [Description("File display name.")] string? file_display_name = null,
        [Description("File category ('main', 'optional', 'miscellaneous').")] string? category = null,
        [Description("Changelog text in Markdown.")] string? changelog_markdown = null,
        [Description("Optional staging output directory root.")] string? staging_output_dir = null,
        [Description("Preview release plan and verify archive without uploading or writing staging kits. Defaults to true.")] bool? dry_run = null,
        CancellationToken ct = default)
    {
        var effectiveDryRun = dry_run ?? _options.DefaultDryRun;
        var results = new List<PublishReleaseResult>();

        if (!string.IsNullOrWhiteSpace(manifest_path))
        {
            var loaded = await ManifestLoader.LoadAsync(manifest_path, ct);
            var targetSiteList = ParseSiteList(sites);
            var resolvedArchive = !string.IsNullOrWhiteSpace(archive_path) ? archive_path : loaded.ResolvedArtifactPath;
            var effectiveArchiveUrl = !string.IsNullOrWhiteSpace(archive_url)
                ? archive_url
                : string.IsNullOrWhiteSpace(loaded.Manifest.Artifact?.Url) ? null : loaded.Manifest.Artifact.Url;

            var effectiveVersion = !string.IsNullOrWhiteSpace(version) ? version : loaded.Manifest.Version;
            var effectiveChangelog = !string.IsNullOrWhiteSpace(changelog_markdown) ? changelog_markdown : loaded.ChangelogMarkdown;

            var matchedTargets = loaded.Manifest.Targets
                .Where(kv => kv.Value.Enabled)
                .Where(kv => targetSiteList.Count == 0 || targetSiteList.Contains(_registry.NormalizeSiteId(kv.Key), StringComparer.OrdinalIgnoreCase))
                .ToList();

            if (matchedTargets.Count == 0)
            {
                throw new InvalidOperationException("No enabled manifest targets matched the requested sites.");
            }

            // Check every target before publishing to any, so a missing file never stops a run halfway.
            var targetAdapters = matchedTargets.Select(kv => (Adapter: _registry.GetRequired(kv.Key), Config: kv.Value)).ToList();
            if (resolvedArchive is null)
            {
                var needFile = targetAdapters
                    .Where(t => effectiveArchiveUrl is null || !t.Adapter.Capabilities.CanPublishFromUrl)
                    .Select(t => t.Adapter.SiteId)
                    .ToList();
                if (needFile.Count > 0)
                {
                    throw new ArgumentException(
                        $"No local archive: set 'artifact.path' in the manifest or pass 'archive_path'. {string.Join(", ", needFile)} " +
                        "needs a local file; 'archive_url' (or 'artifact.url') covers only sites that fetch the file themselves.");
                }
            }

            foreach (var (adapter, cfg) in targetAdapters)
            {
                var req = new PublishReleaseRequest
                {
                    Site = adapter.SiteId,
                    Target = new ModTarget
                    {
                        Site = adapter.SiteId,
                        GameDomain = cfg.GameDomain,
                        ModId = cfg.ModId,
                        ModSlug = cfg.ModSlug,
                        FileId = cfg.FileId,
                        UpdateGroupId = cfg.UpdateGroupId
                    },
                    Version = effectiveVersion,
                    ArchivePath = resolvedArchive ?? string.Empty,
                    FileDisplayName = file_display_name ?? loaded.Manifest.Artifact?.DisplayName ?? $"{loaded.Manifest.Name} v{effectiveVersion}",
                    FileDescription = loaded.Manifest.Summary,
                    Category = category ?? cfg.Category ?? loaded.Manifest.Artifact?.Category ?? "main",
                    ChangelogMarkdown = effectiveChangelog,
                    DescriptionMarkdown = loaded.DescriptionMarkdown,
                    UpdateModVersion = loaded.Manifest.Artifact?.UpdateModVersion ?? true,
                    ArchiveExistingFile = loaded.Manifest.Artifact?.ArchiveExistingFile ?? true,
                    StagingOutputDir = staging_output_dir ?? cfg.StagingDir,
                    ArchiveUrl = effectiveArchiveUrl,
                    PreviewImagePath = !string.IsNullOrWhiteSpace(preview_image_path) ? preview_image_path : loaded.ResolvePreviewImage(cfg)
                };

                try
                {
                    results.Add(await adapter.PublishReleaseAsync(req, effectiveDryRun, ct));
                }
                catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
                {
                    // Keep going: a site that already published must stay in the results, or a rerun publishes it twice.
                    results.Add(new PublishReleaseResult
                    {
                        Site = adapter.SiteId,
                        Success = false,
                        DryRun = effectiveDryRun,
                        Mode = effectiveDryRun ? "dry_run" : "error",
                        Version = effectiveVersion,
                        Summary = $"{adapter.DisplayName} failed: {ex.Message} The release may or may not have reached " +
                                  $"{adapter.DisplayName}, so check the site before retrying. The other sites' results are kept; " +
                                  $"to retry only this site, run again with sites={adapter.SiteId}."
                    });
                }
            }

            return Serialize(new
            {
                manifestPath = loaded.ManifestPath,
                dryRun = effectiveDryRun,
                results
            });
        }

        // Single-site direct mode
        var requestedSites = ParseSiteList(sites);
        if (requestedSites.Count != 1)
        {
            throw new ArgumentException("Provide either 'manifest_path' or a single target site in 'sites' (e.g. 'nexusmods').");
        }

        var singleAdapter = _registry.GetRequired(requestedSites[0]);
        var fromUrlOnly = string.IsNullOrWhiteSpace(archive_path)
                          && !string.IsNullOrWhiteSpace(archive_url)
                          && singleAdapter.Capabilities.CanPublishFromUrl;
        if (string.IsNullOrWhiteSpace(version) || (string.IsNullOrWhiteSpace(archive_path) && !fromUrlOnly))
        {
            throw new ArgumentException(
                "Direct publish_release requires 'version' and 'archive_path' (or pass 'manifest_path'). " +
                "'archive_url' can replace 'archive_path' only for sites that fetch the file themselves, such as moddb.");
        }
        var singleResult = await singleAdapter.PublishReleaseAsync(new PublishReleaseRequest
        {
            Site = singleAdapter.SiteId,
            Target = new ModTarget
            {
                Site = singleAdapter.SiteId,
                GameDomain = game_domain,
                ModId = mod_id,
                ModSlug = mod_slug,
                FileId = file_id
            },
            Version = version,
            ArchivePath = archive_path ?? string.Empty,
            FileDisplayName = file_display_name,
            Category = category ?? "main",
            ChangelogMarkdown = changelog_markdown,
            StagingOutputDir = staging_output_dir,
            ArchiveUrl = archive_url,
            PreviewImagePath = preview_image_path
        }, effectiveDryRun, ct);

        return Serialize(new
        {
            dryRun = effectiveDryRun,
            results = new[] { singleResult }
        });
    }

    [McpServerTool(Name = "update_changelog", Destructive = false)]
    [Description("Append or stage a version changelog on a target mod hosting site. Defaults to dry_run=true.")]
    public async Task<string> UpdateChangelog(
        [Description("Target site ID ('nexusmods' or 'moddb').")] string site,
        [Description("Version string (e.g. '1.2.0').")] string version,
        [Description("Changelog text in Markdown or plain text.")] string changelog_markdown,
        [Description("Mod ID (required for Nexus Mods).")] string? mod_id = null,
        [Description("Mod slug (required for ModDB).")] string? mod_slug = null,
        [Description("Local preview image path for the news article, required by ModDB.")] string? preview_image_path = null,
        [Description("Optional staging output directory root.")] string? staging_output_dir = null,
        [Description("Preview without writing live changes. Defaults to true.")] bool? dry_run = null,
        CancellationToken ct = default)
    {
        var effectiveDryRun = dry_run ?? _options.DefaultDryRun;
        var adapter = _registry.GetRequired(site);
        var result = await adapter.UpdateChangelogAsync(new UpdateChangelogRequest
        {
            Site = adapter.SiteId,
            Target = new ModTarget
            {
                Site = adapter.SiteId,
                ModId = mod_id,
                ModSlug = mod_slug
            },
            Version = version,
            ChangelogMarkdown = changelog_markdown,
            StagingOutputDir = staging_output_dir,
            PreviewImagePath = preview_image_path
        }, effectiveDryRun, ct);

        return Serialize(result);
    }

    [McpServerTool(Name = "plan_sync", ReadOnly = true)]
    [Description("Inspect a local mod-manifest.json, verify local build artifacts, optionally query live remote versions, and produce a cross-site sync plan.")]
    public async Task<string> PlanSync(
        [Description("Path to mod-manifest.json.")] string manifest_path,
        [Description("If true, attempts live read queries against configured sites to compare remote versions. Defaults to false (offline inspection).")] bool check_remote = false,
        CancellationToken ct = default)
    {
        var loaded = await ManifestLoader.LoadAsync(manifest_path, ct);
        var artifactExists = !string.IsNullOrWhiteSpace(loaded.ResolvedArtifactPath) && File.Exists(loaded.ResolvedArtifactPath);
        var entries = new List<SyncPlanEntry>();

        foreach (var (rawSite, cfg) in loaded.Manifest.Targets)
        {
            var notes = new List<string>();
            if (!_registry.TryGet(rawSite, out var adapter))
            {
                entries.Add(new SyncPlanEntry
                {
                    Site = rawSite,
                    Enabled = cfg.Enabled,
                    LocalVersion = loaded.Manifest.Version,
                    RecommendedAction = "enable_adapter",
                    Mode = "unavailable",
                    Notes = [$"Site adapter '{rawSite}' is not registered or enabled on this server."]
                });
                continue;
            }

            if (!cfg.Enabled)
            {
                entries.Add(new SyncPlanEntry
                {
                    Site = adapter.SiteId,
                    Enabled = false,
                    LocalVersion = loaded.Manifest.Version,
                    RecommendedAction = "skip",
                    Mode = "disabled",
                    Notes = ["Target is disabled in mod-manifest.json."]
                });
                continue;
            }

            string? remoteVersion = null;
            string? remoteUrl = null;
            if (check_remote)
            {
                try
                {
                    var remote = await adapter.GetModAsync(new ModTarget
                    {
                        Site = adapter.SiteId,
                        GameDomain = cfg.GameDomain,
                        ModId = cfg.ModId,
                        ModSlug = cfg.ModSlug
                    }, ct);
                    remoteVersion = remote.Version;
                    remoteUrl = remote.WebUrl;
                }
                catch (Exception ex)
                {
                    notes.Add($"Remote check skipped/failed: {ex.Message}");
                }
            }

            string action;
            string mode;
            if (adapter.Capabilities.CanPushFileVersion || adapter.Capabilities.CanUploadNewFile)
            {
                mode = "live_api";
                if (string.IsNullOrWhiteSpace(cfg.ModId) && string.IsNullOrWhiteSpace(cfg.ModSlug) && string.IsNullOrWhiteSpace(cfg.FileId))
                {
                    action = "create_mod_page_first";
                    notes.Add("Missing modId/fileId in manifest; run create_mod to generate the initial page creation kit.");
                }
                else if (remoteVersion is not null && string.Equals(remoteVersion.Trim(), loaded.Manifest.Version.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    action = "up_to_date";
                }
                else
                {
                    action = string.IsNullOrWhiteSpace(cfg.FileId) ? "upload_new_file" : "push_file_version";
                }
            }
            else
            {
                mode = "staged_kit";
                action = string.IsNullOrWhiteSpace(cfg.ModSlug) ? "stage_create_mod_kit" : "stage_release_kit";
                notes.Add("Platform has no public upload API; run publish_release with dry_run=false to generate a validated Release Staging Kit.");
            }

            if (!artifactExists)
            {
                notes.Add($"Local artifact not found at '{loaded.ResolvedArtifactPath ?? "(unspecified)"}'. Build/package archive before publishing.");
            }

            entries.Add(new SyncPlanEntry
            {
                Site = adapter.SiteId,
                Enabled = true,
                LocalVersion = loaded.Manifest.Version,
                RemoteVersion = remoteVersion,
                RecommendedAction = action,
                Mode = mode,
                RemoteUrl = remoteUrl,
                Notes = notes
            });
        }

        return Serialize(new SyncPlanResult
        {
            ManifestPath = loaded.ManifestPath,
            ModName = loaded.Manifest.Name,
            LocalVersion = loaded.Manifest.Version,
            ArtifactPath = loaded.ResolvedArtifactPath,
            ArtifactExists = artifactExists,
            Targets = entries
        });
    }

    [McpServerTool(Name = "list_site_actions", ReadOnly = true, Idempotent = true)]
    [Description("Inspect all per-site specific actions and their parameter schemas registered for a target mod hosting site.")]
    public string ListSiteActions(
        [Description("Target site ID ('nexusmods' or 'moddb').")] string site)
    {
        var adapter = _registry.GetRequired(site);
        return Serialize(new
        {
            site = adapter.SiteId,
            displayName = adapter.DisplayName,
            capabilities = adapter.Capabilities,
            actions = adapter.SiteActions
        });
    }

    [McpServerTool(Name = "run_site_action", Destructive = true)]
    [Description("Execute a site-specific action discovered via list_site_actions (e.g. nexusmods:list_game_dlcs, nexusmods:get_mod_graphql, moddb:list_rss_updates, moddb:prepare_release_kit). Defaults to dry_run=true.")]
    public async Task<string> RunSiteAction(
        [Description("Target site ID ('nexusmods' or 'moddb').")] string site,
        [Description("Site-specific action name from list_site_actions.")] string action,
        [Description("JSON object string containing the action's parameters, e.g. '{\"game_domain\":\"skyrimspecialedition\"}'.")] string parameters_json = "{}",
        [Description("Preview without live writes or disk mutations. Defaults to true.")] bool? dry_run = null,
        CancellationToken ct = default)
    {
        var effectiveDryRun = dry_run ?? _options.DefaultDryRun;
        var adapter = _registry.GetRequired(site);

        JsonElement parameters;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(parameters_json) ? "{}" : parameters_json);
            parameters = doc.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw new ArgumentException($"Invalid JSON in 'parameters_json': {ex.Message}", nameof(parameters_json), ex);
        }

        var result = await adapter.ExecuteActionAsync(action, parameters, effectiveDryRun, ct);
        return Serialize(result);
    }

    private static List<string> ParseSiteList(string? sites)
    {
        if (string.IsNullOrWhiteSpace(sites))
        {
            return [];
        }

        return sites
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string Serialize(object value) => JsonSerializer.Serialize(value, OutputJsonOptions);
}
