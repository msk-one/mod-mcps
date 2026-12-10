using System.Net;

namespace ModHostingMcp.Adapters.ModDb;

/// <summary>
/// Follows redirects by hand so every hop can be prepared separately (cookie only on the base host).
/// The HttpClient given to it must not follow redirects itself.
/// </summary>
internal static class ModDbRedirects
{
    public const int MaxRedirects = 5;

    public static async Task<(Uri FinalUrl, HttpStatusCode Status, string Body)> SendAsync(
        HttpClient http,
        HttpMethod method,
        Uri url,
        HttpContent? content,
        string accept,
        string userAgent,
        Func<Uri, HttpRequestMessage, CancellationToken, Task> prepareHop,
        CancellationToken ct)
    {
        for (var hop = 0; ; hop++)
        {
            using var req = new HttpRequestMessage(method, url) { Content = content };
            req.Headers.Add("Accept", accept);
            req.Headers.UserAgent.ParseAdd(userAgent);
            await prepareHop(url, req, ct);

            using var resp = await http.SendAsync(req, ct);

            if (resp.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
                or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect
                && resp.Headers.Location is { } location)
            {
                if (hop >= MaxRedirects)
                {
                    throw new InvalidOperationException($"ModDB redirected more than {MaxRedirects} times starting from '{url}'.");
                }

                var next = location.IsAbsoluteUri ? location : new Uri(url, location);
                if (resp.StatusCode is HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
                {
                    if (content is not null)
                    {
                        throw new InvalidOperationException(
                            $"ModDB answered the {method} to '{url}' with a {(int)resp.StatusCode} redirect to '{next}'. The form body cannot be re-sent, so the request was not repeated.");
                    }
                }
                else
                {
                    method = HttpMethod.Get;
                    content = null;
                }

                url = next;
                continue;
            }

            return (url, resp.StatusCode, await resp.Content.ReadAsStringAsync(ct));
        }
    }
}
