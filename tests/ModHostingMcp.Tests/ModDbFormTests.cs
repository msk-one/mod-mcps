using System.Net;
using ModHostingMcp.Adapters.ModDb;
using Xunit;

namespace ModHostingMcp.Tests;

public sealed class ModDbFormTests
{
    private const string Hash = "0123456789abcdef0123456789abcdef";
    private static readonly Uri PageUrl = new("https://www.moddb.com/mods/test-mod/downloads/add");

    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ModDb", name));

    private static ModDbPage Page(string html) => new(PageUrl, HttpStatusCode.OK, html);

    [Fact]
    public void Parse_AddForm_ReadsHashUploadUrlAndLimits()
    {
        var form = ModDbForm.Parse(Fixture("downloads-add.html"), PageUrl, "downloadsform");

        Assert.NotNull(form);
        Assert.Equal(Hash, form.FormHash);
        Assert.Equal("https://www.moddb.com/mods/test-mod/downloads/add", form.Action.ToString());
        Assert.Equal($"https://upload.moddb.com/downloads/ajax/upload/{Hash}", form.UploadUrl!.ToString());
        Assert.Equal((50, 1000), form.TextLimits["summary"]);
        Assert.Equal(52428800L, form.FileLimits["filedata"].MaxKb);
        Assert.Contains("zip", form.FileLimits["filedata"].Extensions);
        Assert.Equal(8192L, form.FileLimits["logo"].MaxKb);
        var category = form.Fields.Single(f => f.Name == "category");
        Assert.Equal("select", category.Kind);
        Assert.False(category.Required);
        Assert.True(form.Fields.Single(f => f.Name == "name").Required);
        Assert.Contains(("2", "Full Version"), category.Options);
        Assert.Equal(80, form.Fields.Single(f => f.Name == "name").MaxLength);
        Assert.Equal("file", form.Fields.Single(f => f.Name == "logo").Kind);
        Assert.Equal("submit", form.Fields.Single(f => f.Name == "downloads").Kind);
    }

    [Fact]
    public void Parse_GuestPage_ReturnsNull()
    {
        Assert.Null(ModDbForm.Parse(Fixture("downloads-add-guest.html"), PageUrl, "downloadsform"));
    }

    [Fact]
    public void Parse_ArticleForm_ReadsSummaryLimit()
    {
        var form = ModDbForm.Parse(Fixture("articles-add.html"), PageUrl, "articlesform");
        Assert.NotNull(form);
        Assert.Equal((50, 500), form.TextLimits["summary"]);
        Assert.Null(form.UploadUrl);
    }

    [Fact]
    public void RoundTrip_KeepsEverySelectedOptionAndOnlyCheckedBoxes()
    {
        var form = ModDbForm.Parse(Fixture("mods-edit.html"), PageUrl, "modsform")!;
        var values = form.RoundTripValues();

        Assert.Equal(["1", "3"], values.Where(p => p.Key == "links[]").Select(p => p.Value).ToArray());
        Assert.Equal("7", Assert.Single(values, p => p.Key == "game").Value);
        Assert.Equal(["admin[articles]", "admin[downloads]"], values.Where(p => p.Key.StartsWith("admin[")).Select(p => p.Key).ToArray());
        Assert.DoesNotContain(values, p => p.Key is "icon" or "logo" or "header");
        Assert.Contains(new KeyValuePair<string, string>("formhash", Hash), values);
        Assert.Contains(new KeyValuePair<string, string>("description", "<p>Hello &amp; welcome</p>"), values);
        Assert.Contains(new KeyValuePair<string, string>("mods", "Submit"), values);
    }

