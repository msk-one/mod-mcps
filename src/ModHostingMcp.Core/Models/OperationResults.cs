using System.Text.Json;

namespace ModHostingMcp.Core.Models;

public sealed record AuthStatusResult
{
    public required string Site { get; init; }
    public required bool Configured { get; init; }
    public required bool Valid { get; init; }
    public string? Identity { get; init; }
    public string? AuthType { get; init; }
    public string? MaskedCredential { get; init; }
    public required string Message { get; init; }
}

public sealed record CreateModRequest
{
    public required string Site { get; init; }
    public required string Name { get; init; }
    public required string Summary { get; init; }
    public string? GameDomain { get; init; }
    public string? ModSlug { get; init; }
    public string? DescriptionMarkdown { get; init; }
    public string? Version { get; init; }
    public string? License { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = [];
    public string? StagingOutputDir { get; init; }
}

public sealed record PublishReleaseRequest
{
    public required string Site { get; init; }
    public required ModTarget Target { get; init; }
    public required string Version { get; init; }
    public required string ArchivePath { get; init; }
    public string? FileDisplayName { get; init; }
    public string? FileDescription { get; init; }
    public string Category { get; init; } = "main";
    public string? ChangelogMarkdown { get; init; }
    public string? DescriptionMarkdown { get; init; }
    public bool UpdateModVersion { get; init; } = true;
    public bool ArchiveExistingFile { get; init; } = true;
    /// <summary>Null leaves it to the site: a new file defaults to true, and a new version keeps what the version it replaces had.</summary>
    public bool? PrimaryModManagerDownload { get; init; }
    /// <summary>Null leaves it to the site: a new file defaults to true, and a new version is not changed.</summary>
    public bool? AllowModManagerDownload { get; init; }
    public string? StagingOutputDir { get; init; }
    /// <summary>Public URL of the archive, for sites that fetch it themselves (ModDB). Null means upload the local ArchivePath.</summary>
    public string? ArchiveUrl { get; init; }
    /// <summary>Local preview image, for sites that require one on new files and news articles (ModDB). Nexus ignores it.</summary>
    public string? PreviewImagePath { get; init; }
}

public sealed record UpdateChangelogRequest
{
    public required string Site { get; init; }
    public required ModTarget Target { get; init; }
    public required string Version { get; init; }
    public required string ChangelogMarkdown { get; init; }
    public string? StagingOutputDir { get; init; }
    /// <summary>Local preview image for the news article (ModDB). Nexus ignores it.</summary>
    public string? PreviewImagePath { get; init; }
}

public sealed record StagedReleaseKit
{
    public required string Site { get; init; }
    public required string StagingDirectory { get; init; }
    public required string KitManifestPath { get; init; }
    public required string InstructionsPath { get; init; }
    public string? BbCodeDescriptionPath { get; init; }
    public string? BbCodeChangelogPath { get; init; }
    public string? ArchivePath { get; init; }
    public long? ArchiveSizeBytes { get; init; }
    public string? ArchiveSha256 { get; init; }
    public required IReadOnlyList<string> DeepLinks { get; init; }
    public required IReadOnlyList<string> ManualSteps { get; init; }
}

public sealed record ModMutationResult
{
    public required string Site { get; init; }
    public required string Operation { get; init; }
    public required bool Success { get; init; }
    public required bool DryRun { get; init; }
    public required string Mode { get; init; } // "live_api", "dry_run", "staged_kit"
    public string? ResourceId { get; init; }
    public string? WebUrl { get; init; }
    public required string Summary { get; init; }
    public IReadOnlyList<string> PlannedSteps { get; init; } = [];
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public StagedReleaseKit? StagedKit { get; init; }
}

public sealed record PublishReleaseResult
{
    public required string Site { get; init; }
    public required bool Success { get; init; }
    public required bool DryRun { get; init; }
    public required string Mode { get; init; } // "live_api", "dry_run", "staged_kit"
    public required string Version { get; init; }
    public string? UploadId { get; init; }
    public string? ModFileId { get; init; }
    public string? ModFileVersionId { get; init; }
    public string? ArchiveSha256 { get; init; }
    public long? ArchiveSizeBytes { get; init; }
    public bool ChangelogUpdated { get; init; }
    public string? WebUrl { get; init; }
    public required string Summary { get; init; }
    public IReadOnlyList<string> PlannedSteps { get; init; } = [];
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public StagedReleaseKit? StagedKit { get; init; }
}

public sealed record SiteActionResult
{
    public required string Site { get; init; }
    public required string Action { get; init; }
    public required bool Success { get; init; }
    public required bool DryRun { get; init; }
    public required string Summary { get; init; }
    public JsonElement? Data { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

public sealed record SyncPlanEntry
{
    public required string Site { get; init; }
    public required bool Enabled { get; init; }
    public required string LocalVersion { get; init; }
    public string? RemoteVersion { get; init; }
    public required string RecommendedAction { get; init; }
    public required string Mode { get; init; }
    public string? RemoteUrl { get; init; }
    public IReadOnlyList<string> Notes { get; init; } = [];
}

public sealed record SyncPlanResult
{
    public required string ManifestPath { get; init; }
    public required string ModName { get; init; }
    public required string LocalVersion { get; init; }
    public string? ArtifactPath { get; init; }
    public bool ArtifactExists { get; init; }
    public required IReadOnlyList<SyncPlanEntry> Targets { get; init; }
}
