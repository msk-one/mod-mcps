using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using ModHostingMcp.Adapters.ModDb;
using ModHostingMcp.Core.Models;
using ModHostingMcp.Core.Services;
using Xunit;

namespace ModHostingMcp.Tests;

public sealed class ModDbAdapterTests
{
    private const string SampleModDbHtml = """
        <!DOCTYPE html>
        <html>
        <head>
          <title>Skyrim Overhaul mod - ModDB</title>
          <meta property="og:title" content="Skyrim Overhaul" />
          <meta property="og:description" content="Complete lighting and weather overhaul." />
        </head>
        <body>
          <div class="profile">
            <div class="row"><h5>Creator</h5><span class="summary">ModTeamAlpha</span></div>
            <div class="row"><h5>Game</h5><span class="summary">Skyrim</span></div>
            <div class="row"><h5>Status</h5><span class="summary">Released</span></div>
            <div class="row"><h5>Version</h5><span class="summary">1.4.2</span></div>
            <div class="row"><h5>Visits</h5><span class="summary">125,430 (42 today)</span></div>
          </div>
        </body>
        </html>
        """;

    private const string SampleDownloadsRss = """
        <?xml version="1.0" encoding="UTF-8"?>
        <rss version="2.0">
          <channel>
            <title>Skyrim Overhaul Downloads</title>
            <item>
              <title>Skyrim Overhaul v1.4.2 Full Installer</title>
              <link>https://www.moddb.com/mods/skyrim-overhaul/downloads/skyrim-overhaul-142</link>
              <description>Latest release with performance improvements.</description>
              <pubDate>Thu, 19 Nov 2026 12:00:00 +0000</pubDate>
            </item>
          </channel>
        </rss>
        """;