    [Fact]
    public void Fingerprint_ChangesWhenAnyValueChanges_AndIgnoresFormHash()
    {
        var html = Fixture("mods-edit.html");
        var baseline = ModDbForm.Parse(html, PageUrl, "modsform")!.Fingerprint();

        Assert.Matches("^[0-9a-f]{64}$", baseline);
        Assert.Equal(baseline, ModDbForm.Parse(html.Replace(Hash, "fedcba9876543210fedcba9876543210"), PageUrl, "modsform")!.Fingerprint());
        Assert.NotEqual(baseline, ModDbForm.Parse(html.Replace("Test Mod", "Test Mod 2"), PageUrl, "modsform")!.Fingerprint());
        Assert.NotEqual(baseline, ModDbForm.Parse(html.Replace("name=\"admin[media]\" value=\"1\"", "name=\"admin[media]\" value=\"1\" checked"), PageUrl, "modsform")!.Fingerprint());
        Assert.NotEqual(baseline, ModDbForm.Parse(html.Replace("<option value=\"2\">Linux", "<option value=\"2\" selected>Linux"), PageUrl, "modsform")!.Fingerprint());
    }

    [Fact]
    public void ParsePostResult_Success_Errors_SingleError_Awaiting()
    {
        var ok = ModDbForm.ParsePostResult(Page(Fixture("post-success.html")), "downloadsform");
        Assert.True(ok.Success);
        Assert.False(ok.AwaitingAuthorisation);
        Assert.Empty(ok.Errors);

        var two = ModDbForm.ParsePostResult(Page(Fixture("post-error.html")), "downloadsform");
        Assert.False(two.Success);
        Assert.Equal(["Name is required", "Summary is too short"], two.Errors);

        var one = ModDbForm.ParsePostResult(Page(Fixture("post-error-single.html")), "downloadsform");
        Assert.False(one.Success);
        Assert.Equal(["The logo file is too large"], one.Errors);

        var awaiting = ModDbForm.ParsePostResult(
            Page("<html><body><a id=\"downloadmirrorstoggle\"></a><p>This file is currently awaiting authorisation.</p></body></html>"),
            "downloadsform");
        Assert.True(awaiting.Success);
        Assert.True(awaiting.AwaitingAuthorisation);
    }

    [Fact]
    public void ParsePostResult_NonFileForm_SucceedsWhenFormIsGone()
    {
        Assert.True(ModDbForm.ParsePostResult(Page("<html><body><div id=\"searchbox\"><span class=\"member\"><a href=\"/members/testmember\">T</a></span></div><h1>Mod</h1></body></html>"), "modsform").Success);
        Assert.False(ModDbForm.ParsePostResult(Page(Fixture("mods-edit.html")), "modsform").Success);
    }

    [Fact]
    public void ParsePostResult_NonFileForm_PermissionNoticeIsNotSuccess()
    {
        var html = "<html><body><div id=\"searchbox\"><span class=\"member\"><a href=\"/members/testmember\">T</a></span></div>" +
                   "<p>You do not have permission to add the requested articles content</p></body></html>";
        var outcome = ModDbForm.ParsePostResult(Page(html), "articlesform");
        Assert.False(outcome.Success);
        Assert.False(outcome.Refused);
    }

    [Fact]
    public void ParsePostResult_NonFileForm_WithoutMemberMarkupIsNotSuccess()
    {
        var outcome = ModDbForm.ParsePostResult(Page("<html><body><h1>Mod</h1></body></html>"), "articlesform");
        Assert.False(outcome.Success);
        Assert.False(outcome.Refused);
        Assert.Single(outcome.Errors);
    }

    [Fact]
    public void RoundTrip_DateChooseSelectDefaultsToFirstOption()
    {
        var form = ModDbForm.Parse(Fixture("downloads-add.html"), PageUrl, "downloadsform")!;
        Assert.Equal("0", Assert.Single(form.RoundTripValues(), p => p.Key == "datechoose").Value);
        var article = ModDbForm.Parse(Fixture("articles-add.html"), PageUrl, "articlesform")!;
        Assert.Equal("0", Assert.Single(article.RoundTripValues(), p => p.Key == "datechoose").Value);
    }

    [Fact]
    public void RoundTrip_TwoLinksSelects_KeepOrderAndPreselectedMod()
    {
        var form = ModDbForm.Parse(Fixture("downloads-add.html"), PageUrl, "downloadsform")!;
        Assert.Equal(["Some Mod (Some Game)|mods100"], form.RoundTripValues().Where(p => p.Key == "links[]").Select(p => p.Value).ToArray());

        var html = Fixture("downloads-add.html").Replace("<option value=\"Windows|platforms1\">", "<option value=\"Windows|platforms1\" selected>");
        var both = ModDbForm.Parse(html, PageUrl, "downloadsform")!;
        Assert.Equal(["Windows|platforms1", "Some Mod (Some Game)|mods100"], both.RoundTripValues().Where(p => p.Key == "links[]").Select(p => p.Value).ToArray());
    }

