namespace ModHostingMcp.Core.Models;

public sealed record ModSummary
{
    public required string Site { get; init; }
    public required string ModId { get; init; }
    public required string Name { get; init; }
    public string? GameDomain { get; init; }
    public string? Summary { get; init; }
    public string? Author { get; init; }
    public string? Version { get; init; }
    public string? Status { get; init; }
    public string? WebUrl { get; init; }
    public long? Downloads { get; init; }
    public long? EndorsementsOrLikes { get; init; }
    public DateTimeOffset? UpdatedAt { get; init; }
    public IReadOnlyDictionary<string, string>? Extra { get; init; }
}
