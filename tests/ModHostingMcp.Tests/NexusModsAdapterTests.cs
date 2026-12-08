using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using ModHostingMcp.Adapters.NexusMods;
using ModHostingMcp.Core.Models;
using ModHostingMcp.Core.Services;
using Xunit;

namespace ModHostingMcp.Tests;

public sealed class NexusModsAdapterTests
{
    private static NexusModsOptions FastTestOptions(long multipartThresholdBytes = 1024 * 1024) => new()
    {
        V1BaseUrl = "https://mock.nexusmods.test/v1",
        V2GraphQlUrl = "https://mock.nexusmods.test/v2/graphql",
        V3BaseUrl = "https://mock.nexusmods.test/v3",
        MultipartThresholdBytes = multipartThresholdBytes,
        InitialPollInterval = TimeSpan.Zero,
        MaxPollInterval = TimeSpan.Zero,
        MaxPollAttempts = 5
    };

    [Fact]
    public async Task ValidateAuth_ReturnsIdentityWithoutLeakingKey()
    {
        var handler = new RecordingHttpHandler(req =>
        {
            Assert.Equal("https://mock.nexusmods.test/v1/users/validate.json", req.RequestUri!.ToString());
            Assert.Equal("secret-nexus-key-9999", req.Headers.GetValues("apikey").Single());
            return JsonResponse(HttpStatusCode.OK, """{"user_id":1,"name":"ModAuthor42"}""");
        });

        var adapter = new NexusModsAdapter(
            new HttpClient(handler),
            new CredentialResolver(new Dictionary<string, string?> { ["NEXUSMODS_API_KEY"] = "secret-nexus-key-9999" }),
            new ReleaseStager(),
            FastTestOptions());

        var status = await adapter.ValidateAuthAsync();
        Assert.True(status.Configured);
        Assert.True(status.Valid);
        Assert.Equal("ModAuthor42", status.Identity);
        Assert.DoesNotContain("secret-nexus-key-9999", status.MaskedCredential ?? string.Empty);
        Assert.DoesNotContain("secret-nexus-key-9999", status.Message);
    }

    [Fact]
    public async Task PublishRelease_DryRun_MakesZeroHttpCalls()
    {
        var archive = CreateTempArchive(128);
        try
        {
            var handler = new RecordingHttpHandler(_ => throw new InvalidOperationException("HTTP must not be called in dry_run mode."));
            var adapter = new NexusModsAdapter(
                new HttpClient(handler),
                new CredentialResolver(),
                new ReleaseStager(),
                FastTestOptions());

            var res = await adapter.PublishReleaseAsync(new PublishReleaseRequest
            {
                Site = "nexusmods",
                Target = new ModTarget { Site = "nexusmods", GameDomain = "skyrimspecialedition", ModId = "100", FileId = "200" },
                Version = "2.0.0",
                ArchivePath = archive,
                Category = "main",
                ChangelogMarkdown = "- Added new quests"
            }, dryRun: true);

            Assert.True(res.Success);
            Assert.True(res.DryRun);
            Assert.Equal("dry_run", res.Mode);
            Assert.Empty(handler.Calls);
            Assert.Equal(128, res.ArchiveSizeBytes);
            Assert.Equal(64, res.ArchiveSha256!.Length);
            Assert.Contains(res.PlannedSteps, s => s.Contains("/mod-files/200/versions"));
            Assert.Contains(res.PlannedSteps, s => s.Contains("/mods/100/changelogs"));
        }
        finally
        {
            File.Delete(archive);
        }
    }