    [Fact]
    public void RoundTrip_EscapedTextareaDecodesToHtml()
    {
        var form = ModDbForm.Parse(Fixture("mods-edit.html"), PageUrl, "modsform")!;
        Assert.Contains(new KeyValuePair<string, string>("description", "<p>Hello &amp; welcome</p>"), form.RoundTripValues());
    }

    [Fact]
    public void ParsePostResult_FileForm_FailsWithFallbackErrorWhenNotAResult()
    {
        var guest = ModDbForm.ParsePostResult(Page(Fixture("downloads-add-guest.html")), "downloadsform");
        Assert.False(guest.Success);
        Assert.Single(guest.Errors);

        var forbidden = ModDbForm.ParsePostResult(new ModDbPage(PageUrl, HttpStatusCode.Forbidden, "<html><body>Blocked</body></html>"), "downloadsform");
        Assert.False(forbidden.Success);
        Assert.Contains("403", Assert.Single(forbidden.Errors));

        var bare = ModDbForm.ParsePostResult(Page("<html><body><h1>Hello</h1></body></html>"), "downloadsform");
        Assert.False(bare.Success);
        Assert.Single(bare.Errors);
    }

    [Fact]
    public void ParsePostResult_RefusedOnlyWhenModDbShowsErrors()
    {
        Assert.True(ModDbForm.ParsePostResult(Page(Fixture("post-error.html")), "downloadsform").Refused);
        Assert.True(ModDbForm.ParsePostResult(Page(Fixture("post-error-single.html")), "downloadsform").Refused);
        Assert.False(ModDbForm.ParsePostResult(Page(Fixture("post-success.html")), "downloadsform").Refused);

        // Not recognized: the file may exist, so these must not read as a refusal.
        Assert.False(ModDbForm.ParsePostResult(Page("<html><body><h1>Hello</h1></body></html>"), "downloadsform").Refused);
        Assert.False(ModDbForm.ParsePostResult(
            new ModDbPage(PageUrl, HttpStatusCode.InternalServerError, "<html><body>Oops</body></html>"), "downloadsform").Refused);
    }

    [Fact]
    public void ParsePostResult_AwaitingTextDoesNotOverrideErrorTooltip()
    {
        var html = Fixture("post-error.html").Replace(
            "<form", "<p>This mod is currently awaiting authorisation.</p><form", StringComparison.Ordinal);
        var outcome = ModDbForm.ParsePostResult(Page(html), "downloadsform");

        Assert.False(outcome.Success);
        Assert.False(outcome.AwaitingAuthorisation);
        Assert.True(outcome.Refused);
        Assert.Equal(["Name is required", "Summary is too short"], outcome.Errors);
    }

    [Theory]
    [InlineData("downloadsform")]
    [InlineData("articlesform")]
    [InlineData("modsform")]
    public void ParsePostResult_TooltipWithoutForm_IsNotRefused(string formName)
    {
        // A page with a notice in the error tooltip but no form is not the form coming back, so the post may have gone through.
        var outcome = ModDbForm.ParsePostResult(Page(Fixture("post-tooltip-no-form.html")), formName);

        Assert.False(outcome.Success);
        Assert.False(outcome.Refused);
    }

    [Theory]
    [InlineData("articlesform")]
    [InlineData("modsform")]
    public void ParsePostResult_TooltipWithItsOwnForm_IsRefused(string formName)
    {
        var html = Fixture("post-error.html").Replace("downloadsform", formName, StringComparison.Ordinal);
        Assert.True(ModDbForm.ParsePostResult(Page(html), formName).Refused);

        // The error page of another form is not this form coming back.
        Assert.False(ModDbForm.ParsePostResult(Page(Fixture("post-error.html")), formName).Refused);
    }

