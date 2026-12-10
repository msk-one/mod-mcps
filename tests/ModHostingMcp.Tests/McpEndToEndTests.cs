using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using ModHostingMcp.Adapters.ModDb;
using ModHostingMcp.Adapters.NexusMods;
using ModHostingMcp.Client;
using ModHostingMcp.Core.Services;
using ModHostingMcp.Server;
using Xunit;

namespace ModHostingMcp.Tests;

public sealed class McpEndToEndTests
{
    [Fact]
    public async Task StreamableHttp_ClientAndServer_FullProtocolAndMultiSitePublishFlow()
    {
        var port = GetFreeTcpPort();
        var tempRoot = Path.Combine(Path.GetTempPath(), $"modmcp-e2e-http-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var archivePath = Path.Combine(tempRoot, "my-mod-1.5.0.zip");
            await File.WriteAllBytesAsync(archivePath, "fake-release-archive-bytes"u8.ToArray());
            await File.WriteAllTextAsync(Path.Combine(tempRoot, "README.md"), "# My Mod\nAwesome mod.");
            await File.WriteAllTextAsync(Path.Combine(tempRoot, "CHANGELOG.md"), "- Fixed everything");

            var manifestPath = Path.Combine(tempRoot, "mod-manifest.json");
            await File.WriteAllTextAsync(manifestPath, $$"""
                {
                  "id": "my-mod",
                  "name": "My Mod",
                  "version": "1.5.0",
                  "summary": "Great mod",
                  "descriptionFile": "README.md",
                  "changelogFile": "CHANGELOG.md",
                  "artifact": {
                    "path": "my-mod-1.5.0.zip",
                    "category": "main"
                  },
                  "targets": {
                    "nexusmods": { "gameDomain": "skyrimspecialedition", "modId": "100", "fileId": "200" },
                    "moddb": { "modSlug": "my-mod", "stagingDir": "{{Path.Combine(tempRoot, "staging").Replace("\\", "\\\\")}}" }
                  }
                }
                """);

            var mockUpstream = new RecordingHttpHandler(req =>
            {
                var url = req.RequestUri!.ToString();
                if (url.EndsWith("/v3/uploads", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("""{"data":{"id":"up-e2e","state":"created","presigned_url":"https://storage.test/e2e"}}""", Encoding.UTF8, "application/json") };
                if (url == "https://storage.test/e2e")
                    return new HttpResponseMessage(HttpStatusCode.OK);
                if (url.EndsWith("/v3/uploads/up-e2e/finalise", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"data":{"id":"up-e2e","state":"available"}}""", Encoding.UTF8, "application/json") };
                if (url.EndsWith("/v3/uploads/up-e2e", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"data":{"id":"up-e2e","state":"available"}}""", Encoding.UTF8, "application/json") };
                if (url.EndsWith("/v3/mod-files/200/versions", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("""{"data":{"id":"ver-e2e"}}""", Encoding.UTF8, "application/json") };
                if (url.EndsWith("/v3/mods/100/changelogs", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("""{"data":{"ok":true}}""", Encoding.UTF8, "application/json") };

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            var serverOptions = new ServerOptions { Transport = "http", Host = "127.0.0.1", Port = port, EndpointPath = "/mcp", DefaultDryRun = true };
            var app = ServerBootstrap.BuildHttpApp(
                serverOptions,
                credentialResolver: new CredentialResolver(new Dictionary<string, string?>
                {
                    ["NEXUSMODS_API_KEY"] = "e2e-nexus-key",
                    [ModDbOptions.SessionCookieEnvVar] = null
                }),
                httpHandler: mockUpstream,
                nexusOptions: new NexusModsOptions
                {
                    V1BaseUrl = "https://mock.nexus.test/v1",
                    V2GraphQlUrl = "https://mock.nexus.test/v2/graphql",
                    V3BaseUrl = "https://mock.nexus.test/v3",
                    InitialPollInterval = TimeSpan.Zero,
                    MaxPollInterval = TimeSpan.Zero
                },
                modDbOptions: new ModDbOptions { BaseUrl = "https://mock.moddb.test" });

            await app.StartAsync();
            try
            {
                await using var client = await ModHostingMcpClientSession.ConnectHttpAsync($"http://127.0.0.1:{port}/mcp");
                await client.PingAsync();
                Assert.Equal("modhosting-mcp-server", client.ServerInfo?.Name);

                var tools = await client.ListToolsAsync();
                Assert.Equal(10, tools.Count);
                Assert.Contains(tools, t => t.Name == "list_sites");
                Assert.Contains(tools, t => t.Name == "publish_release");
                Assert.Contains(tools, t => t.Name == "run_site_action");

                var resources = await client.ListResourcesAsync();
                Assert.Contains(resources, r => r.Uri == "modmcp://sites");

                var sitesResource = await client.ReadResourceTextAsync("modmcp://sites");
                Assert.Contains("nexusmods", sitesResource);
                Assert.Contains("moddb", sitesResource);

                var prompts = await client.ListPromptsAsync();
                Assert.Contains(prompts, p => p.Name == "release_mod_wizard");
                var promptText = await client.GetPromptTextAsync("release_mod_wizard", new Dictionary<string, object?> { ["manifest_path"] = manifestPath });
                Assert.Contains("publish_release", promptText);

                // Dry-run multi-site publish makes ZERO upstream HTTP calls
                var (dryErr, dryJson) = await client.CallToolTextAsync("publish_release", new Dictionary<string, object?>
                {
                    ["manifest_path"] = manifestPath,
                    ["sites"] = "nexusmods,moddb"
                });
                Assert.False(dryErr);
                Assert.Empty(mockUpstream.Calls);
                Assert.Contains("\"dryRun\": true", dryJson);

                // A ModDB target set by modSlug alone is ready for a new file, not missing its page.
                var (planErr, planJson) = await client.CallToolTextAsync("plan_sync", new Dictionary<string, object?>
                {
                    ["manifest_path"] = manifestPath
                });
                Assert.False(planErr);
                Assert.Contains("upload_new_file", planJson);
                Assert.DoesNotContain("create_mod_page_first", planJson);
                Assert.Empty(mockUpstream.Calls);

                // Live multi-site publish executes Nexus v3 upload AND writes ModDB staging kit!
                var (liveErr, liveJson) = await client.CallToolTextAsync("publish_release", new Dictionary<string, object?>
                {
                    ["manifest_path"] = manifestPath,
                    ["sites"] = "nexusmods,moddb",
                    ["dry_run"] = false
                });
                Assert.False(liveErr);
                Assert.Contains("\"mode\": \"live_api\"", liveJson);
                Assert.Contains("\"mode\": \"staged_kit\"", liveJson);
                Assert.Contains("up-e2e", liveJson);
                Assert.True(File.Exists(Path.Combine(tempRoot, "staging", "moddb", "1.5.0", "release-kit.json")));
            }
            finally
            {
                await app.StopAsync();
                await app.DisposeAsync();
            }
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task Stdio_ClientSpawnsRealServerProcess_AndExecutesProtocolRoundTrip()
    {
        var serverDll = typeof(ServerBootstrap).Assembly.Location;
        Assert.True(File.Exists(serverDll), $"Server assembly not found at {serverDll}");

        await using var client = await ModHostingMcpClientSession.ConnectStdioAsync(
            "dotnet",
            [serverDll, "--transport", "stdio"]);

        await client.PingAsync();
        Assert.Equal("modhosting-mcp-server", client.ServerInfo?.Name);

        var tools = await client.ListToolsAsync();
        Assert.Equal(10, tools.Count);

        var (isErr, sitesJson) = await client.CallToolTextAsync("list_sites");
        Assert.False(isErr);
        using var doc = JsonDocument.Parse(sitesJson);
        Assert.True(doc.RootElement.GetProperty("defaultDryRun").GetBoolean());
        var sites = doc.RootElement.GetProperty("sites");
        Assert.Equal(2, sites.GetArrayLength());

        var (actErr, actionsJson) = await client.CallToolTextAsync("list_site_actions", new Dictionary<string, object?>
        {
            ["site"] = "nexusmods"
        });
        Assert.False(actErr);
        Assert.Contains("push_file_version", actionsJson);
        Assert.Contains("list_game_dlcs", actionsJson);

        var (modDbActErr, modDbActionsJson) = await client.CallToolTextAsync("list_site_actions", new Dictionary<string, object?>
        {
            ["site"] = "moddb"
        });
        Assert.False(modDbActErr);
        Assert.Contains("prepare_release_kit", modDbActionsJson);
        Assert.Contains("list_rss_updates", modDbActionsJson);
    }

    private static int GetFreeTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
