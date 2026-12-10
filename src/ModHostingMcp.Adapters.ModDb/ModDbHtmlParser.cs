using System.Net;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using HtmlAgilityPack;
using ModHostingMcp.Core.Models;

namespace ModHostingMcp.Adapters.ModDb;

public sealed record ModDbRssItem
{
    public required string Title { get; init; }
    public string? Link { get; init; }
    public string? Guid { get; init; }
    public string? Description { get; init; }
    public DateTimeOffset? PublishedAt { get; init; }
}

/// <summary>
/// Parses public ModDB mod HTML pages and official ModDB RSS feeds without scraping restricted download endpoints.
/// </summary>
public static partial class ModDbHtmlParser
{
    [GeneratedRegex(@"[\d,]+")]
    private static partial Regex DigitsRegex();

    [GeneratedRegex(@"v?(\d+\.\d+(?:\.\d+)*(?:[-+][A-Za-z0-9.]+)?)")]
    private static partial Regex VersionRegex();

    private static string? StripTypeSuffix(string? title)
    {
        if (title is null)
        {
            return null;
        }

        var trimmed = title.Trim();
        return trimmed.EndsWith(" mod", StringComparison.OrdinalIgnoreCase) ? trimmed[..^4].TrimEnd() : trimmed;
    }

    public static ModSummary ParseModPage(string html, string slug, string pageUrl)
    {
        var doc = new HtmlDocument();
        doc.LoadHtml(html);

        // The page heading holds the plain name; og:title adds " mod" (or " addon") after it.
        var title =
            CleanText(doc.DocumentNode.SelectSingleNode("//div[contains(@class,'title')]//h2[@itemprop='name']//a")?.InnerText)
            ?? StripTypeSuffix(GetMetaContent(doc, "property", "og:title"))
            ?? CleanText(doc.DocumentNode.SelectSingleNode("//div[contains(@class,'title')]//h2//a")?.InnerText)
            ?? CleanText(doc.DocumentNode.SelectSingleNode("//h1")?.InnerText)
            ?? CleanText(doc.DocumentNode.SelectSingleNode("//title")?.InnerText)
            ?? slug;

        // Strip trailing " mod - ModDB" / " - Mod DB" suffix if pulled from <title>
        title = Regex.Replace(title, @"\s+(?:mod\s+)?-\s+Mod\s*DB\s*$", string.Empty, RegexOptions.IgnoreCase).Trim();

        var summary =
            GetMetaContent(doc, "property", "og:description")
            ?? GetMetaContent(doc, "name", "description")
            ?? CleanText(doc.DocumentNode.SelectSingleNode("//div[contains(@class,'profile')]//p")?.InnerText);

        var extra = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Extract profile key/value rows common in ModDB profile boxes (<div class="row"><h5>Key</h5><span class="summary">Value</span></div>)
        var rows = doc.DocumentNode.SelectNodes("//div[contains(@class,'row')][h5 and span[contains(@class,'summary')]]");
        if (rows is not null)
        {
            foreach (var row in rows)
            {
                var key = CleanText(row.SelectSingleNode("./h5")?.InnerText);
                var val = CleanText(row.SelectSingleNode("./span[contains(@class,'summary')]")?.InnerText);
                if (!string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(val))
                {
                    extra[key] = val;
                }
            }
        }

        extra.TryGetValue("Creator", out var creator);
        extra.TryGetValue("Company", out var company);
        extra.TryGetValue("Game", out var game);
        extra.TryGetValue("Status", out var status);
        extra.TryGetValue("Version", out var version);

        long? visits = null;
        if (extra.TryGetValue("Visits", out var visitsRaw) || extra.TryGetValue("Downloads", out visitsRaw))
        {
            var m = DigitsRegex().Match(visitsRaw);
            if (m.Success && long.TryParse(m.Value.Replace(",", string.Empty), out var parsed))
            {
                visits = parsed;
            }
        }

        return new ModSummary
        {
            Site = "moddb",
            ModId = slug,
            GameDomain = game,
            Name = title,
            Summary = summary,
            Author = creator ?? company,
            Version = version,
            Status = status,
            Downloads = visits,
            WebUrl = pageUrl,
            Extra = extra.Count > 0 ? extra : null
        };
    }

    public static IReadOnlyList<ModDbRssItem> ParseRssFeed(string xml)
    {
        var doc = XDocument.Parse(xml);
        var items = new List<ModDbRssItem>();

        foreach (var item in doc.Descendants("item"))
        {
            var title = CleanText(item.Element("title")?.Value);
            if (string.IsNullOrWhiteSpace(title))
            {
                continue;
            }

            DateTimeOffset? pubDate = null;
            if (DateTimeOffset.TryParse(item.Element("pubDate")?.Value, out var dt))
            {
                pubDate = dt;
            }

            items.Add(new ModDbRssItem
            {
                Title = title,
                Link = item.Element("link")?.Value?.Trim(),
                Guid = item.Element("guid")?.Value?.Trim(),
                Description = CleanText(item.Element("description")?.Value),
                PublishedAt = pubDate
            });
        }

        return items;
    }

    public static IReadOnlyList<ModFileRecord> RssItemsToFileRecords(IReadOnlyList<ModDbRssItem> items)
    {
        var records = new List<ModFileRecord>(items.Count);
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var versionMatch = VersionRegex().Match(item.Title);
            var id = ExtractTrailingSegment(item.Link ?? item.Guid) ?? $"rss-{i + 1}";

            records.Add(new ModFileRecord
            {
                Site = "moddb",
                FileId = id,
                Name = item.Title,
                Version = versionMatch.Success ? versionMatch.Groups[1].Value : null,
                Category = "download",
                Description = item.Description,
                WebUrl = item.Link,
                UploadedAt = item.PublishedAt
            });
        }

        return records;
    }

    public static bool LooksLikeAntiBotChallenge(HttpStatusCode statusCode, string body)
    {
        if (statusCode is HttpStatusCode.Forbidden or HttpStatusCode.ServiceUnavailable or (HttpStatusCode)429)
        {
            if (body.Contains("cf-challenge", StringComparison.OrdinalIgnoreCase)
                || body.Contains("Just a moment", StringComparison.OrdinalIgnoreCase)
                || body.Contains("captcha", StringComparison.OrdinalIgnoreCase)
                || body.Contains("Attention Required", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string? GetMetaContent(HtmlDocument doc, string attr, string attrValue)
    {
        var node = doc.DocumentNode.SelectSingleNode($"//meta[@{attr}='{attrValue}']");
        var content = node?.GetAttributeValue("content", string.Empty);
        return CleanText(content);
    }

    private static string? CleanText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var decoded = WebUtility.HtmlDecode(raw);
        var collapsed = Regex.Replace(decoded, @"\s+", " ").Trim();
        return string.IsNullOrWhiteSpace(collapsed) ? null : collapsed;
    }

    private static string? ExtractTrailingSegment(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        var trimmed = url.TrimEnd('/');
        var idx = trimmed.LastIndexOf('/');
        return idx >= 0 && idx + 1 < trimmed.Length ? trimmed[(idx + 1)..] : trimmed;
    }
}
