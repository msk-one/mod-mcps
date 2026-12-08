namespace ModHostingMcp.Core.Models;

public sealed record ModFileRecord
{
    public required string Site { get; init; }
    public required string FileId { get; init; }
    public required string Name { get; init; }
    public string? Version { get; init; }
    public string? Category { get; init; }
    public string? Description { get; init; }
    public long? SizeBytes { get; init; }
    public bool? IsActive { get; init; }
    public int? VersionsCount { get; init; }
    public string? WebUrl { get; init; }
    public DateTimeOffset? UploadedAt { get; init; }
}
