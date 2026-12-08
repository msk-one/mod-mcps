using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ModHostingMcp.Adapters.NexusMods;

/// <summary>
/// Helpers for mod page descriptions as Nexus Mods stores them.
/// The API returns the description in the mod page editor's storage format: a <c>&lt;br /&gt;</c>
/// after every line break, HTML entities for some characters, and non-breaking spaces where the
/// editor typed runs of spaces. <see cref="FromStored"/> turns that back into the BBCode you would
/// paste into the editor, and <see cref="ContentKey"/> gives a form in which two descriptions
/// compare equal when the page renders the same.
/// </summary>
public static partial class NexusBbCode
{
    // Tags the page renders as blocks. The editor drops or adds line breaks around them,
    // so a line break next to one of these makes no difference to the page. A tag name ends
    // at "]", "=" or whitespace; \b would not work there, because "*]" has no word character.
    private const string BlockTags = "list|\\*|center|left|right|line|code|quote|spoiler";

    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex BrTag();

    [GeneratedRegex(@"[ \t]*\n\s*(?=\[/?(?:" + BlockTags + @")(?=[\]=\s])[^\]]*\])", RegexOptions.IgnoreCase)]
    private static partial Regex BreakBeforeBlockTag();

    [GeneratedRegex(@"(\[/?(?:" + BlockTags + @")(?=[\]=\s])[^\]]*\])[ \t]*\n\s*", RegexOptions.IgnoreCase)]
    private static partial Regex BreakAfterBlockTag();

    [GeneratedRegex(@"[ \t]+\n")]
    private static partial Regex TrailingSpace();

    [GeneratedRegex(@"\n{2,}")]
    private static partial Regex BlankLines();

    /// <summary>Converts a description as the API returns it into editor BBCode.</summary>
    public static string FromStored(string? stored)
    {
        if (string.IsNullOrEmpty(stored))
        {
            return string.Empty;
        }

        var text = stored.Replace("\r\n", "\n");
        text = BrTag().Replace(text, string.Empty);
        text = WebUtility.HtmlDecode(text);
        return text.Replace(' ', ' ');
    }

    /// <summary>
    /// A comparison form: line endings unified, trailing spaces and blank-line runs collapsed,
    /// and line breaks next to block tags removed. Two descriptions with the same key render the same.
    /// </summary>
    public static string ContentKey(string bbcode)
    {
        var text = bbcode.Replace("\r\n", "\n").Replace(' ', ' ');
        text = TrailingSpace().Replace(text, "\n");
        text = BreakBeforeBlockTag().Replace(text, string.Empty);
        text = BreakAfterBlockTag().Replace(text, "$1");
        text = BlankLines().Replace(text, "\n");
        return text.Trim();
    }

    public static bool RenderEquivalent(string a, string b) => ContentKey(a) == ContentKey(b);

    public static string Sha256Hex(string text)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>
    /// Line diff of two descriptions after <see cref="ContentKey"/> normalization.
    /// Lines start with "- " (only in <paramref name="from"/>) or "+ " (only in <paramref name="to"/>).
    /// </summary>
    public static DescriptionDiff Diff(string from, string to, int maxLines = 200)
    {
        var a = ContentKey(from).Split('\n');
        var b = ContentKey(to).Split('\n');

        // LCS table over lines. Mod descriptions run to a few hundred lines, so O(n*m) is fine.
        var lcs = new int[a.Length + 1, b.Length + 1];
        for (var i = a.Length - 1; i >= 0; i--)
        {
            for (var j = b.Length - 1; j >= 0; j--)
            {
                lcs[i, j] = a[i] == b[j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
            }
        }

        var lines = new List<string>();
        int removed = 0, added = 0, x = 0, y = 0;
        while (x < a.Length || y < b.Length)
        {
            if (x < a.Length && y < b.Length && a[x] == b[y])
            {
                x++;
                y++;
            }
            else if (x < a.Length && (y == b.Length || lcs[x + 1, y] >= lcs[x, y + 1]))
            {
                removed++;
                if (lines.Count < maxLines) lines.Add("- " + a[x]);
                x++;
            }
            else
            {
                added++;
                if (lines.Count < maxLines) lines.Add("+ " + b[y]);
                y++;
            }
        }

        return new DescriptionDiff
        {
            Equivalent = removed == 0 && added == 0,
            LinesRemoved = removed,
            LinesAdded = added,
            Lines = lines,
            Truncated = removed + added > lines.Count
        };
    }
}

public sealed record DescriptionDiff
{
    [JsonPropertyName("equivalent")]
    public bool Equivalent { get; init; }

    [JsonPropertyName("lines_removed")]
    public int LinesRemoved { get; init; }

    [JsonPropertyName("lines_added")]
    public int LinesAdded { get; init; }

    [JsonPropertyName("lines")]
    public IReadOnlyList<string> Lines { get; init; } = [];

    [JsonPropertyName("truncated")]
    public bool Truncated { get; init; }
}
