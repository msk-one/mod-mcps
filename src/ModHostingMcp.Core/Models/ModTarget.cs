namespace ModHostingMcp.Core.Models;

/// <summary>
/// Normalized identifier pointing to a mod (and optional file slot/update chain) on a hosting site.
/// </summary>
public sealed record ModTarget
{
    public required string Site { get; init; }
    public string? GameDomain { get; init; }
    public string? ModId { get; init; }
    public string? ModSlug { get; init; }
    public string? FileId { get; init; }
    public string? UpdateGroupId { get; init; }
    public string? Url { get; init; }
}
