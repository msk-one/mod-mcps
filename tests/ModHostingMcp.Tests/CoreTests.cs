using ModHostingMcp.Core.Adapters;
using ModHostingMcp.Core.Models;
using ModHostingMcp.Core.Services;
using Xunit;

namespace ModHostingMcp.Tests;

public sealed class CoreTests
{
    [Fact]
    public void MarkdownToBbCode_ConvertsCommonFormatting()
    {
        var md = """
            # My Mod
            ## Features
            - **Fast** and *clean*
            - Docs at [Homepage](https://example.com/mod)
            - Uses `mod-manifest.json`

            ```json
            {"version": "1.0.0"}
            ```
            """;

        var bb = MarkdownToBbCodeConverter.Convert(md);

        Assert.Contains("[size=5][b]My Mod[/b][/size]", bb);
        Assert.Contains("[size=4][b]Features[/b][/size]", bb);
        Assert.Contains("[list]", bb);
        Assert.Contains("[*][b]Fast[/b] and [i]clean[/i]", bb);
        Assert.Contains("[url=https://example.com/mod]Homepage[/url]", bb);
        Assert.Contains("[font=Courier New]mod-manifest.json[/font]", bb);
        Assert.Contains("[/list]", bb);
        Assert.Contains("[code]", bb);
        Assert.Contains("{\"version\": \"1.0.0\"}", bb);
        Assert.Contains("[/code]", bb);
    }

    [Fact]
    public void CredentialResolver_MasksSecretsSafely()
    {
        var resolver = new CredentialResolver(new Dictionary<string, string?>
        {
            ["LONG_KEY"] = "abcd1234567890wxyz",
            ["SHORT_KEY"] = "123456"
        });

        Assert.Equal("abcd1234567890wxyz", resolver.GetSecret("LONG_KEY"));
        Assert.Equal("abcd...wxyz", resolver.Mask(resolver.GetSecret("LONG_KEY")));
        Assert.Equal("******", resolver.Mask(resolver.GetSecret("SHORT_KEY")));
        Assert.Equal("<not-set>", resolver.Mask(resolver.GetSecret("MISSING_KEY")));
    }

    [Fact]
    public async Task ReleaseStager_ComputesSha256_AndRespectsWriteFlag()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"modmcp-stager-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var archivePath = Path.Combine(tempRoot, "demo-mod.zip");
            var payload = "PK_demo-zip-payload"u8.ToArray();
            await File.WriteAllBytesAsync(archivePath, payload);

            var stager = new ReleaseStager();
            var inspection = await stager.InspectArchiveAsync(archivePath);
            Assert.Equal("demo-mod.zip", inspection.FileName);
            Assert.Equal(payload.Length, inspection.SizeBytes);
            Assert.Equal(64, inspection.Sha256Hex.Length);

            // Dry run (writeFiles: false) should not create staging directory
            var dryKit = await stager.StageAsync(
                "moddb", "publish_release", "1.0.0", Path.Combine(tempRoot, "out"),
                "Demo Mod", "Summary", "# Desc", "- Fix bug", inspection,
                new Dictionary<string, string> { ["version"] = "1.0.0" },
                ["https://www.moddb.com/mods/demo/addfile"],
                ["Upload archive"],
                writeFiles: false);
            Assert.False(Directory.Exists(dryKit.StagingDirectory));

            // Live staging (writeFiles: true) creates manifest, instructions, and BBCode files
            var liveKit = await stager.StageAsync(
                "moddb", "publish_release", "1.0.0", Path.Combine(tempRoot, "out"),
                "Demo Mod", "Summary", "# Desc", "- Fix bug", inspection,
                new Dictionary<string, string> { ["version"] = "1.0.0" },
                ["https://www.moddb.com/mods/demo/addfile"],
                ["Upload archive"],
                writeFiles: true);

            Assert.True(File.Exists(liveKit.KitManifestPath));
            Assert.True(File.Exists(liveKit.InstructionsPath));
            Assert.True(File.Exists(liveKit.BbCodeDescriptionPath!));
            Assert.True(File.Exists(liveKit.BbCodeChangelogPath!));