    [Fact]
    public void RoundTrip_CheckboxWithoutValue_PostsOn()
    {
        var html = Fixture("mods-edit.html")
            .Replace("name=\"admin[articles]\" value=\"1\" checked", "name=\"admin[articles]\" checked", StringComparison.Ordinal)
            .Replace("name=\"admin[downloads]\" value=\"1\" checked", "name=\"admin[downloads]\" value=\"\" checked", StringComparison.Ordinal);
        var values = ModDbForm.Parse(html, PageUrl, "modsform")!.RoundTripValues();

        Assert.Equal("on", Assert.Single(values, p => p.Key == "admin[articles]").Value);
        // An explicit empty value is sent as it is.
        Assert.Equal("", Assert.Single(values, p => p.Key == "admin[downloads]").Value);
    }

    [Fact]
    public void RoundTrip_SkipsDisabledAndOtherSubmits()
    {
        var html = Fixture("mods-edit.html")
            .Replace("<input type=\"submit\" name=\"mods\" value=\"Submit\">",
                "<input type=\"submit\" name=\"delete\" value=\"Delete\"><input type=\"submit\" name=\"mods\" value=\"Submit\"><input type=\"submit\" name=\"preview\" value=\"Preview\">",
                StringComparison.Ordinal)
            .Replace("name=\"nameid\" maxlength=\"80\"", "name=\"nameid\" disabled maxlength=\"80\"", StringComparison.Ordinal)
            .Replace("name=\"admin[downloads]\" value=\"1\" checked", "name=\"admin[downloads]\" value=\"1\" checked disabled", StringComparison.Ordinal)
            .Replace("<select name=\"genre\">", "<fieldset disabled><select name=\"genre\">", StringComparison.Ordinal)
            .Replace("<select name=\"theme\">", "</fieldset><select name=\"theme\">", StringComparison.Ordinal)
            .Replace("<option value=\"7\" selected>Oblivion Remastered</option>", "<option value=\"7\" selected disabled>Oblivion Remastered</option>", StringComparison.Ordinal);
        var form = ModDbForm.Parse(html, PageUrl, "modsform")!;
        var values = form.RoundTripValues();

        Assert.Equal(["mods"], values.Where(p => form.Fields.Any(f => f.Name == p.Key && f.Kind == "submit")).Select(p => p.Key).ToArray());
        Assert.DoesNotContain(values, p => p.Key is "nameid" or "admin[downloads]" or "genre");
        // A browser keeps a selected option selected even when it is disabled, and then sends nothing for the select.
        Assert.DoesNotContain(values, p => p.Key == "game");

        // Disabled controls stay in the parsed fields, so a check for expected fields still finds them.
        Assert.True(form.Fields.Single(f => f.Name == "nameid").Disabled);
        Assert.True(form.Fields.Single(f => f.Name == "genre").Disabled);
        Assert.False(form.Fields.Single(f => f.Name == "theme").Disabled);
    }

    [Fact]
    public void RoundTrip_RadioPostsOnlyTheCheckedOne()
    {
        var html = Fixture("mods-edit.html").Replace(
            "<input type=\"text\" name=\"tbd\" value=\"\">",
            "<input type=\"radio\" name=\"tbd\" value=\"0\"><input type=\"radio\" name=\"tbd\" value=\"1\" checked>",
            StringComparison.Ordinal);
        var values = ModDbForm.Parse(html, PageUrl, "modsform")!.RoundTripValues();

        Assert.Equal(["1"], values.Where(p => p.Key == "tbd").Select(p => p.Value).ToArray());
    }

    [Theory]
    [InlineData("downloadsform")]
    [InlineData("articlesform")]
    public void ParsePostResult_AwaitingNoticeInTheRedTooltip_IsSuccess(string formName)
    {
        var html = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ModDb", "post-file-awaiting.html"));
        var outcome = ModDbForm.ParsePostResult(
            new ModDbPage(new Uri("https://mock.moddb.test/mods/my-mod/downloads/my-mod-10"), System.Net.HttpStatusCode.OK, html), formName);

        Assert.True(outcome.Success);
        Assert.True(outcome.AwaitingAuthorisation);
        Assert.False(outcome.Refused);
        Assert.Empty(outcome.Errors);
    }
}
