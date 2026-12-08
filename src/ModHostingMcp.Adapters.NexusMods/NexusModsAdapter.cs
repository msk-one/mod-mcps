using System.Net.Http.Json;
using System.Text.Json;
using ModHostingMcp.Core.Adapters;
using ModHostingMcp.Core.Models;
using ModHostingMcp.Core.Services;

namespace ModHostingMcp.Adapters.NexusMods;

/// <summary>
/// Nexus Mods adapter combining REST v1 (auth/legacy), GraphQL v2 (rich queries),
/// REST v3 (official presigned uploads, mod files, versions, changelogs, DLCs, mod page description),
/// and Staged Release Kits for web-only actions (initial mod page creation).
/// </summary>
public sealed partial class NexusModsAdapter : IModSiteAdapter
{
    private readonly HttpClient _http;
    private readonly ICredentialResolver _credentials;
    private readonly ReleaseStager _stager;
    private readonly NexusModsOptions _options;
    private readonly NexusV3UploadClient _v3;

    public NexusModsAdapter(
        HttpClient http,
        ICredentialResolver credentials,
        ReleaseStager stager,
        NexusModsOptions? options = null)
    {
        _http = http;
        _credentials = credentials;
        _stager = stager;
        _options = options ?? new NexusModsOptions();
        _v3 = new NexusV3UploadClient(_http, _options);
    }

    public string SiteId => "nexusmods";
    public string DisplayName => "Nexus Mods";
    public string HomepageUrl => "https://www.nexusmods.com";

    public SiteCapabilities Capabilities { get; } = new()
    {
        CanReadMod = true,
        CanListFiles = true,
        CanCreateModPage = false,
        CanEditModMetadata = true,
        CanUploadNewFile = true,
        CanPushFileVersion = true,
        CanUpdateChangelog = true,
        CanManageDependencies = true,
        SupportsStagedReleaseKit = true,
        AuthType = "Personal API Key (apikey header)",
        AuthEnvVar = NexusModsOptions.ApiKeyEnvVar,
        MarkupFormat = "BBCode",
        Notes = "Official API v3 supports single/multipart file uploads, creating new file entries (POST /mod-files), pushing new versions (POST /mod-files/{id}/versions), renaming files, appending changelogs, game DLC lookups, and reading or replacing a mod page's description and summary (PATCH /mods/{id}). Gallery image uploads and brand-new mod page creation are web-only; page creation is handled via a BBCode staging kit."
    };