    [Fact]
    public async Task GetMod_AndListFiles_ParsesHtmlAndRssCleanly()
    {
        var handler = new RecordingHttpHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url == "https://mock.moddb.test/mods/skyrim-overhaul")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(SampleModDbHtml, Encoding.UTF8, "text/html")
                };
            }
            if (url == "https://mock.moddb.test/mods/skyrim-overhaul/downloads/feed/rss.xml")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(SampleDownloadsRss, Encoding.UTF8, "application/rss+xml")
                };
            }
            throw new InvalidOperationException($"Unexpected ModDB URL: {url}");
        });

        var adapter = new ModDbAdapter(
            new HttpClient(handler),
            new ReleaseStager(),
            new ModDbOptions { BaseUrl = "https://mock.moddb.test" });

        var mod = await adapter.GetModAsync(new ModTarget { Site = "moddb", ModSlug = "skyrim-overhaul" });
        Assert.Equal("Skyrim Overhaul", mod.Name);
        Assert.Equal("ModTeamAlpha", mod.Author);
        Assert.Equal("Skyrim", mod.GameDomain);
        Assert.Equal("1.4.2", mod.Version);
        Assert.Equal(125430, mod.Downloads);

        var files = await adapter.ListFilesAsync(new ModTarget { Site = "moddb", ModSlug = "skyrim-overhaul" });
        Assert.Single(files);
        Assert.Equal("skyrim-overhaul-142", files[0].FileId);
        Assert.Equal("1.4.2", files[0].Version);
    }

    [Fact]
    public async Task GetMod_FollowsRedirectToCanonicalUrl_WithoutCookie()
    {
        var cookies = new List<bool>();
        var handler = new RecordingHttpHandler(req =>
        {
            cookies.Add(req.Headers.Contains("Cookie"));
            if (req.RequestUri!.AbsolutePath == "/mods/skyrim-overhaul-old")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.MovedPermanently);
                redirect.Headers.Location = new Uri("/mods/skyrim-overhaul", UriKind.Relative);
                return redirect;
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(SampleModDbHtml, Encoding.UTF8, "text/html")
            };
        });
        var adapter = new ModDbAdapter(
            new HttpClient(handler),
            new ReleaseStager(),
            new ModDbOptions { BaseUrl = "https://mock.moddb.test" },
            new CredentialResolver(new Dictionary<string, string?> { [ModDbOptions.SessionCookieEnvVar] = null }));

        var mod = await adapter.GetModAsync(new ModTarget { Site = "moddb", ModSlug = "skyrim-overhaul-old" });

        Assert.Equal("Skyrim Overhaul", mod.Name);
        Assert.Equal(2, handler.Calls.Count);
        Assert.DoesNotContain(true, cookies);
    }

    [Fact]
    public async Task GetMod_DetectsAntiBotChallenge_AndRefusesBypass()
    {
        var handler = new RecordingHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent("<html><title>Just a moment...</title><div class='cf-challenge'></div></html>", Encoding.UTF8, "text/html")
        });

        var adapter = new ModDbAdapter(
            new HttpClient(handler),
            new ReleaseStager(),
            new ModDbOptions { BaseUrl = "https://mock.moddb.test" });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            adapter.GetModAsync(new ModTarget { Site = "moddb", ModSlug = "blocked-mod" }));

        Assert.Contains("does not bypass CAPTCHA", ex.Message);
    }

    [Fact]
    public void EnsureRobotsAllowed_BlocksDownloadsStart()
    {
        Assert.Throws<InvalidOperationException>(() =>
            ModDbAdapter.EnsureRobotsAllowed("https://www.moddb.com/downloads/start/12345"));
    }

    [Fact]
    public async Task PublishRelease_GeneratesValidatedStagedReleaseKit()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"modmcp-moddb-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var archivePath = Path.Combine(tempRoot, "skyrim-overhaul-2.0.0.zip");
            await File.WriteAllBytesAsync(archivePath, "fake-moddb-archive"u8.ToArray());

            var adapter = new ModDbAdapter(
                new HttpClient(new RecordingHttpHandler(_ => throw new InvalidOperationException("No HTTP needed for staging"))),
                new ReleaseStager(),
                new ModDbOptions { BaseUrl = "https://www.moddb.com" },
                new CredentialResolver(new Dictionary<string, string?> { [ModDbOptions.SessionCookieEnvVar] = null }));

            var res = await adapter.PublishReleaseAsync(new PublishReleaseRequest
            {
                Site = "moddb",
                Target = new ModTarget { Site = "moddb", ModSlug = "skyrim-overhaul" },
                Version = "2.0.0",
                ArchivePath = archivePath,
                ChangelogMarkdown = "## 2.0.0\n- New weather presets",
                StagingOutputDir = Path.Combine(tempRoot, "staging")
            }, dryRun: false);

            Assert.True(res.Success);
            Assert.Equal("staged_kit", res.Mode);
            Assert.Equal("https://www.moddb.com/mods/skyrim-overhaul/addfile", res.WebUrl);
            Assert.NotNull(res.StagedKit);
            Assert.True(File.Exists(res.StagedKit!.KitManifestPath));
            Assert.True(File.Exists(res.StagedKit.InstructionsPath));
            Assert.True(File.Exists(res.StagedKit.BbCodeChangelogPath!));

            var bbChangelog = await File.ReadAllTextAsync(res.StagedKit.BbCodeChangelogPath!);
            Assert.Contains("[size=4][b]2.0.0[/b][/size]", bbChangelog);
            Assert.Contains("[*]New weather presets", bbChangelog);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task SiteAction_ValidateArchive_ReturnsSha256AndSize()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"modmcp-val-{Guid.NewGuid():N}.7z");
        await File.WriteAllBytesAsync(tempPath, [10, 20, 30, 40]);
        try
        {
            var adapter = new ModDbAdapter(new HttpClient(), new ReleaseStager());
            var res = await adapter.ExecuteActionAsync(
                "validate_archive",
                JsonDocument.Parse(JsonSerializer.Serialize(new { archive_path = tempPath })).RootElement,
                dryRun: true);

            Assert.True(res.Success);
            Assert.Contains("4 bytes", res.Summary);
        }
        finally
        {
            File.Delete(tempPath);
        }
    }

    [Fact]
    public async Task ModDbCalls_SharePacingAcrossOperations()
    {
        var handler = new RecordingHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "<div id='searchbox'><span class='member'><a href='/members/tester'>tester</a></span></div>",
                Encoding.UTF8, "text/html")
        });
        var adapter = new ModDbAdapter(
            new HttpClient(handler),
            new ReleaseStager(),
            new ModDbOptions { BaseUrl = "https://mock.moddb.test", MinRequestInterval = TimeSpan.FromMilliseconds(300) },
            new CredentialResolver(new Dictionary<string, string?> { [ModDbOptions.SessionCookieEnvVar] = "abcdefghijkl" }));

        var clock = Stopwatch.StartNew();
        await adapter.ValidateAuthAsync();
        await adapter.ValidateAuthAsync();

        Assert.Equal(2, handler.Calls.Count);
        Assert.True(clock.Elapsed >= TimeSpan.FromMilliseconds(250), $"Second call was not paced: {clock.Elapsed.TotalMilliseconds} ms");
    }

    [Theory]
    [InlineData("<div class=\"title\"><h2 itemprop=\"name\"><a href=\"/mods/obmp\">OBMP - Oblivion Remastered Multiplayer</a></h2></div><meta property=\"og:title\" content=\"OBMP - Oblivion Remastered Multiplayer mod\" />")]
    [InlineData("<meta property=\"og:title\" content=\"OBMP - Oblivion Remastered Multiplayer mod\" />")]
    public void ParseModPage_ReadsThePlainName(string html)
    {
        var mod = ModDbHtmlParser.ParseModPage($"<html><head></head><body>{html}</body></html>", "obmp", "https://www.moddb.com/mods/obmp");
        Assert.Equal("OBMP - Oblivion Remastered Multiplayer", mod.Name);
    }
}
