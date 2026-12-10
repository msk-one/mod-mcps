using System.Net;
using System.Text;
using Microsoft.Extensions.Time.Testing;
using ModHostingMcp.Adapters.ModDb;
using ModHostingMcp.Core.Services;
using Xunit;

namespace ModHostingMcp.Tests;

public sealed class ModDbSessionTests
{
    private const string BaseUrl = "https://mock.moddb.test";

    private const string SignedInHome = """
        <html><body>
        <div id="searchbox"><span class="member"><a href="/members/readycode">ReadyCode</a></span></div>
        </body></html>
        """;

    private static HttpResponseMessage Html(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "text/html") };

    private static ModDbOptions Options() => new() { BaseUrl = BaseUrl };

    [Fact]
    public async Task Session_SendsFreemanCookieOnlyToBaseHost()
    {
        var cookies = new List<string?>();
        var handler = new RecordingHttpHandler(req =>
        {
            cookies.Add(req.Headers.TryGetValues("Cookie", out var v) ? string.Join(";", v) : null);
            return Html("ok");
        });
        var session = new ModDbSession(new HttpClient(handler), Options(), "abc123");

        await session.GetAsync($"{BaseUrl}/x", CancellationToken.None);
        using var form = new MultipartFormDataContent { { new StringContent("1"), "a" } };
        await session.PostMultipartAsync("https://upload.mock.test/y", form, CancellationToken.None);

        Assert.Equal(2, cookies.Count);
        Assert.Equal("freeman=abc123", cookies[0]);
        Assert.Null(cookies[1]);
    }

    private static HttpResponseMessage Redirect(HttpStatusCode code, string location)
    {
        var r = new HttpResponseMessage(code);
        r.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
        return r;
    }

    [Fact]
    public async Task Session_RedirectToOtherHost_DropsCookie()
    {
        var cookies = new List<string?>();
        var handler = new RecordingHttpHandler(req =>
        {
            cookies.Add(req.Headers.TryGetValues("Cookie", out var v) ? string.Join(";", v) : null);
            return req.RequestUri!.Host == "mock.moddb.test" ? Redirect(HttpStatusCode.Found, "https://elsewhere.test/x") : Html("ok");
        });
        var session = new ModDbSession(new HttpClient(handler), Options(), "abc123");

        var page = await session.GetAsync($"{BaseUrl}/x", CancellationToken.None);

        Assert.Equal(["freeman=abc123", null], cookies);
        Assert.Equal(new Uri("https://elsewhere.test/x"), page.FinalUrl);
    }

    [Theory]
    [InlineData("http://mock.moddb.test/x")]
    [InlineData("https://mock.moddb.test:8443/x")]
    public async Task Session_RedirectToHttpOnSameHost_DropsCookie(string target)
    {
        var cookies = new List<string?>();
        var handler = new RecordingHttpHandler(req =>
        {
            cookies.Add(req.Headers.TryGetValues("Cookie", out var v) ? string.Join(";", v) : null);
            return cookies.Count == 1 ? Redirect(HttpStatusCode.Found, target) : Html("ok");
        });
        var session = new ModDbSession(
            new HttpClient(handler), Options() with { MinRequestInterval = TimeSpan.Zero }, "abc123", new FakeTimeProvider());

        var page = await session.GetAsync($"{BaseUrl}/x", CancellationToken.None);

        Assert.Equal(["freeman=abc123", null], cookies);
        Assert.Equal(new Uri(target), page.FinalUrl);
    }

    [Fact]
    public async Task Session_PostSeeOther_FollowsWithGetAndCookie()
    {
        var seen = new List<(HttpMethod Method, string? Cookie)>();
        var handler = new RecordingHttpHandler(req =>
        {
            seen.Add((req.Method, req.Headers.TryGetValues("Cookie", out var v) ? string.Join(";", v) : null));
            return req.Method == HttpMethod.Post ? Redirect(HttpStatusCode.SeeOther, "/mods/x/done") : Html("done");
        });
        var time = new FakeTimeProvider();
        var session = new ModDbSession(new HttpClient(handler), Options() with { MinRequestInterval = TimeSpan.Zero }, "abc123", time);
        using var form = new MultipartFormDataContent { { new StringContent("1"), "a" } };

        var page = await session.PostMultipartAsync($"{BaseUrl}/mods/x/add", form, CancellationToken.None);

        Assert.Equal([(HttpMethod.Post, "freeman=abc123"), (HttpMethod.Get, "freeman=abc123")], seen);
        Assert.Equal(new Uri($"{BaseUrl}/mods/x/done"), page.FinalUrl);
    }

    [Fact]
    public async Task Session_PostTemporaryRedirect_Throws()
    {
        var handler = new RecordingHttpHandler(_ => Redirect(HttpStatusCode.TemporaryRedirect, "/y"));
        var session = new ModDbSession(new HttpClient(handler), Options(), "abc123");
        using var form = new MultipartFormDataContent { { new StringContent("1"), "a" } };

        await Assert.ThrowsAsync<InvalidOperationException>(() => session.PostMultipartAsync($"{BaseUrl}/x", form, CancellationToken.None));
        Assert.Single(handler.Calls);
    }

    [Fact]
    public async Task Session_TooManyRedirects_Throws()
    {
        var handler = new RecordingHttpHandler(_ => Redirect(HttpStatusCode.Found, "https://elsewhere.test/loop"));
        var session = new ModDbSession(new HttpClient(handler), Options(), "abc123");

        await Assert.ThrowsAsync<InvalidOperationException>(() => session.GetAsync("https://elsewhere.test/loop", CancellationToken.None));
        Assert.Equal(6, handler.Calls.Count);
    }

    [Fact]
    public async Task Session_ReadsSignedInMember()
    {
        var handler = new RecordingHttpHandler(_ => Html(SignedInHome));
        var session = new ModDbSession(new HttpClient(handler), Options(), "abc123");

        Assert.Equal("readycode", await session.GetSignedInMemberAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Session_ReturnsNullMember_WhenSignedOut()
    {
        var handler = new RecordingHttpHandler(_ => Html("<html><body><div id=\"searchbox\"></div></body></html>"));
        var session = new ModDbSession(new HttpClient(handler), Options(), "abc123");

        Assert.Null(await session.GetSignedInMemberAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Session_ThrowsOnChallenge_WithoutRetry()
    {
        var handler = new RecordingHttpHandler(_ => Html("<html><title>Just a moment...</title></html>", HttpStatusCode.Forbidden));
        var session = new ModDbSession(new HttpClient(handler), Options(), "abc123");

        var ex = await Assert.ThrowsAsync<ModDbChallengeException>(() => session.GetAsync($"{BaseUrl}/x", CancellationToken.None));

        Assert.Contains("does not bypass CAPTCHA", ex.Message);
        Assert.Single(handler.Calls);
    }

    [Fact]
    public async Task Session_PacesRequests()
    {
        var time = new FakeTimeProvider();
        var handler = new RecordingHttpHandler(_ => Html("ok"));
        var session = new ModDbSession(new HttpClient(handler), Options(), "abc123", time);

        await session.GetAsync($"{BaseUrl}/a", CancellationToken.None);
        var second = session.GetAsync($"{BaseUrl}/b", CancellationToken.None);
        await Task.Delay(50);

        Assert.False(second.IsCompleted);
        Assert.Single(handler.Calls);

        time.Advance(TimeSpan.FromSeconds(1));
        await second;
        Assert.Equal(2, handler.Calls.Count);
    }

    [Fact]
    public async Task Session_WaitsForWindow_AfterRequestLimit()
    {
        var time = new FakeTimeProvider();
        var handler = new RecordingHttpHandler(_ => Html("ok"));
        var options = Options() with { MinRequestInterval = TimeSpan.Zero, WindowRequestLimit = 2, Window = TimeSpan.FromMinutes(5) };
        var session = new ModDbSession(new HttpClient(handler), options, "abc123", time);

        await session.GetAsync($"{BaseUrl}/a", CancellationToken.None);
        await session.GetAsync($"{BaseUrl}/b", CancellationToken.None);
        var third = session.GetAsync($"{BaseUrl}/c", CancellationToken.None);
        await Task.Delay(50);
        Assert.False(third.IsCompleted);

        time.Advance(TimeSpan.FromMinutes(5));
        await third;
        Assert.Equal(3, handler.Calls.Count);
    }

    [Fact]
    public async Task ValidateAuth_ReportsMemberAndMasksCookie()
    {
        var handler = new RecordingHttpHandler(_ => Html(SignedInHome));
        var resolver = new CredentialResolver(new Dictionary<string, string?> { [ModDbOptions.SessionCookieEnvVar] = "abcdefghijkl" });
        var adapter = new ModDbAdapter(new HttpClient(handler), new ReleaseStager(), Options(), resolver);

        var result = await adapter.ValidateAuthAsync();

        Assert.True(result.Valid);
        Assert.Equal("readycode", result.Identity);
        Assert.Equal("abcd...ijkl", result.MaskedCredential);
        Assert.DoesNotContain("abcdefghijkl", result.Message);
    }

    [Fact]
    public async Task ValidateAuth_WithoutCookie_SaysHowToSetIt_AndMakesNoRequest()
    {
        var handler = new RecordingHttpHandler(_ => Html("unused"));
        var resolver = new CredentialResolver(new Dictionary<string, string?> { [ModDbOptions.SessionCookieEnvVar] = null });
        var adapter = new ModDbAdapter(new HttpClient(handler), new ReleaseStager(), Options(), resolver);

        var result = await adapter.ValidateAuthAsync();

        Assert.True(result.Valid);
        Assert.Contains("Set MODDB_FREEMAN_COOKIE to publish directly.", result.Message);
        Assert.Empty(handler.Calls);
    }

    [Fact]
    public async Task ValidateAuth_ExpiredCookie_IsInvalid()
    {
        var handler = new RecordingHttpHandler(_ => Html("<html><body></body></html>"));
        var resolver = new CredentialResolver(new Dictionary<string, string?> { [ModDbOptions.SessionCookieEnvVar] = "abcdefghijkl" });
        var adapter = new ModDbAdapter(new HttpClient(handler), new ReleaseStager(), Options(), resolver);

        var result = await adapter.ValidateAuthAsync();

        Assert.False(result.Valid);
        Assert.Null(result.Identity);
    }

    [Fact]
    public async Task Sessions_SharingAPacer_KeepTheIntervalBetweenThem()
    {
        var handler = new RecordingHttpHandler(_ => Html("ok"));
        var time = new FakeTimeProvider();
        var pacer = new ModDbPacer(Options(), time);
        var first = new ModDbSession(new HttpClient(handler), Options(), "abc123", time, pacer);
        var second = new ModDbSession(new HttpClient(handler), Options(), "abc123", time, pacer);

        await first.GetAsync($"{BaseUrl}/one", CancellationToken.None);
        var pending = second.GetAsync($"{BaseUrl}/two", CancellationToken.None);
        await Task.Delay(50);
        Assert.False(pending.IsCompleted);

        time.Advance(Options().MinRequestInterval);
        await pending;
        Assert.Equal(2, handler.Calls.Count);
    }
}
