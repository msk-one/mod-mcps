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
    private sealed class StubAdapter(string siteId, Func<PublishReleaseRequest, PublishReleaseResult> publish, bool fromUrl = false) : IModSiteAdapter
    {
        public int Publishes { get; private set; }
        public PublishReleaseRequest? LastRequest { get; private set; }
        public string SiteId => siteId;
        public string DisplayName => siteId;
        public string HomepageUrl => $"https://{siteId}.test";
        public SiteCapabilities Capabilities => new()
        {
            CanReadMod = true, CanListFiles = true, CanCreateModPage = false, CanEditModMetadata = false,
            CanUploadNewFile = true, CanPushFileVersion = true, CanUpdateChangelog = false, CanManageDependencies = false,
            SupportsStagedReleaseKit = false, AuthType = "test", AuthEnvVar = "TEST", MarkupFormat = "text",
            CanPublishFromUrl = fromUrl
        };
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
            LastRequest = request;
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

    private string UrlOnlyManifest(bool withNexus)
    {
        var targets = "\"moddb\": { \"modSlug\": \"my-mod\" }" +
            (withNexus ? ", \"nexusmods\": { \"gameDomain\": \"skyrimspecialedition\", \"modId\": \"100\" }" : "");
        var path = Path.Combine(_dir, "url-manifest.json");
        File.WriteAllText(path, $$"""
            {
              "id": "my-mod",
              "name": "My Mod",
              "version": "1.5.0",
              "artifact": { "url": "https://cdn.example/my-mod-1.5.0.zip" },
              "targets": { {{targets}} }
            }
            """);
        return path;
    }

    [Fact]
    public async Task PublishRelease_Direct_ArchiveUrlWithoutPath_ReachesUrlSite()
    {
        var moddb = new StubAdapter("moddb", Published, fromUrl: true);
        var tools = new ModHostingTools(new SiteAdapterRegistry([moddb]), new ServerOptions());

        await tools.PublishRelease(sites: "moddb", version: "1.5.0", archive_url: "https://cdn.example/a.zip", mod_slug: "my-mod", dry_run: true);

        Assert.Equal(1, moddb.Publishes);
        Assert.Equal("https://cdn.example/a.zip", moddb.LastRequest!.ArchiveUrl);
        Assert.Equal(string.Empty, moddb.LastRequest.ArchivePath);
    }

    [Fact]
    public async Task PublishRelease_Direct_ArchiveUrlWithoutPath_StillNeedsPathForOtherSites()
    {
        var nexus = new StubAdapter("nexusmods", Published);
        var tools = new ModHostingTools(new SiteAdapterRegistry([nexus]), new ServerOptions());

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => tools.PublishRelease(
            sites: "nexusmods", version: "1.5.0", archive_url: "https://cdn.example/a.zip", mod_id: "100", dry_run: true));

        Assert.Contains("archive_path", ex.Message);
        Assert.Equal(0, nexus.Publishes);
    }

    [Fact]
    public async Task PublishRelease_Manifest_ArtifactUrlOnly_PublishesToUrlSite()
    {
        var moddb = new StubAdapter("moddb", Published, fromUrl: true);
        var tools = new ModHostingTools(new SiteAdapterRegistry([moddb]), new ServerOptions());

        await tools.PublishRelease(manifest_path: UrlOnlyManifest(withNexus: false), dry_run: true);

        Assert.Equal(1, moddb.Publishes);
        Assert.Equal("https://cdn.example/my-mod-1.5.0.zip", moddb.LastRequest!.ArchiveUrl);
    }

    [Fact]
    public async Task PublishRelease_Manifest_ArtifactUrlOnly_RefusesBeforePublishingWhenASiteNeedsAFile()
    {
        var nexus = new StubAdapter("nexusmods", Published);
        var moddb = new StubAdapter("moddb", Published, fromUrl: true);
        var tools = new ModHostingTools(new SiteAdapterRegistry([nexus, moddb]), new ServerOptions());

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            tools.PublishRelease(manifest_path: UrlOnlyManifest(withNexus: true), dry_run: true));

        Assert.Contains("nexusmods", ex.Message);
        Assert.Equal(0, nexus.Publishes);
        Assert.Equal(0, moddb.Publishes);
    }
}
