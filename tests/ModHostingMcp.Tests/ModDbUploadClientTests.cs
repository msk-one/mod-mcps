using System.Net;
using System.Text;
using Microsoft.Extensions.Time.Testing;
using ModHostingMcp.Adapters.ModDb;
using Xunit;

namespace ModHostingMcp.Tests;

public sealed class ModDbUploadClientTests
{
    private static readonly Uri UploadUrl = new("https://upload.moddb.com/downloads/ajax/upload/abc123");

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static ModDbOptions Opts() => new() { UploadPollInterval = TimeSpan.Zero };

    private static string TempFile(string name, int size = 64)
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        var path = Path.Combine(dir, name);
        File.WriteAllBytes(path, new byte[size]);
        return path;
    }

    [Fact]
    public async Task Local_PostsFiledataMultipart_NoCookie()
    {
        var path = TempFile("build-1.3.0.zip");
        var handler = new RecordingHttpHandler((req, body) =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal(UploadUrl, req.RequestUri);
            Assert.False(req.Headers.Contains("Cookie"));
            Assert.Contains("name=filedata", body);
            Assert.Contains("build-1.3.0.zip", body);
            return Json("""{"success":true}""");
        });

        var name = await new ModDbUploadClient(new HttpClient(handler), Opts()).UploadLocalAsync(UploadUrl, path, default);

        Assert.Equal("build-1.3.0.zip", name);
        Assert.Single(handler.Calls);
    }

    [Fact]
    public async Task Local_ErrorJson_Throws()
    {
        var path = TempFile("build-1.3.0.zip");
        var handler = new RecordingHttpHandler(_ => Json("""{"error": true, "text": "Bad file"}"""));
        var ex = await Assert.ThrowsAsync<ModDbUploadException>(() =>
            new ModDbUploadClient(new HttpClient(handler), Opts()).UploadLocalAsync(UploadUrl, path, default));
        Assert.Contains("Bad file", ex.Message);
    }

    [Theory]
    [InlineData("""{"success": false}""")]
    [InlineData("""{"success": false, "text": "Upload interrupted"}""")]
    [InlineData("""{"success": 0}""")]
    public async Task Local_SuccessFalse_Throws(string json)
    {
        var path = TempFile("build-1.3.0.zip");
        var handler = new RecordingHttpHandler(_ => Json(json));
        var ex = await Assert.ThrowsAsync<ModDbUploadException>(() =>
            new ModDbUploadClient(new HttpClient(handler), Opts()).UploadLocalAsync(UploadUrl, path, default));
        Assert.Contains("success", ex.Message);
    }

    [Fact]
    public async Task Local_SuccessFalse_LongBodyIsTruncated()
    {
        var path = TempFile("build-1.3.0.zip");
        var body = $$"""{"success": false, "text": "{{new string('x', 5000)}}"}""";
        var handler = new RecordingHttpHandler(_ => Json(body));
        var ex = await Assert.ThrowsAsync<ModDbUploadException>(() =>
            new ModDbUploadClient(new HttpClient(handler), Opts()).UploadLocalAsync(UploadUrl, path, default));
        Assert.True(ex.Message.Length < 1000, $"Message is {ex.Message.Length} characters");
    }

    [Fact]
    public async Task Local_Challenge_ThrowsChallengeException()
    {
        var path = TempFile("build.zip");
        var handler = new RecordingHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent("<title>Just a moment...</title>")
        });
        await Assert.ThrowsAsync<ModDbChallengeException>(() =>
            new ModDbUploadClient(new HttpClient(handler), Opts()).UploadLocalAsync(UploadUrl, path, default));
    }

    [Fact]
    public async Task Local_OverFormLimitsOrWrongExtension_FailsBeforeSending()
    {
        var path = TempFile("build.zip", 2048);
        var handler = new RecordingHttpHandler(_ => throw new InvalidOperationException("must not send"));
        var client = new ModDbUploadClient(new HttpClient(handler), Opts());

        var tooBig = new Dictionary<string, (long, IReadOnlyList<string>)> { ["filedata"] = (1, ["zip"]) };
        await Assert.ThrowsAsync<ModDbUploadException>(() => client.UploadLocalAsync(UploadUrl, path, tooBig, default));

        var wrongExt = new Dictionary<string, (long, IReadOnlyList<string>)> { ["filedata"] = (1000, ["rar", "7z"]) };
        await Assert.ThrowsAsync<ModDbUploadException>(() => client.UploadLocalAsync(UploadUrl, path, wrongExt, default));
        Assert.Empty(handler.Calls);
    }

    [Fact]
    public async Task Url_SendsWgetBody_PollsUntilDone()
    {
        const string fileUrl = "https://x.blob.core.windows.net/a+b.zip";
        var polls = 0;
        string? pollUrl = null;
        var handler = new RecordingHttpHandler((req, body) =>
        {
            Assert.False(req.Headers.Contains("Cookie"));
            if (req.Method == HttpMethod.Post)
            {
                Assert.Equal(UploadUrl, req.RequestUri);
                Assert.Equal("wget=t&filedataWget=" + ModDbUploadClient.JsEscape(fileUrl).Replace("+", "PLUS"), body);
                return Json("""{"success":true,"wget":{"name":"a b.zip","size_bytes":123,"pid":"77","date":"2026-12-10","hash":"deadbeef"}}""");
            }

            pollUrl = req.RequestUri!.OriginalString;
            return Json(++polls == 1 ? """{"cancel_upload": 9}""" : """{"done": true}""");
        });

        var name = await new ModDbUploadClient(new HttpClient(handler), Opts()).UploadFromUrlAsync(UploadUrl, fileUrl, default);

        Assert.Equal("a b.zip", name);
        Assert.Equal(2, polls);
        Assert.StartsWith("https://upload.moddb.com/html/scripts/uploadprogress.php?temp=&name=", pollUrl);
        Assert.Contains("name=a%20b.zip", pollUrl);
        Assert.Contains("pid=77", pollUrl);
        Assert.Contains("hash=deadbeef", pollUrl);
    }

    [Fact]
    public async Task Url_Failure_SurfacesOutputAndHint()
    {
        var handler = new RecordingHttpHandler(_ => Json("""{"success": false, "wget": {"output": "HTTP 200 text/html"}}"""));
        var ex = await Assert.ThrowsAsync<ModDbUploadException>(() =>
            new ModDbUploadClient(new HttpClient(handler), Opts()).UploadFromUrlAsync(UploadUrl, "https://x/y.zip", default));
        Assert.Contains("HTTP 200 text/html", ex.Message);
        Assert.Contains("Links to webpages or redirects will not work", ex.Message);
    }

    [Theory]
    [InlineData("""{"success": false, "wget": {"output": "--2026-12-10-- https://acct.blob.core.windows.net/builds/a.zip?sv=2024&sig=SECRETSIG\nHTTP request sent, awaiting response... 403 Forbidden"}}""")]
    [InlineData("""{"success": false, "wget": {"output": "Resolving https%3A%2F%2Facct.blob.core.windows.net%2Fbuilds%2Fa.zip%3Fsv%3D2024%26sig%3DSECRETSIG failed"}}""")]
    [InlineData("""{"error": true, "text": "Bad link sv=2024&sig=SECRETSIG"}""")]
    [InlineData("""<html>error for https://acct.blob.core.windows.net/builds/a.zip?sv=2024&sig=SECRETSIG</html>""")]
    public async Task Url_FailureText_NeverEchoesTheLinkToken(string body)
    {
        var handler = new RecordingHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        });
        var ex = await Assert.ThrowsAsync<ModDbUploadException>(() =>
            new ModDbUploadClient(new HttpClient(handler), Opts()).UploadFromUrlAsync(
                UploadUrl, "https://acct.blob.core.windows.net/builds/a.zip?sv=2024&sig=SECRETSIG", default));
        Assert.DoesNotContain("SECRETSIG", ex.Message);
        Assert.DoesNotContain("sv=2024", ex.Message);
    }

    [Theory]
    [InlineData("""{"success":true,"wget":{"name":"a.zip","size_bytes":1,"hash":"h"}}""")]
    [InlineData("""{"success":true,"wget":{"name":"a.zip","size_bytes":1,"pid":"1"}}""")]
    public async Task Url_WgetMissingPidOrHash_Throws(string json)
    {
        var handler = new RecordingHttpHandler(_ => Json(json));
        var ex = await Assert.ThrowsAsync<ModDbUploadException>(() =>
            new ModDbUploadClient(new HttpClient(handler), Opts()).UploadFromUrlAsync(UploadUrl, "https://x/a.zip", default));
        Assert.Contains("pid or hash", ex.Message);
        Assert.Single(handler.Calls);
    }

    [Theory]
    [InlineData("[1,2]")]
    [InlineData("null")]
    public async Task Url_NonObjectJson_ThrowsUploadException(string json)
    {
        var handler = new RecordingHttpHandler(_ => Json(json));
        await Assert.ThrowsAsync<ModDbUploadException>(() =>
            new ModDbUploadClient(new HttpClient(handler), Opts()).UploadFromUrlAsync(UploadUrl, "https://x/a.zip", default));
    }

    [Fact]
    public async Task Url_CancelUpload_OtherThan9_Throws()
    {
        var handler = new RecordingHttpHandler(req => req.Method == HttpMethod.Post
            ? Json("""{"success":true,"wget":{"name":"a.zip","size_bytes":1,"pid":"1","date":"d","hash":"h"}}""")
            : Json("""{"cancel_upload": 3}"""));
        var ex = await Assert.ThrowsAsync<ModDbUploadException>(() =>
            new ModDbUploadClient(new HttpClient(handler), Opts()).UploadFromUrlAsync(UploadUrl, "https://x/a.zip", default));
        Assert.Contains("cancel_upload=3", ex.Message);
    }

    [Fact]
    public async Task Url_TimesOut()
    {
        var time = new FakeTimeProvider();
        var options = new ModDbOptions { UploadPollInterval = TimeSpan.FromSeconds(5), UploadTimeout = TimeSpan.FromMinutes(1) };
        var handler = new RecordingHttpHandler(req => req.Method == HttpMethod.Post
            ? Json("""{"success":true,"wget":{"name":"a.zip","size_bytes":1,"pid":"1","date":"d","hash":"h"}}""")
            : Json("""{"cancel_upload": 9}"""));

        var task = new ModDbUploadClient(new HttpClient(handler), options, time).UploadFromUrlAsync(UploadUrl, "https://x/a.zip", default);
        for (var i = 0; i < 200 && !task.IsCompleted; i++)
        {
            time.Advance(TimeSpan.FromSeconds(5));
            await Task.Delay(5);
        }

        Assert.True(task.IsCompleted);
        var ex = await Assert.ThrowsAsync<ModDbUploadException>(() => task);
        Assert.Contains("did not finish", ex.Message);
    }

    [Fact]
    public void JsEscape_MatchesBrowser()
    {
        Assert.Equal("a%20b+c/%E9", ModDbUploadClient.JsEscape("a b+c/é"));
        Assert.Equal("%u4E2D%uD83D%uDE00", ModDbUploadClient.JsEscape("中😀"));
    }
}
