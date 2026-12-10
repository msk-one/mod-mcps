using System.Net;
using System.Text;
using HtmlAgilityPack;
using Markdig;

namespace ModHostingMcp.Adapters.ModDb;

/// <summary>Turns Markdown into the HTML subset that ModDB's TinyMCE editor keeps.</summary>
public static class ModDbHtml
{
    private static readonly HashSet<string> AllowedTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "a", "span", "div", "video", "source", "iframe", "object", "param", "code", "pre", "embed",
        "img", "br", "acronym", "strong", "h2", "h3", "em", "del", "u", "blockquote", "ol", "ul", "li",
        "sub", "sup", "center", "hr",
    };

    private static readonly string[] AnchorAttributes = ["name", "href", "target", "title", "rel", "class", "style"];
    private static readonly string[] ImageAttributes = ["src", "alt", "title", "width", "height", "class", "align", "style"];

    private static readonly HashSet<string> StrongHeadings = new(StringComparer.OrdinalIgnoreCase) { "h1", "h4", "h5", "h6" };

    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .DisableHtml()
        .UseEmphasisExtras()
        .UseAutoLinks()
        .Build();

    public static string FromMarkdown(string markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return string.Empty;

        var doc = new HtmlDocument();
        doc.LoadHtml(Markdown.ToHtml(markdown, Pipeline));
        Clean(doc.DocumentNode);

        var sb = new StringBuilder();
        foreach (var child in doc.DocumentNode.ChildNodes) Write(child, sb);
        return sb.ToString().Trim();
    }

    public static string PlainText(string markdown, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(markdown) || maxLength <= 0) return string.Empty;

        var doc = new HtmlDocument();
        doc.LoadHtml(Markdown.ToHtml(markdown, Pipeline));
        var text = WebUtility.HtmlDecode(BlockText(doc.DocumentNode));
        var collapsed = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (collapsed.Length <= maxLength) return collapsed;

        // Cut at the last space within the limit so no word is split.
        var cut = collapsed.LastIndexOf(' ', maxLength);
        if (cut <= 0) return collapsed[..maxLength];
        return collapsed[..cut].TrimEnd();
    }

    // Text of a node with a space between elements so words from neighbouring blocks do not fuse.
    private static string BlockText(HtmlNode node)
    {
        var sb = new StringBuilder();
        foreach (var n in node.DescendantsAndSelf())
        {
            if (n.NodeType == HtmlNodeType.Text) sb.Append(n.InnerText);
            else if (n.NodeType == HtmlNodeType.Element && n.Name is not ("strong" or "em" or "code" or "a" or "del" or "span")) sb.Append(' ');
        }
        return sb.ToString();
    }

    private static void Clean(HtmlNode parent)
    {
        foreach (var child in parent.ChildNodes.ToList())
        {
            if (child.NodeType != HtmlNodeType.Element) continue;
            Clean(child);

            if (StrongHeadings.Contains(child.Name))
            {
                var strong = HtmlNode.CreateNode("<strong></strong>");
                foreach (var c in child.ChildNodes.ToList()) strong.AppendChild(c);
                parent.ReplaceChild(strong, child);
                // The heading was a block; keep a line break so the next block does not run on.
                parent.InsertAfter(HtmlNode.CreateNode("<br>"), strong);
            }
            else if (!AllowedTags.Contains(child.Name)
                || (child.Name.Equals("a", StringComparison.OrdinalIgnoreCase) && !IsSafeUrl(child.GetAttributeValue("href", null), allowMailto: true) && child.Attributes.Contains("href"))
                || (child.Name.Equals("img", StringComparison.OrdinalIgnoreCase) && !IsSafeUrl(child.GetAttributeValue("src", null), allowMailto: false)))
            {
                if (child.Name.Equals("img", StringComparison.OrdinalIgnoreCase))
                {
                    parent.RemoveChild(child);
                    continue;
                }
                // Drop the element, keep its content.
                foreach (var c in child.ChildNodes.ToList()) parent.InsertBefore(c, child);
                parent.RemoveChild(child);
            }
            else
            {
                var keep = child.Name.ToLowerInvariant() switch
                {
                    "a" => AnchorAttributes,
                    "img" => ImageAttributes,
                    _ => Array.Empty<string>(),
                };
                foreach (var attr in child.Attributes.ToList())
                    if (!keep.Contains(attr.Name, StringComparer.OrdinalIgnoreCase)) attr.Remove();
            }
        }
    }

    // Entity-decode, trim and strip control characters (browsers ignore tabs and newlines inside a scheme),
    // then allow only http, https, mailto (links), relative URLs and fragments.
    private static bool IsSafeUrl(string? raw, bool allowMailto)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var url = new string(WebUtility.HtmlDecode(raw).Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (url.Length == 0) return false;
        var colon = url.IndexOf(':');
        if (colon < 0) return true;
        var scheme = url[..colon];
        if (!System.Text.RegularExpressions.Regex.IsMatch(scheme, "^[A-Za-z][A-Za-z0-9+.-]*$")) return true;
        return scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
            || scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
            || (allowMailto && scheme.Equals("mailto", StringComparison.OrdinalIgnoreCase));
    }

    private static void Write(HtmlNode node, StringBuilder sb)
    {
        switch (node.NodeType)
        {
            case HtmlNodeType.Text:
                sb.Append(((HtmlTextNode)node).Text);
                break;
            case HtmlNodeType.Element:
                sb.Append('<').Append(node.Name);
                foreach (var a in node.Attributes)
                    sb.Append(' ').Append(a.Name).Append("=\"").Append((a.Value ?? string.Empty).Replace("\"", "&quot;")).Append('"');
                if (node.Name is "br" or "hr" or "img")
                {
                    sb.Append(" />");
                    break;
                }
                sb.Append('>');
                foreach (var c in node.ChildNodes) Write(c, sb);
                sb.Append("</").Append(node.Name).Append('>');
                break;
        }
    }
}
