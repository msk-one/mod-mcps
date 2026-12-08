using System.Text.Json;
using ModHostingMcp.Core.Models;

namespace ModHostingMcp.Core.Adapters;

/// <summary>
/// Unified contract implemented by every mod hosting site adapter.
/// </summary>
public interface IModSiteAdapter
{
    string SiteId { get; }
    string DisplayName { get; }
    string HomepageUrl { get; }
    SiteCapabilities Capabilities { get; }
    IReadOnlyList<SiteActionDescriptor> SiteActions { get; }

    Task<AuthStatusResult> ValidateAuthAsync(CancellationToken ct = default);
    Task<ModSummary> GetModAsync(ModTarget target, CancellationToken ct = default);
    Task<IReadOnlyList<ModFileRecord>> ListFilesAsync(ModTarget target, CancellationToken ct = default);
    Task<ModMutationResult> CreateModAsync(CreateModRequest request, bool dryRun, CancellationToken ct = default);
    Task<PublishReleaseResult> PublishReleaseAsync(PublishReleaseRequest request, bool dryRun, CancellationToken ct = default);
    Task<ModMutationResult> UpdateChangelogAsync(UpdateChangelogRequest request, bool dryRun, CancellationToken ct = default);
    Task<SiteActionResult> ExecuteActionAsync(string actionName, JsonElement parameters, bool dryRun, CancellationToken ct = default);
}
