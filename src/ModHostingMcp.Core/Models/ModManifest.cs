using System.Text.Json.Serialization;

namespace ModHostingMcp.Core.Models;

/// <summary>
/// Cross-platform mod manifest (mod-manifest.json) mapping one local mod repository
/// to multiple hosting sites (NexusMods, ModDB, and future adapters).
/// </summary>
public sealed record ModManifest
{
    [JsonPropertyName("schemaVersion")]
    public string SchemaVersion { get; init; } = "1.0";

    [JsonPropertyName("id")]
    public required string Id { get; init; }

    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("version")]
    public required string Version { get; init; }

    [JsonPropertyName("summary")]
    public string Summary { get; init; } = string.Empty;

    [JsonPropertyName("descriptionFile")]
    public string? DescriptionFile { get; init; }

    [JsonPropertyName("changelogFile")]
    public string? ChangelogFile { get; init; }

    [JsonPropertyName("license")]
    public string? License { get; init; }

    [JsonPropertyName("homepageUrl")]
    public string? HomepageUrl { get; init; }

    [JsonPropertyName("tags")]
    public IReadOnlyList<string> Tags { get; init; } = [];

    [JsonPropertyName("artifact")]
    public ModArtifactSpec? Artifact { get; init; }

    [JsonPropertyName("targets")]
    public Dictionary<string, ModSiteTargetConfig> Targets { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed record ModArtifactSpec
{
    /// <summary>Local archive, relative to the manifest. Optional when <see cref="Url"/> is set and every target can fetch from a URL.</summary>
    [JsonPropertyName("path")]
    public string? Path { get; init; }

    [JsonPropertyName("url")]
    public string? Url { get; init; }

    [JsonPropertyName("displayName")]
    public string? DisplayName { get; init; }

    [JsonPropertyName("category")]
    public string Category { get; init; } = "main";

    [JsonPropertyName("releaseType")]
    public string ReleaseType { get; init; } = "release";

    [JsonPropertyName("archiveExistingFile")]
    public bool ArchiveExistingFile { get; init; } = true;

    [JsonPropertyName("updateModVersion")]
    public bool UpdateModVersion { get; init; } = true;
}

public sealed record ModSiteTargetConfig
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; init; } = true;

    [JsonPropertyName("gameDomain")]
    public string? GameDomain { get; init; }

    [JsonPropertyName("modId")]
    public string? ModId { get; init; }

    [JsonPropertyName("modSlug")]
    public string? ModSlug { get; init; }

    [JsonPropertyName("fileId")]
    public string? FileId { get; init; }

    [JsonPropertyName("updateGroupId")]
    public string? UpdateGroupId { get; init; }

    [JsonPropertyName("category")]
    public string? Category { get; init; }

    [JsonPropertyName("previewImage")]
    public string? PreviewImage { get; init; }

    [JsonPropertyName("stagingDir")]
    public string? StagingDir { get; init; }

    [JsonPropertyName("extra")]
    public Dictionary<string, string>? Extra { get; init; }
}
