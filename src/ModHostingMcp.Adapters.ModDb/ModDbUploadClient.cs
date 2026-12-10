using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ModHostingMcp.Adapters.ModDb;

public sealed class ModDbUploadException(string message) : InvalidOperationException(message);

/// <summary>
/// Sends a build archive to ModDB's upload host. The request carries no cookie: the formhash
/// inside the upload URL is the authorization.
/// </summary>
public sealed class ModDbUploadClient(HttpClient http, ModDbOptions options, TimeProvider? time = null)
{
    private const long LocalFileCeilingBytes = 30_000_000_000;
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public Task<string> UploadLocalAsync(Uri uploadUrl, string path, CancellationToken ct) =>
        UploadLocalAsync(uploadUrl, path, null, ct);

    /// <param name="fileLimits">The form's file limits; the "filedata" entry is checked when present.</param>
    public async Task<string> UploadLocalAsync(
        Uri uploadUrl,
        string path,
        IReadOnlyDictionary<string, (long MaxKb, IReadOnlyList<string> Extensions)>? fileLimits,
        CancellationToken ct)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            throw new ModDbUploadException($"Archive '{path}' does not exist.");
        }

        if (info.Length > LocalFileCeilingBytes)
        {
            throw new ModDbUploadException("Files over 30 GB must be uploaded from a URL; pass archive_url");
        }

        if (fileLimits is not null && fileLimits.TryGetValue("filedata", out var limit))
        {
            if (limit.MaxKb > 0 && info.Length > limit.MaxKb * 1024)
            {
                throw new ModDbUploadException(
                    $"'{info.Name}' is {info.Length} bytes; ModDB allows at most {limit.MaxKb * 1024} bytes for this field.");
            }

            var ext = info.Extension.TrimStart('.');
            if (limit.Extensions.Count > 0
                && !limit.Extensions.Any(e => string.Equals(e.TrimStart('.'), ext, StringComparison.OrdinalIgnoreCase)))
            {
                throw new ModDbUploadException(
                    $"'{info.Name}' has an extension ModDB does not accept here. Allowed: {string.Join(", ", limit.Extensions)}.");
            }
        }

        using var timeout = new CancellationTokenSource(options.UploadTimeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);

        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        using var file = new StreamContent(stream);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var form = new MultipartFormDataContent();
        form.Add(file, "filedata", info.Name);

        using var request = NewRequest(HttpMethod.Post, uploadUrl, form);
        string body;
        try
        {
            body = await SendForBodyAsync(request, uploadUrl, linked.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new ModDbUploadException($"Upload of '{info.Name}' timed out after {options.UploadTimeout}.");
        }

        var json = TryParse(body);
        if (json is not null)
        {
            ThrowIfError(json.Value);
            // Checked here and not in ThrowIfError: the URL upload reads its own failure detail from wget.output.
            if (json.Value.ValueKind == JsonValueKind.Object
                && json.Value.TryGetProperty("success", out var success) && !IsTruthy(success))
            {
                throw new ModDbUploadException($"ModDB's upload host did not report success for '{info.Name}': {Truncate(body)}");
            }
        }

        return info.Name;
    }

    public async Task<string> UploadFromUrlAsync(Uri uploadUrl, string fileUrl, CancellationToken ct)
    {
        try
        {
            return await FetchFromUrlAsync(uploadUrl, fileUrl, ct);
        }
        catch (ModDbUploadException ex)
        {
            // ModDB's answers (wget's log, error text, error pages) can repeat the link, and a presigned link
            // carries its token in the query string.
            throw new ModDbUploadException(RedactLink(ex.Message, fileUrl));
        }
    }

    /// <summary>Removes the query string of <paramref name="fileUrl"/>, in any common encoding, and of any other URL in the text.</summary>
    internal static string RedactLink(string text, string fileUrl)
    {
        var cut = fileUrl.IndexOfAny(['?', '#']);
        if (cut >= 0 && cut < fileUrl.Length - 1)
        {
            var secret = fileUrl[(cut + 1)..];
            foreach (var form in new[] { secret, Uri.EscapeDataString(secret), JsEscape(secret), WebUtility.UrlDecode(secret) })
            {
                if (form.Length > 0)
                {
                    text = text.Replace(form, "[redacted]", StringComparison.OrdinalIgnoreCase);
                }
            }
        }

        return UrlQuery.Replace(text, "$1?[redacted]");
    }

    private static readonly Regex UrlQuery = new(@"(https?://[^\s""'<>?#]+)\?[^\s""'<>]*", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private async Task<string> FetchFromUrlAsync(Uri uploadUrl, string fileUrl, CancellationToken ct)
    {
        var deadline = _time.GetUtcNow() + options.UploadTimeout;
        var payload = "wget=t&filedataWget=" + JsEscape(fileUrl).Replace("+", "PLUS", StringComparison.Ordinal);
        using var content = new StringContent(payload, Encoding.UTF8, "application/x-www-form-urlencoded");
        using var request = NewRequest(HttpMethod.Post, uploadUrl, content);
        var body = await SendForBodyAsync(request, uploadUrl, ct);

        var json = TryParse(body) ?? throw new ModDbUploadException(
            $"ModDB's upload host returned something that is not JSON: {Truncate(body)}");
        var root = json;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new ModDbUploadException(
                $"ModDB's upload host returned JSON that is not an object: {Truncate(body)}");
        }

        ThrowIfError(root);

        root.TryGetProperty("wget", out var wget);
        if (!(root.TryGetProperty("success", out var ok) && ok.ValueKind == JsonValueKind.True) || wget.ValueKind != JsonValueKind.Object)
        {
            var output = wget.ValueKind == JsonValueKind.Object ? Str(wget, "output") : null;
            throw new ModDbUploadException(
                $"ModDB could not fetch the file from the URL: {output ?? "no detail returned"}. " +
                "Links to webpages or redirects will not work; use a direct download link.");
        }

        if (string.IsNullOrEmpty(Str(wget, "pid")) || string.IsNullOrEmpty(Str(wget, "hash")))
        {
            throw new ModDbUploadException(
                $"ModDB's upload host answered without the pid or hash needed to track the URL upload: {Truncate(body)}");
        }

        var name = Str(wget, "name") ?? throw new ModDbUploadException("ModDB did not return a file name for the URL upload.");
        var progressUrl = new UriBuilder(uploadUrl) { Path = "/html/scripts/uploadprogress.php", Query = string.Empty }.Uri
            + "?temp=&name=" + JsEscape(name)
            + "&size_bytes=" + Uri.EscapeDataString(Str(wget, "size_bytes") ?? string.Empty)
            + "&pid=" + Uri.EscapeDataString(Str(wget, "pid") ?? string.Empty)
            + "&date=" + Uri.EscapeDataString(Str(wget, "date") ?? string.Empty)
            + "&hash=" + Uri.EscapeDataString(Str(wget, "hash") ?? string.Empty);

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (_time.GetUtcNow() >= deadline)
            {
                throw new ModDbUploadException($"ModDB did not finish fetching the file within {options.UploadTimeout}.");
            }

            await Task.Delay(options.UploadPollInterval, _time, ct);

            using var poll = NewRequest(HttpMethod.Get, new Uri(progressUrl), null);
            var pollBody = await SendForBodyAsync(poll, uploadUrl, ct);
            var pj = TryParse(pollBody);
            if (pj is null)
            {
                continue;
            }

            var p = pj.Value;
            if (p.ValueKind == JsonValueKind.Object)
            {
                if (p.TryGetProperty("cancel_upload", out var cancel) && IsTruthy(cancel) && !IsNine(cancel))
                {
                    throw new ModDbUploadException(
                        $"ModDB cancelled the URL upload (cancel_upload={cancel.GetRawText()}). " +
                        "Links to webpages or redirects will not work; use a direct download link.");
                }

                if (p.TryGetProperty("done", out var done) && IsTruthy(done))
                {
                    return name;
                }
            }
        }
    }

    /// <summary>JavaScript <c>escape()</c>: works on UTF-16 code units.</summary>
    public static string JsEscape(string s)
    {
        var sb = new StringBuilder(s.Length + 16);
        foreach (var c in s)
        {
            if (c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9')
                or '@' or '*' or '_' or '+' or '-' or '.' or '/')
            {
                sb.Append(c);
            }
            else if (c <= 0xFF)
            {
                sb.Append('%').Append(((int)c).ToString("X2"));
            }
            else
            {
                sb.Append("%u").Append(((int)c).ToString("X4"));
            }
        }

        return sb.ToString();
    }

    private HttpRequestMessage NewRequest(HttpMethod method, Uri url, HttpContent? content)
    {
        var req = new HttpRequestMessage(method, url) { Content = content };
        req.Headers.UserAgent.ParseAdd(options.UserAgent);
        req.Headers.Accept.ParseAdd("application/json, text/javascript, */*");
        return req;
    }

    private async Task<string> SendForBodyAsync(HttpRequestMessage request, Uri uploadUrl, CancellationToken ct)
    {
        using var response = await http.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        if (ModDbHtmlParser.LooksLikeAntiBotChallenge(response.StatusCode, body))
        {
            throw new ModDbChallengeException(
                $"ModDB returned an anti-bot/CAPTCHA challenge ({(int)response.StatusCode}) for '{uploadUrl.Host}'. " +
                "ModHosting MCP does not bypass CAPTCHA or Cloudflare gates; inspect or publish via your browser using ModHosting MCP's Release Staging Kit.");
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new ModDbUploadException(
                $"ModDB's upload host returned HTTP {(int)response.StatusCode}: {Truncate(body)}");
        }

        return body;
    }

    private static void ThrowIfError(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var err) && IsTruthy(err))
        {
            throw new ModDbUploadException($"ModDB rejected the upload: {Str(root, "text") ?? "no detail returned"}");
        }
    }

    private static JsonElement? TryParse(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Str(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var v))
        {
            return null;
        }

        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => v.GetRawText()
        };
    }

    private static bool IsTruthy(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False or JsonValueKind.Null or JsonValueKind.Undefined => false,
        JsonValueKind.Number => v.GetDouble() != 0,
        JsonValueKind.String => !string.IsNullOrEmpty(v.GetString()) && v.GetString() != "0",
        _ => true
    };

    private static bool IsNine(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.Number => v.TryGetInt32(out var n) && n == 9,
        JsonValueKind.String => v.GetString() == "9",
        _ => false
    };

    private static string Truncate(string s) => s.Length <= 300 ? s : s[..300];
}
