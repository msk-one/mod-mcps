using System.Text.Json;
using ModHostingMcp.Core.Adapters;
using ModHostingMcp.Core.Models;
using ModHostingMcp.Server;
using ModHostingMcp.Server.Tools;
using Xunit;

namespace ModHostingMcp.Tests;

public sealed class PublishReleaseToolTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("modmcp-publish-tool-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    /// <summary>An adapter whose publish is a callback; nothing else is used by publish_release.</summary>
    private sealed class StubAdapter(string siteId, Func<PublishReleaseRequest, PublishReleaseResult> publish) : IModSiteAdapter
    {
        public int Publishes { get; private set; }
        public string SiteId => siteId;
        public string DisplayName => siteId;
        public string HomepageUrl => $"https://{siteId}.test";
        public SiteCapabilities Capabilities => throw new NotSupportedException();
        public IReadOnlyList<SiteActionDescriptor> SiteActions => [];
        public Task<AuthStatusResult> ValidateAuthAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ModSummary> GetModAsync(ModTarget target, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<ModFileRecord>> ListFilesAsync(ModTarget target, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ModMutationResult> CreateModAsync(CreateModRequest request, bool dryRun, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ModMutationResult> UpdateChangelogAsync(UpdateChangelogRequest request, bool dryRun, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SiteActionResult> ExecuteActionAsync(string actionName, JsonElement parameters, bool dryRun, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<PublishReleaseResult> PublishReleaseAsync(PublishReleaseRequest request, bool dryRun, CancellationToken ct = default)
        {
            Publishes++;
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(publish(request));
        }
    }

    private static PublishReleaseResult Published(PublishReleaseRequest req) => new()
    {
        Site = req.Site,
        Success = true,
        DryRun = false,
        Mode = "live_api",
        Version = req.Version,
        UploadId = "nexus-upload-1",
        Summary = "Published to Nexus Mods."
    };

    private string Manifest(bool modDbFirst)
    {
        File.WriteAllBytes(Path.Combine(_dir, "my-mod-1.5.0.zip"), "zip"u8.ToArray());
        var nexus = "\"nexusmods\": { \"gameDomain\": \"skyrimspecialedition\", \"modId\": \"100\", \"fileId\": \"200\" }";
        var moddb = "\"moddb\": { \"modSlug\": \"my-mod\" }";
        var targets = modDbFirst ? $"{moddb}, {nexus}" : $"{nexus}, {moddb}";
        var path = Path.Combine(_dir, "mod-manifest.json");
        File.WriteAllText(path, $$"""
            {
              "id": "my-mod",
              "name": "My Mod",
              "version": "1.5.0",
              "summary": "Great mod",
              "artifact": { "path": "my-mod-1.5.0.zip" },
              "targets": { {{targets}} }
            }
            """);
        return path;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublishRelease_ManifestLoop_ModDbExceptionKeepsNexusResult(bool modDbFirst)
    {
        var nexus = new StubAdapter("nexusmods", Published);
        var moddb = new StubAdapter("moddb", _ => throw new HttpRequestException("Name or service not known (www.moddb.com:443)"));
        var tools = new ModHostingTools(new SiteAdapterRegistry([nexus, moddb]), new ServerOptions());

        var json = await tools.PublishRelease(manifest_path: Manifest(modDbFirst), dry_run: false);

        Assert.Equal(1, nexus.Publishes);
        Assert.Equal(1, moddb.Publishes);
        var results = JsonDocument.Parse(json).RootElement.GetProperty("results").EnumerateArray().ToList();
        Assert.Equal(2, results.Count);

        var nexusResult = Assert.Single(results, r => r.GetProperty("site").GetString() == "nexusmods");
        Assert.True(nexusResult.GetProperty("success").GetBoolean());
        Assert.Equal("nexus-upload-1", nexusResult.GetProperty("uploadId").GetString());

        var modDbResult = Assert.Single(results, r => r.GetProperty("site").GetString() == "moddb");
        Assert.False(modDbResult.GetProperty("success").GetBoolean());
        var summary = modDbResult.GetProperty("summary").GetString()!;
        Assert.Contains("Name or service not known", summary);
        Assert.Contains("sites=moddb", summary);
        Assert.Contains("check the site before retrying", summary);
    }

    [Fact]
    public async Task PublishRelease_ManifestLoop_CallerCancellationStillThrows()
    {
        using var cts = new CancellationTokenSource();
        var nexus = new StubAdapter("nexusmods", Published);
        var moddb = new StubAdapter("moddb", _ =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        });
        var tools = new ModHostingTools(new SiteAdapterRegistry([moddb, nexus]), new ServerOptions());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            tools.PublishRelease(manifest_path: Manifest(modDbFirst: true), dry_run: false, ct: cts.Token));
        Assert.Equal(0, nexus.Publishes);
    }
}
