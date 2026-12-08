using System.Text;
using System.Text.RegularExpressions;

namespace ModHostingMcp.Core.Services;

/// <summary>
/// Converts common GitHub-flavored Markdown (headings, bold, italic, links, inline code,
/// fenced code blocks, and bullet lists) into Nexus Mods / ModDB-compatible BBCode.
/// </summary>
public static partial class MarkdownToBbCodeConverter
{
    [GeneratedRegex(@"^###\s+(.+)$")]
    private static partial Regex Heading3Regex();

    [GeneratedRegex(@"^##\s+(.+)$")]
    private static partial Regex Heading2Regex();

    [GeneratedRegex(@"^#\s+(.+)$")]
    private static partial Regex Heading1Regex();

    [GeneratedRegex(@"^[-*]\s+(.+)$")]
    private static partial Regex BulletRegex();

    [GeneratedRegex(@"\[([^\]]+)\]\((https?://[^\s)]+)\)")]
    private static partial Regex LinkRegex();

    [GeneratedRegex(@"\*\*([^*]+)\*\*")]
    private static partial Regex BoldRegex();

    [GeneratedRegex(@"(?<!\*)\*([^*]+)\*(?!\*)")]
    private static partial Regex ItalicRegex();

    [GeneratedRegex(@"`([^`]+)`")]
    private static partial Regex InlineCodeRegex();

    public static string Convert(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return string.Empty;
        }

        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        var sb = new StringBuilder();
        var inCodeBlock = false;
        var inList = false;

        foreach (var rawLine in lines)
        {
            var trimmed = rawLine.Trim();

            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                if (inList)
                {
                    sb.AppendLine("[/list]");
                    inList = false;
                }

                sb.AppendLine(inCodeBlock ? "[/code]" : "[code]");
                inCodeBlock = !inCodeBlock;
                continue;
            }

            if (inCodeBlock)
            {
                sb.AppendLine(rawLine);
                continue;
            }

            var bulletMatch = BulletRegex().Match(trimmed);
            if (bulletMatch.Success)
            {
                if (!inList)
                {
                    sb.AppendLine("[list]");
                    inList = true;
                }

                sb.Append("[*]").AppendLine(ConvertInline(bulletMatch.Groups[1].Value));
                continue;
            }

            if (inList)
            {
                sb.AppendLine("[/list]");
                inList = false;
            }

            if (Heading1Regex().Match(trimmed) is { Success: true } h1)
            {
                sb.Append("[size=5][b]").Append(ConvertInline(h1.Groups[1].Value)).AppendLine("[/b][/size]");
                continue;
            }

            if (Heading2Regex().Match(trimmed) is { Success: true } h2)
            {
                sb.Append("[size=4][b]").Append(ConvertInline(h2.Groups[1].Value)).AppendLine("[/b][/size]");
                continue;
            }

            if (Heading3Regex().Match(trimmed) is { Success: true } h3)
            {
                sb.Append("[size=3][b]").Append(ConvertInline(h3.Groups[1].Value)).AppendLine("[/b][/size]");
                continue;
            }

            sb.AppendLine(ConvertInline(rawLine));
        }

        if (inList)
        {
            sb.AppendLine("[/list]");
        }

        if (inCodeBlock)
        {
            sb.AppendLine("[/code]");
        }

        return sb.ToString().TrimEnd();
    }

    private static string ConvertInline(string text)
    {
        var result = LinkRegex().Replace(text, "[url=$2]$1[/url]");
        result = BoldRegex().Replace(result, "[b]$1[/b]");
        result = ItalicRegex().Replace(result, "[i]$1[/i]");
        result = InlineCodeRegex().Replace(result, "[font=Courier New]$1[/font]");
        return result;
    }
}