    public IReadOnlyList<SiteActionDescriptor> SiteActions { get; } =
    [
        new()
        {
            Name = "upload_blob",
            Description = "Upload a local mod archive to Nexus Mods v3 presigned storage (auto-switches to multipart > 100 MiB), finalise, and poll until available.",
            IsMutating = true,
            SupportsDryRun = true,
            Parameters =
            [
                new() { Name = "archive_path", Type = "string", Required = true, Description = "Path to local mod archive (.zip, .7z, etc.)." }
            ]
        },
        new()
        {
            Name = "create_mod_file",
            Description = "Create a brand-new mod file entry via POST /v3/mod-files from an archive (uploads blob then binds to mod_id).",
            IsMutating = true,
            SupportsDryRun = true,
            Parameters =
            [
                new() { Name = "mod_id", Type = "string", Required = true, Description = "Nexus Mods v3 unique mod ID." },
                new() { Name = "archive_path", Type = "string", Required = true, Description = "Local archive file path." },
                new() { Name = "name", Type = "string", Required = true, Description = "Display name of the file on Nexus Mods." },
                new() { Name = "version", Type = "string", Required = true, Description = "Semantic version string (e.g. 1.0.0)." },
                new() { Name = "category", Type = "string", Required = false, DefaultValue = "main", Description = "One of: main, optional, miscellaneous." },
                new() { Name = "description", Type = "string", Required = false, Description = "Optional file description." }
            ]
        },
        new()
        {
            Name = "push_file_version",
            Description = "Push a new file version onto an existing update chain via POST /v3/mod-files/{file_id}/versions.",
            IsMutating = true,
            SupportsDryRun = true,
            Parameters =
            [
                new() { Name = "file_id", Type = "string", Required = true, Description = "Existing Nexus Mods v3 mod file ID (update chain)." },
                new() { Name = "archive_path", Type = "string", Required = true, Description = "Local archive file path." },
                new() { Name = "name", Type = "string", Required = true, Description = "Display name of the file version." },
                new() { Name = "version", Type = "string", Required = true, Description = "Version string (e.g. 1.2.0)." },
                new() { Name = "category", Type = "string", Required = false, DefaultValue = "main", Description = "One of: main, optional, miscellaneous." },
                new() { Name = "update_mod_version", Type = "boolean", Required = false, DefaultValue = "true", Description = "Update mod page version to match." },
                new() { Name = "archive_existing_file", Type = "boolean", Required = false, DefaultValue = "true", Description = "Move previous file version to Old Files archive." },
                new() { Name = "description", Type = "string", Required = false, Description = "File description, up to 255 characters. Omit to send none." },
                new() { Name = "primary_mod_manager_download", Type = "boolean", Required = false, Description = "Make this the page's default download. Omit to keep what the replaced version had." },
                new() { Name = "allow_mod_manager_download", Type = "boolean", Required = false, Description = "Allow mod manager downloads. Omit to leave it to Nexus." }
            ]
        },
        new()
        {
            Name = "update_mod_file",
            Description = "Rename an existing mod file entry via PUT /v3/mod-files/{file_id}.",
            IsMutating = true,
            SupportsDryRun = true,
            Parameters =
            [
                new() { Name = "file_id", Type = "string", Required = true, Description = "Nexus Mods v3 mod file ID." },
                new() { Name = "name", Type = "string", Required = true, Description = "New display name." }
            ]
        },
        new()
        {
            Name = "add_changelog",
            Description = "Append version changelog entries via POST /v3/mods/{mod_id}/changelogs (additive).",
            IsMutating = true,
            SupportsDryRun = true,
            Parameters =
            [
                new() { Name = "mod_id", Type = "string", Required = true, Description = "Nexus Mods v3 unique mod ID." },
                new() { Name = "version", Type = "string", Required = true, Description = "Version string." },
                new() { Name = "changelog", Type = "string", Required = true, Description = "Changelog text (Markdown auto-converted or plain text)." }
            ]
        },
        new()
        {
            Name = "list_game_dlcs",
            Description = "Fetch available DLCs for a Nexus Mods game domain via GET /v3/games/{game_domain}/dlcs.",
            IsMutating = false,
            SupportsDryRun = false,
            Parameters =
            [
                new() { Name = "game_domain", Type = "string", Required = true, Description = "Game domain slug (e.g. skyrimspecialedition)." }
            ]
        },
        new()
        {
            Name = "get_mod_graphql",
            Description = "Run a read-only GraphQL v2 query against https://api.nexusmods.com/v2/graphql.",
            IsMutating = false,
            SupportsDryRun = false,
            Parameters =
            [
                new() { Name = "query", Type = "string", Required = true, Description = "GraphQL query string (must be a query, not a mutation)." },
                new() { Name = "variables", Type = "object", Required = false, Description = "Optional GraphQL variables JSON object." }
            ]
        },
        new()
        {
            Name = "prepare_mod_page_kit",
            Description = "Generate a Nexus Mods BBCode creation/update kit + /mods/add deep link for web-only page fields.",
            IsMutating = false,
            SupportsDryRun = true,
            Parameters =
            [
                new() { Name = "game_domain", Type = "string", Required = true, Description = "Game domain slug (e.g. skyrimspecialedition)." },
                new() { Name = "name", Type = "string", Required = true, Description = "Mod title." },
                new() { Name = "summary", Type = "string", Required = true, Description = "Short mod summary." },
                new() { Name = "version", Type = "string", Required = false, DefaultValue = "1.0.0", Description = "Initial version." },
                new() { Name = "description_markdown", Type = "string", Required = false, Description = "Markdown README content to convert into Nexus BBCode." },
                new() { Name = "output_dir", Type = "string", Required = false, Description = "Optional output staging directory." }
            ]
        },
        .. PageActions
    ];