    [Fact]
    public async Task PublishRelease_SinglePartLiveUpload_ExecutesFullV3Lifecycle()
    {
        var archive = CreateTempArchive(256);
        var pollCount = 0;
        try
        {
            var expectedMd5 = System.Security.Cryptography.MD5.HashData(File.ReadAllBytes(archive));
            var handler = new RecordingHttpHandler((req, body) =>
            {
                var path = req.RequestUri!.ToString();
                if (req.Method == HttpMethod.Post && path == "https://mock.nexusmods.test/v3/uploads")
                {
                    // Single-part uploads must send the hex MD5 since 2026-12-01.
                    Assert.Contains($"\"md5\":\"{Convert.ToHexStringLower(expectedMd5)}\"", body);
                    return JsonResponse(HttpStatusCode.Created, """{"data":{"id":"up-single-1","state":"created","presigned_url":"https://storage.test/single-put"}}""");
                }
                if (req.Method == HttpMethod.Put && path == "https://storage.test/single-put")
                {
                    // The presigned URL signs these, so they must match the create request.
                    Assert.Equal($"attachment; filename=\"{Path.GetFileName(archive)}\"", req.Content!.Headers.ContentDisposition!.ToString());
                    Assert.Equal(expectedMd5, req.Content.Headers.ContentMD5);
                    return new HttpResponseMessage(HttpStatusCode.OK);
                }
                if (req.Method == HttpMethod.Post && path == "https://mock.nexusmods.test/v3/uploads/up-single-1/finalise")
                {
                    return JsonResponse(HttpStatusCode.OK, """{"data":{"id":"up-single-1","state":"processing"}}""");
                }
                if (req.Method == HttpMethod.Get && path == "https://mock.nexusmods.test/v3/uploads/up-single-1")
                {
                    pollCount++;
                    var state = pollCount < 2 ? "processing" : "available";
                    return JsonResponse(HttpStatusCode.OK, "{\"data\":{\"id\":\"up-single-1\",\"state\":\"" + state + "\"}}");
                }
                if (req.Method == HttpMethod.Post && path == "https://mock.nexusmods.test/v3/mod-files/200/versions")
                {
                    return JsonResponse(HttpStatusCode.Created, """{"data":{"id":"ver-999"}}""");
                }
                if (req.Method == HttpMethod.Post && path == "https://mock.nexusmods.test/v3/mods/100/changelogs")
                {
                    return JsonResponse(HttpStatusCode.Created, """{"data":{"ok":true}}""");
                }

                throw new InvalidOperationException($"Unexpected call: {req.Method} {path}");
            });

            var adapter = new NexusModsAdapter(
                new HttpClient(handler),
                new CredentialResolver(new Dictionary<string, string?> { ["NEXUSMODS_API_KEY"] = "test-api-key" }),
                new ReleaseStager(),
                FastTestOptions(multipartThresholdBytes: 1024));

            var res = await adapter.PublishReleaseAsync(new PublishReleaseRequest
            {
                Site = "nexusmods",
                Target = new ModTarget { Site = "nexusmods", GameDomain = "skyrimspecialedition", ModId = "100", FileId = "200" },
                Version = "2.1.0",
                ArchivePath = archive,
                FileDisplayName = "Awesome Mod",
                Category = "main",
                ChangelogMarkdown = "- Fixed crash on startup"
            }, dryRun: false);

            Assert.True(res.Success);
            Assert.False(res.DryRun);
            Assert.Equal("live_api", res.Mode);
            Assert.Equal("up-single-1", res.UploadId);
            Assert.Equal("ver-999", res.ModFileVersionId);
            Assert.True(res.ChangelogUpdated);
            Assert.Equal(2, pollCount);
            Assert.Equal(7, handler.Calls.Count);
        }
        finally
        {
            File.Delete(archive);
        }
    }

