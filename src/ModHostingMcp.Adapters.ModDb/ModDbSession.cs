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
    private readonly string _baseHost;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Queue<DateTimeOffset> _window = new();
    private DateTimeOffset? _lastRequest;

    public ModDbSession(HttpClient http, ModDbOptions options, string freemanCookie, TimeProvider? time = null)
    {
        _http = http;
        _options = options;
        _freemanCookie = freemanCookie;
        _time = time ?? TimeProvider.System;
        _baseHost = new Uri(options.BaseUrl).Host;
    }

    /// <summary>Returns the member name id shown on the home page, or null when not signed in.</summary>
    public async Task<string?> GetSignedInMemberAsync(CancellationToken ct)
    {
        var page = await GetAsync($"{_options.BaseUrl}/", ct);
        var doc = new HtmlDocument();
        doc.LoadHtml(page.Html);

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

    public async Task<ModDbPage> GetAsync(string url, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Add("Accept", "text/html,application/xhtml+xml");
        return await SendAsync(req, ct);
    }

    public async Task<ModDbPage> PostMultipartAsync(string url, MultipartFormDataContent content, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
        req.Headers.Add("Accept", "text/html,application/xhtml+xml");
        return await SendAsync(req, ct);
    }

    private async Task<ModDbPage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        req.Headers.UserAgent.ParseAdd(_options.UserAgent);

        var onBaseHost = string.Equals(req.RequestUri!.Host, _baseHost, StringComparison.OrdinalIgnoreCase);
        if (onBaseHost)
        {
            req.Headers.TryAddWithoutValidation("Cookie", $"freeman={_freemanCookie}");
            await WaitForTurnAsync(ct);
        }

        using var resp = await _http.SendAsync(req, ct);
        var html = await resp.Content.ReadAsStringAsync(ct);
        var finalUrl = resp.RequestMessage?.RequestUri ?? req.RequestUri!;

        if (ModDbHtmlParser.LooksLikeAntiBotChallenge(resp.StatusCode, html))
        {
            throw new ModDbChallengeException(
                $"ModDB returned an anti-bot/CAPTCHA challenge ({(int)resp.StatusCode}) for '{req.RequestUri}'. " +
                "ModHosting MCP does not bypass CAPTCHA or Cloudflare gates; inspect or publish via your browser using ModHosting MCP's Release Staging Kit.");
        }

        return new ModDbPage(finalUrl, resp.StatusCode, html);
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