    public async Task<AuthStatusResult> ValidateAuthAsync(CancellationToken ct = default)
    {
        var apiKey = _credentials.GetSecret(NexusModsOptions.ApiKeyEnvVar);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return new AuthStatusResult
            {
                Site = SiteId,
                Configured = false,
                Valid = false,
                AuthType = Capabilities.AuthType,
                MaskedCredential = _credentials.Mask(null),
                Message = $"Environment variable {NexusModsOptions.ApiKeyEnvVar} is not set."
            };
        }

        using var req = new HttpRequestMessage(HttpMethod.Get, $"{_options.V1BaseUrl}/users/validate.json");
        req.Headers.Add("apikey", apiKey);
        req.Headers.Add("Accept", "application/json");
        req.Headers.UserAgent.ParseAdd(_options.UserAgent);

        using var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);

        if (!resp.IsSuccessStatusCode)
        {
            return new AuthStatusResult
            {
                Site = SiteId,
                Configured = true,
                Valid = false,
                AuthType = Capabilities.AuthType,
                MaskedCredential = _credentials.Mask(apiKey),
                Message = $"Nexus Mods key validation failed ({(int)resp.StatusCode})."
            };
        }

        string? identity = null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("name", out var nameProp))
            {
                identity = nameProp.GetString();
            }
        }
        catch (JsonException)
        {
            // Ignore malformed response body on identity extraction
        }

        return new AuthStatusResult
        {
            Site = SiteId,
            Configured = true,
            Valid = true,
            Identity = identity,
            AuthType = Capabilities.AuthType,
            MaskedCredential = _credentials.Mask(apiKey),
            Message = identity is null
                ? "Nexus Mods API key is valid."
                : $"Authenticated to Nexus Mods as '{identity}'."
        };
    }

    public async Task<ModSummary> GetModAsync(ModTarget target, CancellationToken ct = default)
    {
        var apiKey = RequireApiKey();
        if (string.IsNullOrWhiteSpace(target.GameDomain) || string.IsNullOrWhiteSpace(target.ModId))
        {
            throw new ArgumentException("Nexus Mods get_mod requires both 'gameDomain' and 'modId'.");
        }

        // Use official v3 endpoint first: GET /games/{game_domain}/mods/{game_scoped_id}
        var root = await _v3.GetModAsync(target.GameDomain, target.ModId, apiKey, ct);
        var data = root.TryGetProperty("data", out var d) ? d : root;

        var id = GetString(data, "id") ?? target.ModId;
        var name = GetString(data, "name") ?? $"Mod {target.ModId}";
        var summary = GetString(data, "summary");
        var version = GetString(data, "version");
        var status = GetString(data, "status");
        var author = GetString(data, "author") ?? GetNestedString(data, "uploader", "name");
        var downloads = GetLong(data, "downloads");
        var endorsements = GetLong(data, "endorsements");
        var updatedAt = GetDateTimeOffset(data, "updated_at");

        var extra = new Dictionary<string, string>();
        if (GetString(data, "uid") is { } uid)
        {
            extra["uid"] = uid;
        }
        if (GetString(data, "game_scoped_id") is { } gsid)
        {
            extra["game_scoped_id"] = gsid;
        }

        return new ModSummary
        {
            Site = SiteId,
            ModId = id,
            GameDomain = target.GameDomain,
            Name = name,
            Summary = summary,
            Author = author,
            Version = version,
            Status = status,
            Downloads = downloads,
            EndorsementsOrLikes = endorsements,
            UpdatedAt = updatedAt,
            WebUrl = $"https://www.nexusmods.com/{target.GameDomain}/mods/{target.ModId}",
            Extra = extra.Count > 0 ? extra : null
        };
    }

    public async Task<IReadOnlyList<ModFileRecord>> ListFilesAsync(ModTarget target, CancellationToken ct = default)
    {
        var apiKey = RequireApiKey();
        if (string.IsNullOrWhiteSpace(target.ModId))
        {
            throw new ArgumentException("Nexus Mods list_mod_files requires 'modId'.");
        }

        var root = await _v3.GetModFilesAsync(target.ModId, apiKey, ct);
        var data = root.TryGetProperty("data", out var d) ? d : root;
        var filesArray = data.TryGetProperty("mod_files", out var mf) && mf.ValueKind == JsonValueKind.Array
            ? mf
            : (data.ValueKind == JsonValueKind.Array ? data : default);

        var results = new List<ModFileRecord>();
        if (filesArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in filesArray.EnumerateArray())
            {
                results.Add(new ModFileRecord
                {
                    Site = SiteId,
                    FileId = GetString(item, "id") ?? string.Empty,
                    Name = GetString(item, "name") ?? "(unnamed file)",
                    Version = GetString(item, "version"),
                    Category = GetString(item, "file_category") ?? GetString(item, "category"),
                    Description = GetString(item, "description"),
                    SizeBytes = GetLong(item, "size_bytes"),
                    IsActive = GetBool(item, "is_active"),
                    VersionsCount = GetInt(item, "versions_count"),
                    UploadedAt = GetDateTimeOffset(item, "last_file_uploaded_at")
                });
            }
        }

        return results;
    }

    public async Task<ModMutationResult> CreateModAsync(CreateModRequest request, bool dryRun, CancellationToken ct = default)
    {
        var gameDomain = string.IsNullOrWhiteSpace(request.GameDomain) ? "<game-domain>" : request.GameDomain.Trim();
        var addUrl = $"https://www.nexusmods.com/{gameDomain}/mods/add";
        var formFields = new Dictionary<string, string>
        {
            ["game_domain"] = gameDomain,
            ["mod_name"] = request.Name,
            ["summary"] = request.Summary,
            ["version"] = request.Version ?? "1.0.0",
            ["license"] = request.License ?? "Standard Nexus Permissions"
        };

        var steps = new List<string>
        {
            $"Open {addUrl} while signed in to your Nexus Mods author account.",
            $"Fill Title ('{request.Name}'), Summary, and initial version ('{request.Version ?? "1.0.0"}').",
            "Paste the generated BBCode description from description.bbcode.",
            "Complete Nexus Mods licensing/permissions checkboxes and save the draft mod page.",
            "Copy the resulting numeric mod_id into mod-manifest.json under targets.nexusmods.modId to enable fully automated API v3 file uploads."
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
                ? $"[DRY RUN] Nexus Mods does not expose POST /mods in public API v3. Running with dry_run=false will generate a Nexus BBCode creation kit at '{kit.StagingDirectory}'."
                : $"Generated Nexus Mods BBCode creation kit at '{kit.StagingDirectory}'. Complete web creation at {addUrl}, then record modId in mod-manifest.json for full API v3 release automation.",
            PlannedSteps = steps,
            Warnings = ["Nexus Mods public API v3 does not support creating brand-new mod pages programmatically; staged BBCode kit workflow used instead."],
            StagedKit = kit
        };
    }

    public async Task<PublishReleaseResult> PublishReleaseAsync(PublishReleaseRequest request, bool dryRun, CancellationToken ct = default)
    {
        var category = NormalizeCategory(request.Category);
        var inspection = await _stager.InspectArchiveAsync(request.ArchivePath, ct);
        var useMultipart = inspection.SizeBytes > _options.MultipartThresholdBytes;
        var isUpdate = !string.IsNullOrWhiteSpace(request.Target.FileId);

        if (!isUpdate && string.IsNullOrWhiteSpace(request.Target.ModId))
        {
            throw new ArgumentException("Nexus Mods publish_release requires either target.fileId (to push a new version) or target.modId (to create a new file slot).");
        }

        var displayName = string.IsNullOrWhiteSpace(request.FileDisplayName)
            ? Path.GetFileNameWithoutExtension(inspection.FileName)
            : request.FileDisplayName;

        var planned = new List<string>
        {
            useMultipart
                ? $"POST {_options.V3BaseUrl}/uploads/multipart ({inspection.FileName}, {inspection.SizeBytes:N0} bytes) -> parallel PUT parts -> CompleteMultipartUpload XML"
                : $"POST {_options.V3BaseUrl}/uploads ({inspection.FileName}, {inspection.SizeBytes:N0} bytes) -> PUT presigned_url",
            $"POST {_options.V3BaseUrl}/uploads/{{id}}/finalise -> poll GET /uploads/{{id}} until state == 'available'",
            isUpdate
                ? $"POST {_options.V3BaseUrl}/mod-files/{request.Target.FileId}/versions (name='{displayName}', version='{request.Version}', category='{category}')"
                : $"POST {_options.V3BaseUrl}/mod-files (mod_id='{request.Target.ModId}', name='{displayName}', version='{request.Version}', category='{category}')"
        };

        var hasChangelog = !string.IsNullOrWhiteSpace(request.ChangelogMarkdown) && !string.IsNullOrWhiteSpace(request.Target.ModId);
        if (hasChangelog)
        {
            planned.Add($"POST {_options.V3BaseUrl}/mods/{request.Target.ModId}/changelogs (version='{request.Version}')");
        }

        var webUrl = !string.IsNullOrWhiteSpace(request.Target.GameDomain) && !string.IsNullOrWhiteSpace(request.Target.ModId)
            ? $"https://www.nexusmods.com/{request.Target.GameDomain}/mods/{request.Target.ModId}?tab=files"
            : null;

        if (dryRun)
        {
            return new PublishReleaseResult
            {
                Site = SiteId,
                Success = true,
                DryRun = true,
                Mode = "dry_run",
                Version = request.Version,
                ArchiveSha256 = inspection.Sha256Hex,
                ArchiveSizeBytes = inspection.SizeBytes,
                ChangelogUpdated = false,
                WebUrl = webUrl,
                Summary = $"[DRY RUN] Validated '{inspection.FileName}' ({inspection.SizeBytes:N0} bytes, SHA-256 {inspection.Sha256Hex[..12]}...). Ready to publish v{request.Version} to Nexus Mods via API v3 ({(useMultipart ? "multipart" : "single-part")}).",
                PlannedSteps = planned
            };
        }

        var apiKey = RequireApiKey();
        var blob = await _v3.UploadAndFinaliseAsync(inspection.FullPath, apiKey, ct);

        string? modFileId = request.Target.FileId;
        string? modFileVersionId = null;

        if (isUpdate)
        {
            var resp = await _v3.CreateModFileVersionAsync(
                request.Target.FileId!,
                new NexusCreateModFileVersionRequest
                {
                    UploadId = blob.UploadId,
                    Name = displayName,
                    Description = request.FileDescription,
                    Version = request.Version,
                    FileCategory = category,
                    PrimaryModManagerDownload = request.PrimaryModManagerDownload,
                    AllowModManagerDownload = request.AllowModManagerDownload,
                    UpdateModVersion = request.UpdateModVersion,
                    ArchiveExistingFile = request.ArchiveExistingFile
                },
                apiKey,
                ct);

            var data = resp.TryGetProperty("data", out var d) ? d : resp;
            modFileVersionId = GetString(data, "id");
        }
        else
        {
            var resp = await _v3.CreateModFileAsync(
                new NexusCreateModFileRequest
                {
                    UploadId = blob.UploadId,
                    ModId = request.Target.ModId!,
                    Name = displayName,
                    Description = request.FileDescription,
                    Version = request.Version,
                    FileCategory = category,
                    PrimaryModManagerDownload = request.PrimaryModManagerDownload ?? true,
                    AllowModManagerDownload = request.AllowModManagerDownload ?? true
                },
                apiKey,
                ct);

            var data = resp.TryGetProperty("data", out var d) ? d : resp;
            modFileId = GetString(data, "id");
        }

        var changelogUpdated = false;
        if (hasChangelog)
        {
            await _v3.AddChangelogEntriesAsync(
                request.Target.ModId!,
                new NexusAddChangelogRequest
                {
                    Version = request.Version,
                    Changelog = request.ChangelogMarkdown!.Trim()
                },
                apiKey,
                ct);
            changelogUpdated = true;
        }

        return new PublishReleaseResult
        {
            Site = SiteId,
            Success = true,
            DryRun = false,
            Mode = "live_api",
            Version = request.Version,
            UploadId = blob.UploadId,
            ModFileId = modFileId,
            ModFileVersionId = modFileVersionId,
            ArchiveSha256 = inspection.Sha256Hex,
            ArchiveSizeBytes = inspection.SizeBytes,
            ChangelogUpdated = changelogUpdated,
            WebUrl = webUrl,
            Summary = $"Published '{displayName}' v{request.Version} to Nexus Mods (uploadId={blob.UploadId}, {(blob.UsedMultipart ? $"multipart/{blob.PartCount} parts" : "single-part")}).",
            PlannedSteps = planned
        };
    }

    public async Task<ModMutationResult> UpdateChangelogAsync(UpdateChangelogRequest request, bool dryRun, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Target.ModId))
        {
            throw new ArgumentException("Nexus Mods update_changelog requires target.modId.");
        }

        var step = $"POST {_options.V3BaseUrl}/mods/{request.Target.ModId}/changelogs (version='{request.Version}')";
        if (dryRun)
        {
            return new ModMutationResult
            {
                Site = SiteId,
                Operation = "update_changelog",
                Success = true,
                DryRun = true,
                Mode = "dry_run",
                ResourceId = request.Target.ModId,
                Summary = $"[DRY RUN] Would append changelog for version '{request.Version}' to Nexus Mods mod '{request.Target.ModId}'.",
                PlannedSteps = [step]
            };
        }

        var apiKey = RequireApiKey();
        await _v3.AddChangelogEntriesAsync(
            request.Target.ModId,
            new NexusAddChangelogRequest
            {
                Version = request.Version,
                Changelog = request.ChangelogMarkdown.Trim()
            },
            apiKey,
            ct);

        return new ModMutationResult
        {
            Site = SiteId,
            Operation = "update_changelog",
            Success = true,
            DryRun = false,
            Mode = "live_api",
            ResourceId = request.Target.ModId,
            Summary = $"Appended changelog entries for v{request.Version} on Nexus Mods mod '{request.Target.ModId}'.",
            PlannedSteps = [step]
        };
    }

    public async Task<SiteActionResult> ExecuteActionAsync(string actionName, JsonElement parameters, bool dryRun, CancellationToken ct = default)
    {
        switch (actionName.Trim().ToLowerInvariant())
        {
            case "upload_blob":
            {
                var archivePath = RequireParam(parameters, "archive_path");
                var inspection = await _stager.InspectArchiveAsync(archivePath, ct);
                var multipart = inspection.SizeBytes > _options.MultipartThresholdBytes;

                if (dryRun)
                {
                    return new SiteActionResult
                    {
                        Site = SiteId,
                        Action = "upload_blob",
                        Success = true,
                        DryRun = true,
                        Summary = $"[DRY RUN] Would upload '{inspection.FileName}' ({inspection.SizeBytes:N0} bytes) using {(multipart ? "multipart" : "single-part")} Nexus v3 upload.",
                        Data = JsonSerializer.SerializeToElement(new { inspection.FullPath, inspection.SizeBytes, inspection.Sha256Hex, multipart })
                    };
                }

                var blob = await _v3.UploadAndFinaliseAsync(inspection.FullPath, RequireApiKey(), ct);
                return new SiteActionResult
                {
                    Site = SiteId,
                    Action = "upload_blob",
                    Success = true,
                    DryRun = false,
                    Summary = $"Uploaded and finalised blob '{blob.UploadId}' (state={blob.State}).",
                    Data = JsonSerializer.SerializeToElement(blob)
                };
            }

            case "create_mod_file":
            {
                var modId = RequireParam(parameters, "mod_id");
                var archivePath = RequireParam(parameters, "archive_path");
                var name = RequireParam(parameters, "name");
                var version = RequireParam(parameters, "version");
                var category = NormalizeCategory(GetOptionalParam(parameters, "category") ?? "main");
                var description = GetOptionalParam(parameters, "description");

                var res = await PublishReleaseAsync(new PublishReleaseRequest
                {
                    Site = SiteId,
                    Target = new ModTarget { Site = SiteId, ModId = modId },
                    Version = version,
                    ArchivePath = archivePath,
                    FileDisplayName = name,
                    FileDescription = description,
                    Category = category
                }, dryRun, ct);

                return new SiteActionResult
                {
                    Site = SiteId,
                    Action = "create_mod_file",
                    Success = res.Success,
                    DryRun = res.DryRun,
                    Summary = res.Summary,
                    Data = JsonSerializer.SerializeToElement(res)
                };
            }

            case "push_file_version":
            {
                var fileId = RequireParam(parameters, "file_id");
                var archivePath = RequireParam(parameters, "archive_path");
                var name = RequireParam(parameters, "name");
                var version = RequireParam(parameters, "version");
                var category = NormalizeCategory(GetOptionalParam(parameters, "category") ?? "main");
                var updateModVersion = GetOptionalBool(parameters, "update_mod_version") ?? true;
                var archiveExisting = GetOptionalBool(parameters, "archive_existing_file") ?? true;

                var res = await PublishReleaseAsync(new PublishReleaseRequest
                {
                    Site = SiteId,
                    Target = new ModTarget { Site = SiteId, FileId = fileId },
                    Version = version,
                    ArchivePath = archivePath,
                    FileDisplayName = name,
                    FileDescription = GetOptionalParam(parameters, "description"),
                    Category = category,
                    UpdateModVersion = updateModVersion,
                    ArchiveExistingFile = archiveExisting,
                    PrimaryModManagerDownload = GetOptionalBool(parameters, "primary_mod_manager_download"),
                    AllowModManagerDownload = GetOptionalBool(parameters, "allow_mod_manager_download")
                }, dryRun, ct);

                return new SiteActionResult
                {
                    Site = SiteId,
                    Action = "push_file_version",
                    Success = res.Success,
                    DryRun = res.DryRun,
                    Summary = res.Summary,
                    Data = JsonSerializer.SerializeToElement(res)
                };
            }

            case "update_mod_file":
            {
                var fileId = RequireParam(parameters, "file_id");
                var name = RequireParam(parameters, "name");
                if (dryRun)
                {
                    return new SiteActionResult
                    {
                        Site = SiteId,
                        Action = "update_mod_file",
                        Success = true,
                        DryRun = true,
                        Summary = $"[DRY RUN] Would rename Nexus mod file '{fileId}' to '{name}' via PUT /v3/mod-files/{fileId}."
                    };
                }

                var updated = await _v3.UpdateModFileAsync(fileId, new NexusUpdateModFileRequest { Name = name }, RequireApiKey(), ct);
                return new SiteActionResult
                {
                    Site = SiteId,
                    Action = "update_mod_file",
                    Success = true,
                    DryRun = false,
                    Summary = $"Renamed Nexus mod file '{fileId}' to '{name}'.",
                    Data = updated
                };
            }

            case "add_changelog":
            {
                var modId = RequireParam(parameters, "mod_id");
                var version = RequireParam(parameters, "version");
                var changelog = RequireParam(parameters, "changelog");
                var res = await UpdateChangelogAsync(new UpdateChangelogRequest
                {
                    Site = SiteId,
                    Target = new ModTarget { Site = SiteId, ModId = modId },
                    Version = version,
                    ChangelogMarkdown = changelog
                }, dryRun, ct);

                return new SiteActionResult
                {
                    Site = SiteId,
                    Action = "add_changelog",
                    Success = res.Success,
                    DryRun = res.DryRun,
                    Summary = res.Summary,
                    Data = JsonSerializer.SerializeToElement(res)
                };
            }

            case "list_game_dlcs":
            {
                var gameDomain = RequireParam(parameters, "game_domain");
                var data = await _v3.GetGameDlcsAsync(gameDomain, RequireApiKey(), ct);
                return new SiteActionResult
                {
                    Site = SiteId,
                    Action = "list_game_dlcs",
                    Success = true,
                    DryRun = false,
                    Summary = $"Retrieved DLC list for game '{gameDomain}'.",
                    Data = data
                };
            }

            case "get_mod_graphql":
            {
                var query = RequireParam(parameters, "query");
                if (query.TrimStart().StartsWith("mutation", StringComparison.OrdinalIgnoreCase))
                {
                    throw new ArgumentException("get_mod_graphql only permits read-only GraphQL queries.");
                }

                object? variables = null;
                if (parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty("variables", out var varsProp))
                {
                    variables = varsProp;
                }

                using var req = new HttpRequestMessage(HttpMethod.Post, _options.V2GraphQlUrl);
                req.Headers.Add("apikey", RequireApiKey());
                req.Headers.Add("Accept", "application/json");
                req.Headers.UserAgent.ParseAdd(_options.UserAgent);
                req.Content = JsonContent.Create(new { query, variables });

                using var resp = await _http.SendAsync(req, ct);
                var body = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode)
                {
                    throw new HttpRequestException($"Nexus GraphQL v2 query failed ({(int)resp.StatusCode}): {body}");
                }

                using var doc = JsonDocument.Parse(body);
                return new SiteActionResult
                {
                    Site = SiteId,
                    Action = "get_mod_graphql",
                    Success = true,
                    DryRun = false,
                    Summary = "Executed Nexus Mods GraphQL v2 query.",
                    Data = doc.RootElement.Clone()
                };
            }

            case "prepare_mod_page_kit":
            {
                var gameDomain = RequireParam(parameters, "game_domain");
                var name = RequireParam(parameters, "name");
                var summary = RequireParam(parameters, "summary");
                var version = GetOptionalParam(parameters, "version") ?? "1.0.0";
                var desc = GetOptionalParam(parameters, "description_markdown");
                var outDir = GetOptionalParam(parameters, "output_dir");

                var res = await CreateModAsync(new CreateModRequest
                {
                    Site = SiteId,
                    GameDomain = gameDomain,
                    Name = name,
                    Summary = summary,
                    Version = version,
                    DescriptionMarkdown = desc,
                    StagingOutputDir = outDir
                }, dryRun, ct);

                return new SiteActionResult
                {
                    Site = SiteId,
                    Action = "prepare_mod_page_kit",
                    Success = res.Success,
                    DryRun = res.DryRun,
                    Summary = res.Summary,
                    Data = JsonSerializer.SerializeToElement(res)
                };
            }

            case "get_mod_page":
                return await GetModPageActionAsync(parameters, ct);

            case "diff_mod_description":
                return await DiffModDescriptionActionAsync(parameters, ct);

            case "update_mod_description":
                return await UpdateModDescriptionActionAsync(parameters, dryRun, ct);

            default:
                throw new KeyNotFoundException($"Unknown Nexus Mods site action '{actionName}'.");
        }
    }

    private string RequireApiKey()
    {
        var apiKey = _credentials.GetSecret(NexusModsOptions.ApiKeyEnvVar);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException($"Missing Nexus Mods credentials. Set environment variable '{NexusModsOptions.ApiKeyEnvVar}'.");
        }

        return apiKey;
    }

    private static string NormalizeCategory(string? raw)
    {
        var lower = (raw ?? "main").Trim().ToLowerInvariant();
        return lower switch
        {
            "main" or "optional" or "miscellaneous" => lower,
            "misc" => "miscellaneous",
            _ => throw new ArgumentException($"Invalid Nexus Mods v3 file_category '{raw}'. Expected 'main', 'optional', or 'miscellaneous'.")
        };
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

    private static bool? GetOptionalBool(JsonElement parameters, string name)
    {
        if (parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty(name, out var prop))
        {
            if (prop.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                return prop.GetBoolean();
            }
            if (prop.ValueKind == JsonValueKind.String && bool.TryParse(prop.GetString(), out var parsed))
            {
                return parsed;
            }
        }
        return null;
    }

    private static string? GetString(JsonElement el, string prop)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var p) && p.ValueKind != JsonValueKind.Null
            ? (p.ValueKind == JsonValueKind.String ? p.GetString() : p.ToString())
            : null;

    private static string? GetNestedString(JsonElement el, string prop1, string prop2)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop1, out var p1) ? GetString(p1, prop2) : null;

    private static long? GetLong(JsonElement el, string prop)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt64(out var v)
            ? v
            : null;

    private static int? GetInt(JsonElement el, string prop)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var v)
            ? v
            : null;

    private static bool? GetBool(JsonElement el, string prop)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var p) && (p.ValueKind is JsonValueKind.True or JsonValueKind.False)
            ? p.GetBoolean()
            : null;

    private static DateTimeOffset? GetDateTimeOffset(JsonElement el, string prop)
        => GetString(el, prop) is { } s && DateTimeOffset.TryParse(s, out var dt) ? dt : null;
}
