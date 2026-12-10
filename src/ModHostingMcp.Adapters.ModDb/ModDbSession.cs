using System.Net;
using HtmlAgilityPack;

namespace ModHostingMcp.Adapters.ModDb;

public sealed record ModDbPage(Uri FinalUrl, HttpStatusCode Status, string Html);

public sealed class ModDbChallengeException(string message) : InvalidOperationException(message);

/// <summary>
/// A signed-in ModDB web session. The freeman cookie goes only to the configured base host,
/// requests to that host are paced, and an anti-bot challenge stops the call with an error.
/// </summary>
public sealed class ModDbSession
{
    private readonly HttpClient _http;
    private readonly ModDbOptions _options;
    private readonly string _freemanCookie;
    private readonly TimeProvider _time;
    private readonly Uri _baseUri;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Queue<DateTimeOffset> _window = new();
    private DateTimeOffset? _lastRequest;

    public ModDbSession(HttpClient http, ModDbOptions options, string freemanCookie, TimeProvider? time = null)
    {
        _http = http;
        _options = options;
        _freemanCookie = freemanCookie;
        _time = time ?? TimeProvider.System;
        _baseUri = new Uri(options.BaseUrl);
    }

    /// <summary>Returns the member name id shown on the home page, or null when not signed in.</summary>
    public async Task<string?> GetSignedInMemberAsync(CancellationToken ct)
    {
        var page = await GetAsync($"{_options.BaseUrl}/", ct);
        return ParseSignedInMember(page.Html);
    }

    /// <summary>Returns the member name id in a page's search box, or null when the page shows no signed-in member.</summary>
    public static string? ParseSignedInMember(string html)
    {
        var doc = new HtmlDocument();
        doc.LoadHtml(html);

        var href = doc.DocumentNode
            .SelectSingleNode("//*[@id='searchbox']//span[contains(concat(' ', normalize-space(@class), ' '), ' member ')]//a")
            ?.GetAttributeValue("href", "");

        const string prefix = "/members/";
        if (string.IsNullOrEmpty(href))
        {
            return null;
        }

        var idx = href.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
        {
            return null;
        }

        var id = href[(idx + prefix.Length)..].Trim('/');
        var end = id.IndexOfAny(['/', '?', '#']);
        if (end >= 0)
        {
            id = id[..end];
        }

        return id.Length == 0 ? null : id;
    }

    public async Task<ModDbPage> GetAsync(string url, CancellationToken ct) =>
        await SendAsync(HttpMethod.Get, new Uri(url), null, ct);

    public async Task<ModDbPage> PostMultipartAsync(string url, MultipartFormDataContent content, CancellationToken ct) =>
        await SendAsync(HttpMethod.Post, new Uri(url), content, ct);

    private async Task<ModDbPage> SendAsync(HttpMethod method, Uri url, HttpContent? content, CancellationToken ct)
    {
        var (finalUrl, status, html) = await ModDbRedirects.SendAsync(
            _http, method, url, content, "text/html,application/xhtml+xml", _options.UserAgent, PrepareHopAsync, ct);

        if (ModDbHtmlParser.LooksLikeAntiBotChallenge(status, html))
        {
            throw new ModDbChallengeException(
                $"ModDB returned an anti-bot/CAPTCHA challenge ({(int)status}) for '{finalUrl}'. " +
                "ModHosting MCP does not bypass CAPTCHA or Cloudflare gates; inspect or publish via your browser using ModHosting MCP's Release Staging Kit.");
        }

        return new ModDbPage(finalUrl, status, html);
    }

    private async Task PrepareHopAsync(Uri url, HttpRequestMessage req, CancellationToken ct)
    {
        if (!string.Equals(url.Host, _baseUri.Host, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        await WaitForTurnAsync(ct);

        // The cookie only goes to the exact origin: same scheme, host and port as BaseUrl.
        if (url.Scheme == _baseUri.Scheme && url.Port == _baseUri.Port)
        {
            req.Headers.TryAddWithoutValidation("Cookie", $"freeman={_freemanCookie}");
        }
    }

    private async Task WaitForTurnAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_lastRequest is { } last)
            {
                await DelayUntilAsync(last + _options.MinRequestInterval, ct);
            }

            var now = _time.GetUtcNow();
            while (_window.Count > 0 && now - _window.Peek() >= _options.Window)
            {
                _window.Dequeue();
            }

            if (_window.Count >= _options.WindowRequestLimit)
            {
                await DelayUntilAsync(_window.Peek() + _options.Window, ct);
                _window.Dequeue();
            }

            var stamp = _time.GetUtcNow();
            _lastRequest = stamp;
            _window.Enqueue(stamp);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task DelayUntilAsync(DateTimeOffset target, CancellationToken ct)
    {
        var wait = target - _time.GetUtcNow();
        if (wait > TimeSpan.Zero)
        {
            await Task.Delay(wait, _time, ct);
        }
    }
}