    [Fact]
    public async Task PublishRelease_MultipartLiveUpload_SendsPartsAndCompleteXmlAndCreatesNewModFile()
    {
        var archive = CreateTempArchive(300); // > 100-byte test threshold -> 3 parts of 100 bytes
        string? capturedCompleteXml = null;
        try
        {
            var handler = new RecordingHttpHandler((req, body) =>
            {
                var path = req.RequestUri!.ToString();
                if (req.Method == HttpMethod.Post && path == "https://mock.nexusmods.test/v3/uploads/multipart")
                {
                    return JsonResponse(HttpStatusCode.Created, """
                        {
                          "data": {
                            "id": "up-multi-1",
                            "state": "created",
                            "part_size_bytes": 100,
                            "part_presigned_urls": [
                              "https://storage.test/part/1",
                              "https://storage.test/part/2",
                              "https://storage.test/part/3"
                            ],
                            "complete_presigned_url": "https://storage.test/complete"
                          }
                        }
                        """);
                }
                if (req.Method == HttpMethod.Put && path.StartsWith("https://storage.test/part/", StringComparison.Ordinal))
                {
                    var partNum = path[^1];
                    var resp = new HttpResponseMessage(HttpStatusCode.OK);
                    resp.Headers.ETag = new EntityTagHeaderValue($"\"etag-part-{partNum}\"");
                    return resp;
                }
                if (req.Method == HttpMethod.Post && path == "https://storage.test/complete")
                {
                    capturedCompleteXml = body;
                    return new HttpResponseMessage(HttpStatusCode.OK);
                }
                if (req.Method == HttpMethod.Post && path == "https://mock.nexusmods.test/v3/uploads/up-multi-1/finalise")
                {
                    return JsonResponse(HttpStatusCode.OK, """{"data":{"id":"up-multi-1","state":"available"}}""");
                }
                if (req.Method == HttpMethod.Get && path == "https://mock.nexusmods.test/v3/uploads/up-multi-1")
                {
                    return JsonResponse(HttpStatusCode.OK, """{"data":{"id":"up-multi-1","state":"available"}}""");
                }
                if (req.Method == HttpMethod.Post && path == "https://mock.nexusmods.test/v3/mod-files")
                {
                    return JsonResponse(HttpStatusCode.Created, """{"data":{"id":"new-file-777"}}""");
                }

                throw new InvalidOperationException($"Unexpected call: {req.Method} {path}");
            });

            var adapter = new NexusModsAdapter(
                new HttpClient(handler),
                new CredentialResolver(new Dictionary<string, string?> { ["NEXUSMODS_API_KEY"] = "test-api-key" }),
                new ReleaseStager(),
                FastTestOptions(multipartThresholdBytes: 100));

            var res = await adapter.PublishReleaseAsync(new PublishReleaseRequest
            {
                Site = "nexusmods",
                Target = new ModTarget { Site = "nexusmods", GameDomain = "cyberpunk2077", ModId = "555" },
                Version = "1.0.0",
                ArchivePath = archive,
                FileDisplayName = "Main Package",
                Category = "main"
            }, dryRun: false);

            Assert.True(res.Success);
            Assert.Equal("up-multi-1", res.UploadId);
            Assert.Equal("new-file-777", res.ModFileId);
            Assert.NotNull(capturedCompleteXml);
            Assert.Contains("<PartNumber>1</PartNumber>", capturedCompleteXml);
            Assert.Contains("<ETag>etag-part-1</ETag>", capturedCompleteXml);
            Assert.Contains("<PartNumber>3</PartNumber>", capturedCompleteXml);
            Assert.Contains("<ETag>etag-part-3</ETag>", capturedCompleteXml);
        }
        finally
        {
            File.Delete(archive);
        }
    }

    [Fact]
    public async Task SiteActions_ListGameDlcs_AndGraphQlBlocksMutations()
    {
        var handler = new RecordingHttpHandler(req =>
        {
            if (req.RequestUri!.ToString() == "https://mock.nexusmods.test/v3/games/skyrimspecialedition/dlcs")
            {
                return JsonResponse(HttpStatusCode.OK, """{"data":{"dlcs":[{"id":"1","name":"Dawnguard"}]}}""");
            }
            throw new InvalidOperationException($"Unexpected request: {req.RequestUri}");
        });

        var adapter = new NexusModsAdapter(
            new HttpClient(handler),
            new CredentialResolver(new Dictionary<string, string?> { ["NEXUSMODS_API_KEY"] = "test-api-key" }),
            new ReleaseStager(),
            FastTestOptions());

        var dlcRes = await adapter.ExecuteActionAsync(
            "list_game_dlcs",
            JsonDocument.Parse("""{"game_domain":"skyrimspecialedition"}""").RootElement,
            dryRun: true);
        Assert.True(dlcRes.Success);
        Assert.Contains("Dawnguard", dlcRes.Data!.Value.ToString());

        await Assert.ThrowsAsync<ArgumentException>(() => adapter.ExecuteActionAsync(
            "get_mod_graphql",
            JsonDocument.Parse("""{"query":"mutation { deleteMod }"}""").RootElement,
            dryRun: true));
    }

    private static string CreateTempArchive(int sizeBytes)
    {
        var path = Path.Combine(Path.GetTempPath(), $"modmcp-test-{Guid.NewGuid():N}.zip");
        var data = new byte[sizeBytes];
        for (var i = 0; i < data.Length; i++) data[i] = (byte)(i % 251);
        File.WriteAllBytes(path, data);
        return path;
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string json)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}

internal sealed class RecordingHttpHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, string?, HttpResponseMessage> _responder;
    public List<(HttpMethod Method, string Url)> Calls { get; } = [];

    public RecordingHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        : this((req, _) => responder(req))
    {
    }

    public RecordingHttpHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> responder)
    {
        _responder = responder;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string? body = null;
        if (request.Content is not null)
        {
            var mediaType = request.Content.Headers.ContentType?.MediaType;
            if (mediaType is null || !mediaType.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase))
            {
                body = await request.Content.ReadAsStringAsync(cancellationToken);
            }
        }

        lock (Calls)
        {
            Calls.Add((request.Method, request.RequestUri!.ToString()));
        }

        return _responder(request, body);
    }
}
