namespace ModHostingMcp.Core.Models;

public sealed record SiteActionParameter
{
    public required string Name { get; init; }
    public required string Type { get; init; }
    public required bool Required { get; init; }
    public required string Description { get; init; }
    public string? DefaultValue { get; init; }
}

/// <summary>
/// Describes a site-specific action exposed via list_site_actions / run_site_action.
/// </summary>
public sealed record SiteActionDescriptor
{
    public required string Name { get; init; }
    public required string Description { get; init; }
    public required bool IsMutating { get; init; }
    public required bool SupportsDryRun { get; init; }
    public required IReadOnlyList<SiteActionParameter> Parameters { get; init; }
}
