using HtmlAgilityPack;
using ModHostingMcp.Adapters.ModDb;
using Xunit;

namespace ModHostingMcp.Tests;

public sealed class ModDbHtmlTests
{
    private static readonly HashSet<string> Allowed = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "a", "span", "div", "video", "source", "iframe", "object", "param", "code", "pre", "embed",
        "img", "br", "acronym", "strong", "h2", "h3", "em", "del", "u", "blockquote", "ol", "ul", "li",
        "sub", "sup", "center", "hr",
    };

    [Fact]
    public void Headings_MapToModDbSet()
    {
        var html = ModDbHtml.FromMarkdown("# A\n## B\n### C\n#### D");
        Assert.Contains("<strong>A</strong>", html);
        Assert.Contains("<h2>B</h2>", html);
        Assert.Contains("<h3>C</h3>", html);
        Assert.Contains("<strong>D</strong>", html);
        Assert.DoesNotContain("<h1", html);
        Assert.DoesNotContain("<h4", html);
        Assert.DoesNotContain("id=", html);
    }

    [Fact]
    public void Lists_Links_Emphasis_Code_Blockquote_Rule()
    {
        var html = ModDbHtml.FromMarkdown(
            "- one\n- two\n\n1. first\n2. second\n\n[site](https://example.com)\n\n**b** *i* `c`\n\n```\nblock\n```\n\n> quote\n\n---\n");
        Assert.Contains("<ul>", html);
        Assert.Contains("<ol>", html);
        Assert.Contains("<li>one</li>", html);
        Assert.Contains("<a href=\"https://example.com\">site</a>", html);
        Assert.Contains("<strong>b</strong>", html);
        Assert.Contains("<em>i</em>", html);
        Assert.Contains("<code>c</code>", html);
        Assert.Contains("<pre>", html);
        Assert.Contains("<blockquote>", html);
        Assert.Contains("<hr />", html);
    }

    [Fact]
    public void Images_KeepSrcAndAlt()
    {
        var html = ModDbHtml.FromMarkdown("![shot](https://example.com/a.png)");
        Assert.Contains("<img", html);
        Assert.Contains("src=\"https://example.com/a.png\"", html);
        Assert.Contains("alt=\"shot\"", html);
    }

    [Fact]
    public void RawHtml_IsEscaped()
    {
        var html = ModDbHtml.FromMarkdown("<script>alert(1)</script>");
        Assert.Contains("&lt;script&gt;", html);
        Assert.DoesNotContain("<script", html);
    }

    [Fact]
    public void Output_UsesOnlyAllowedTags()
    {
        var md = "# T\n\n## H\n\n##### Five\n\n###### Six\n\n~~gone~~ ==mark== text^up^\n\n| a | b |\n|---|---|\n| 1 | 2 |\n\n- [x] done\n- item\n\n![i](https://e.com/i.png)\n\n[l](https://e.com)\n\n> q\n\n```\ncode\n```\n\n<div onclick=\"x\">raw</div>\n\nterm[^1]\n\n[^1]: note\n";
        var doc = new HtmlDocument();
        doc.LoadHtml(ModDbHtml.FromMarkdown(md));
        var bad = doc.DocumentNode.Descendants().Where(n => n.NodeType == HtmlNodeType.Element && !Allowed.Contains(n.Name)).Select(n => n.Name).ToList();
        Assert.Empty(bad);
        foreach (var a in doc.DocumentNode.Descendants("a"))
            Assert.All(a.Attributes.Select(x => x.Name), n => Assert.Contains(n, new[] { "name", "href", "target", "title", "rel", "class", "style" }));
        foreach (var img in doc.DocumentNode.Descendants("img"))
            Assert.All(img.Attributes.Select(x => x.Name), n => Assert.Contains(n, new[] { "src", "alt", "title", "width", "height", "class", "align", "style" }));
        foreach (var n in doc.DocumentNode.Descendants().Where(n => n.NodeType == HtmlNodeType.Element && n.Name is not ("a" or "img")))
            Assert.DoesNotContain(n.Attributes, x => x.Name is "id" or "onclick");
    }

    [Fact]
    public void PlainText_StripsMarkupAndCutsAtWord()
    {
        var text = ModDbHtml.PlainText("# Title\n\nSome **bold** text and a [link](https://example.com) here.\n\n- item", 30);
        Assert.Equal("Title Some bold text and a", text);
        Assert.True(text.Length <= 30);
        Assert.DoesNotContain("*", text);
        Assert.False(text.EndsWith(' '));
    }

    [Fact]
    public void PlainText_ShortInputIsKeptWhole_AndLongFirstWordIsCutAtLimit()
    {
        Assert.Equal("Hello world", ModDbHtml.PlainText("Hello   \n\n world", 100));
        Assert.Equal("abcde", ModDbHtml.PlainText("abcdefghij klm", 5));
        Assert.Equal("", ModDbHtml.PlainText("", 10));
    }

    [Theory]
    [InlineData("[x](javascript:alert(1))")]
    [InlineData("[x](JaVaScRiPt:alert(1))")]
    [InlineData("[x](&#106;avascript:alert(1))")]
    [InlineData("[x](data:text/html,hi)")]
    [InlineData("<javascript:alert(1)>")]
    [InlineData("[x](java\tscript:alert(1))")]
    [InlineData("[x](vbscript:msgbox(1))")]
    public void HostileLinks_AreUnwrapped(string md)
    {
        var html = ModDbHtml.FromMarkdown(md);
        Assert.DoesNotContain("<a", html);
        Assert.DoesNotContain("href", html);
    }

    [Theory]
    [InlineData("![i](javascript:alert(1))")]
    [InlineData("![i](data:image/svg+xml,x)")]
    [InlineData("![i](&#106;avascript:alert(1))")]
    [InlineData("![i](mailto:a@b.c)")]
    public void HostileImages_AreDropped(string md)
    {
        var html = ModDbHtml.FromMarkdown(md);
        Assert.DoesNotContain("<img", html);
        Assert.DoesNotContain("src=", html);
    }

    [Fact]
    public void HostileLink_KeepsItsText()
    {
        Assert.Contains("click", ModDbHtml.FromMarkdown("[click](javascript:alert(1))"));
    }

    [Fact]
    public void SafeUrls_PassThrough()
    {
        Assert.Contains("href=\"https://example.com/a\"", ModDbHtml.FromMarkdown("[x](https://example.com/a)"));
        Assert.Contains("href=\"http://example.com\"", ModDbHtml.FromMarkdown("[x](http://example.com)"));
        Assert.Contains("href=\"mailto:a@b.c\"", ModDbHtml.FromMarkdown("[x](mailto:a@b.c)"));
        Assert.Contains("href=\"/mods/x\"", ModDbHtml.FromMarkdown("[x](/mods/x)"));
        Assert.Contains("href=\"#top\"", ModDbHtml.FromMarkdown("[x](#top)"));
        Assert.Contains("src=\"https://e.com/i.png\"", ModDbHtml.FromMarkdown("![i](https://e.com/i.png)"));
    }
}
