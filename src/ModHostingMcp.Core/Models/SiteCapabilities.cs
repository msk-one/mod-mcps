namespace ModHostingMcp.Core.Models;

/// <summary>
/// Machine-readable capability matrix declared by each mod hosting site adapter.
/// Agents inspect this before invoking mutations so they know whether a site
/// supports live API writes or falls back to a staged release kit.
/// </summary>
public sealed record SiteCapabilities
{
    public required bool CanReadMod { get; init; }
    public required bool CanListFiles { get; init; }
    public required bool CanCreateModPage { get; init; }
    public required bool CanEditModMetadata { get; init; }
    public required bool CanUploadNewFile { get; init; }
    public required bool CanPushFileVersion { get; init; }
    public required bool CanUpdateChangelog { get; init; }
    public required bool CanManageDependencies { get; init; }
    public required bool SupportsStagedReleaseKit { get; init; }
    public required string AuthType { get; init; }
    public required string AuthEnvVar { get; init; }
    public required string MarkupFormat { get; init; }
    public string? Notes { get; init; }

    /// <summary>True when the site can fetch a release from a URL, so publish_release needs no local archive_path.</summary>
    public bool CanPublishFromUrl { get; init; }
}