            var bbDesc = await File.ReadAllTextAsync(liveKit.BbCodeDescriptionPath!);
            Assert.Contains("[size=5][b]Desc[/b][/size]", bbDesc);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ManifestLoader_ResolvesRelativeFilesAndTargets()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"modmcp-manifest-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(tempRoot, "dist"));
        try
        {
            await File.WriteAllTextAsync(Path.Combine(tempRoot, "README.md"), "# Hello Mod");
            await File.WriteAllTextAsync(Path.Combine(tempRoot, "CHANGELOG.md"), "- Initial release");
            await File.WriteAllBytesAsync(Path.Combine(tempRoot, "dist", "mod.zip"), [1, 2, 3, 4]);

            var manifestPath = Path.Combine(tempRoot, "mod-manifest.json");
            await File.WriteAllTextAsync(manifestPath, """
                {
                  "id": "demo-mod",
                  "name": "Demo Mod",
                  "version": "1.2.3",
                  "summary": "A demo mod",
                  "descriptionFile": "README.md",
                  "changelogFile": "CHANGELOG.md",
                  "artifact": {
                    "path": "dist/mod.zip",
                    "category": "main"
                  },
                  "targets": {
                    "nexusmods": { "gameDomain": "skyrimspecialedition", "modId": "42", "fileId": "99" },
                    "moddb": { "modSlug": "demo-mod" }
                  }
                }
                """);

            var loaded = await ManifestLoader.LoadAsync(manifestPath);
            Assert.Equal("Demo Mod", loaded.Manifest.Name);
            Assert.Equal("# Hello Mod", loaded.DescriptionMarkdown);
            Assert.Equal("- Initial release", loaded.ChangelogMarkdown);
            Assert.True(File.Exists(loaded.ResolvedArtifactPath));
            Assert.Equal(2, loaded.Manifest.Targets.Count);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task Manifest_ResolvesModDbPreviewImageAndArtifactUrl()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"modmcp-manifest-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var manifestPath = Path.Combine(tempRoot, "mod-manifest.json");
            await File.WriteAllTextAsync(manifestPath, """
                {
                  "id": "demo-mod",
                  "name": "Demo Mod",
                  "version": "1.2.3",
                  "artifact": { "path": "dist/mod.zip", "url": "https://example.com/b.zip" },
                  "targets": {
                    "moddb": { "modSlug": "demo-mod", "previewImage": "art/preview.png" },
                    "nexusmods": { "modId": "42" }
                  }
                }
                """);

            var loaded = await ManifestLoader.LoadAsync(manifestPath);
            Assert.Equal("https://example.com/b.zip", loaded.Manifest.Artifact!.Url);
            Assert.Equal("art/preview.png", loaded.Manifest.Targets["moddb"].PreviewImage);
            Assert.Equal(Path.Combine(tempRoot, "art", "preview.png"), loaded.ResolvePreviewImage(loaded.Manifest.Targets["moddb"]));
            Assert.Null(loaded.ResolvePreviewImage(loaded.Manifest.Targets["nexusmods"]));
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void SiteAdapterRegistry_ResolvesAliasesAndFiltersSites()
    {
        var nexus = new FakeAdapter("nexusmods");
        var moddb = new FakeAdapter("moddb");

        var fullRegistry = new SiteAdapterRegistry([nexus, moddb]);
        Assert.Same(nexus, fullRegistry.GetRequired("nexus"));
        Assert.Same(nexus, fullRegistry.GetRequired("nexus-mods"));
        Assert.Same(moddb, fullRegistry.GetRequired("mod-db"));

        var filteredRegistry = new SiteAdapterRegistry([nexus, moddb], ["nexus"]);
        Assert.Single(filteredRegistry.ListAll());
        Assert.Throws<KeyNotFoundException>(() => filteredRegistry.GetRequired("moddb"));
    }

    private sealed class FakeAdapter(string siteId) : IModSiteAdapter
    {
        public string SiteId { get; } = siteId;
        public string DisplayName => SiteId;
        public string HomepageUrl => "https://example.com";
        public SiteCapabilities Capabilities => new()
        {
            CanReadMod = true, CanListFiles = true, CanCreateModPage = false, CanEditModMetadata = false,
            CanUploadNewFile = false, CanPushFileVersion = false, CanUpdateChangelog = false,
            CanManageDependencies = false, SupportsStagedReleaseKit = true,
            AuthType = "None", AuthEnvVar = "(none)", MarkupFormat = "Markdown"
        };
        public IReadOnlyList<SiteActionDescriptor> SiteActions => [];
        public Task<AuthStatusResult> ValidateAuthAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ModSummary> GetModAsync(ModTarget target, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<ModFileRecord>> ListFilesAsync(ModTarget target, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ModMutationResult> CreateModAsync(CreateModRequest request, bool dryRun, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<PublishReleaseResult> PublishReleaseAsync(PublishReleaseRequest request, bool dryRun, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ModMutationResult> UpdateChangelogAsync(UpdateChangelogRequest request, bool dryRun, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<SiteActionResult> ExecuteActionAsync(string actionName, System.Text.Json.JsonElement parameters, bool dryRun, CancellationToken ct = default) => throw new NotImplementedException();
    }
}
