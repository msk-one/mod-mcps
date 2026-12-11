using System.Net;
using System.Text;
using System.Text.Json;
using ModHostingMcp.Adapters.ModDb;
using ModHostingMcp.Core.Services;
using Xunit;

namespace ModHostingMcp.Tests;

public sealed class ModDbCreateModTests : IDisposable
{
    private const string Base = "https://mock.moddb.test";
    private const string Home = """<html><body><div id="searchbox"><span class="member"><a href="/members/testmember">TestMember</a></span></div></body></html>""";
    private const string NoMods = """<html><body><div id="searchbox"><span class="member"><a href="/members/testmember">TestMember</a></span></div><a href="/mods/add">Add a mod</a></body></html>""";

    private readonly string _dir = Directory.CreateTempSubdirectory("modmcp-moddb-create-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private sealed class FakeSite
    {
        public string MemberMods { get; set; } = NoMods;
        public string GameSearch { get; set; } = "Elder Scrolls IV: Oblivion Remastered|87734\nTurok 3: Shadow of Oblivion Remastered|86379\n";
        public Func<HttpResponseMessage>? Post { get; set; }
        public List<List<(string Name, string? FileName, string? Value)>> Posts { get; } = [];
        public RecordingHttpHandler Handler { get; }

        public FakeSite() => Handler = new RecordingHttpHandler(Respond);

        private HttpResponseMessage Respond(HttpRequestMessage req)
        {
            Assert.Equal("mock.moddb.test", req.RequestUri!.Host);
            return (req.Method.Method, req.RequestUri.AbsolutePath) switch
            {
                ("GET", "/") => Html(Home),
                ("GET", "/members/testmember/mods") => Html(MemberMods),
                ("GET", "/mods/add") => Html(Fixture("mods-add.html")),
                ("GET", "/html/scripts/autocomplete.php") => Html(GameSearch),
                ("POST", "/mods/add/") => Record(req),
                ("GET", "/mods/obmp-oblivion-remastered-multiplayer") => Html(
                    "<html><body><div id=\"searchbox\"><span class=\"member\"><a href=\"/members/testmember\">TestMember</a></span></div>" +
                    "<p>is currently awaiting authorisation, which can take a couple of days while a member of staff reviews it</p></body></html>"),
                _ => throw new InvalidOperationException($"Unexpected request {req.Method} {req.RequestUri}")
            };
        }

        private HttpResponseMessage Record(HttpRequestMessage req)
        {
            var parts = new List<(string, string?, string?)>();
            foreach (var part in (MultipartFormDataContent)req.Content!)
            {
                var cd = part.Headers.ContentDisposition!;
                var file = cd.FileName?.Trim('"');
                parts.Add((cd.Name!.Trim('"'), file, file is null ? part.ReadAsStringAsync().GetAwaiter().GetResult() : null));
            }

            Posts.Add(parts);
            if (Post is not null)
            {
                return Post();
            }

            var r = new HttpResponseMessage(HttpStatusCode.Found);
            r.Headers.Location = new Uri("/mods/obmp-oblivion-remastered-multiplayer", UriKind.Relative);
            return r;
        }
    }

    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ModDb", name));

    private static HttpResponseMessage Html(string html, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(html, Encoding.UTF8, "text/html") };

    private static ModDbAdapter Adapter(RecordingHttpHandler handler, string? cookie = "test-freeman-cookie") =>
        new(new HttpClient(handler), new ReleaseStager(),
            new ModDbOptions { BaseUrl = Base, MinRequestInterval = TimeSpan.Zero },
            new CredentialResolver(new Dictionary<string, string?> { [ModDbOptions.SessionCookieEnvVar] = cookie }),
            new HttpClient(handler));

    private string Image(string name)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, [0xFF, 0xD8, 0xFF, 1, 2, 3]);
        return path;
    }

    private JsonElement Args(Action<Dictionary<string, object?>>? change = null)
    {
        var md = Path.Combine(_dir, "description.md");
        File.WriteAllText(md, "## What it is\n\nCommunity multiplayer for **Oblivion Remastered**.\n\n<script>alert(1)</script>");
        var args = new Dictionary<string, object?>
        {
            ["name"] = "OBMP - Oblivion Remastered Multiplayer",
            ["summary"] = "OB:MP is community multiplayer for The Elder Scrolls IV: Oblivion Remastered. Join community servers or host your own.",
            ["game"] = "The Elder Scrolls IV: Oblivion Remastered",
            ["genre"] = "Role Playing",
            ["theme"] = "fantasy",
            ["players"] = "Multiplayer & Co-op",
            ["release"] = "early_access",
            ["release_date"] = "2026-10-15",
            ["homepage"] = "https://obmp.readym.io/",
            ["tags"] = "multiplayer, coop, roleplay",
            ["description_path"] = md,
            ["logo_path"] = Image("logo.jpg"),
            ["icon_path"] = Image("icon.png")
        };
        change?.Invoke(args);
        return JsonSerializer.SerializeToElement(args);
    }

    private static string? Value(List<(string Name, string? FileName, string? Value)> parts, string name) =>
        parts.Where(p => p.Name == name && p.FileName is null).Select(p => p.Value).FirstOrDefault();

    [Fact]
    public async Task CreateMod_DryRun_ResolvesEverythingAndPostsNothing()
    {
        var site = new FakeSite();
        var res = await Adapter(site.Handler).ExecuteActionAsync("create_mod_page", Args(), dryRun: true);

        Assert.True(res.Success, res.Summary);
        Assert.True(res.DryRun);
        Assert.Empty(site.Posts);
        var data = res.Data!.Value;
        Assert.Equal("87734", data.GetProperty("game").GetProperty("id").GetString());
        Assert.Equal("Elder Scrolls IV: Oblivion Remastered", data.GetProperty("game").GetProperty("name").GetString());
        Assert.Equal("Role Playing", data.GetProperty("genre").GetString());
        Assert.Equal("Fantasy", data.GetProperty("theme").GetString());
        Assert.Equal("Multiplayer & Co-op", data.GetProperty("players").GetString());
        Assert.Equal("ReadyCode", data.GetProperty("developer").GetString());
        Assert.Contains("staff approval", res.Summary);
    }

    [Fact]
    public async Task CreateMod_Live_PostsTheFormWithGameIdImagesAndSafeHtml()
    {
        var site = new FakeSite();
        var res = await Adapter(site.Handler).ExecuteActionAsync("create_mod_page", Args(), dryRun: false);

        Assert.True(res.Success, res.Summary);
        var parts = Assert.Single(site.Posts);
        Assert.Equal("0123456789abcdef0123456789abcdef", Value(parts, "formhash"));
        Assert.Equal("87734", Value(parts, "game"));
        Assert.Equal("Elder Scrolls IV: Oblivion Remastered", Value(parts, "gamenamer"));
        Assert.Equal("11", Value(parts, "genre"));
        Assert.Equal("4", Value(parts, "theme"));
        Assert.Equal("6", Value(parts, "players"));
        Assert.Equal("42659", Value(parts, "developer"));
        Assert.Equal("50", Value(parts, "tbd"));
        Assert.Equal("2026", Value(parts, "year"));
        Assert.Equal("10", Value(parts, "month"));
        Assert.Equal("15", Value(parts, "day"));
        Assert.Equal("Save mod", Value(parts, "mods"));
        Assert.DoesNotContain(parts, p => p.Name == "rtx");
        Assert.Contains(parts, p => p.Name == "logo" && p.FileName == "logo.jpg");
        Assert.Contains(parts, p => p.Name == "icon" && p.FileName == "icon.png");
        Assert.DoesNotContain(parts, p => p.Name == "header");
        var description = Value(parts, "description")!;
        Assert.Contains("<strong>Oblivion Remastered</strong>", description);
        Assert.DoesNotContain("<script", description);
        Assert.Equal("obmp-oblivion-remastered-multiplayer", res.Data!.Value.GetProperty("mod_slug").GetString());
        Assert.Contains(res.Warnings, w => w.Contains("awaiting authorisation", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CreateMod_Tbd_SendsNoDateFields()
    {
        var site = new FakeSite();
        var res = await Adapter(site.Handler).ExecuteActionAsync(
            "create_mod_page", Args(a => { a["release"] = "tbd"; a.Remove("release_date"); }), dryRun: false);

        Assert.True(res.Success, res.Summary);
        var parts = Assert.Single(site.Posts);
        Assert.Equal("99", Value(parts, "tbd"));
        Assert.DoesNotContain(parts, p => p.Name is "year" or "month" or "day");
    }

    [Fact]
    public async Task CreateMod_ExistingModWithSameName_RefusesBeforePosting()
    {
        var site = new FakeSite
        {
            MemberMods = NoMods + """<a href="/mods/obmp-oblivion-remastered-multiplayer">OBMP - Oblivion Remastered Multiplayer</a>"""
        };
        var res = await Adapter(site.Handler).ExecuteActionAsync("create_mod_page", Args(), dryRun: true);

        Assert.False(res.Success);
        Assert.Contains("already have a ModDB mod named", res.Summary);
        Assert.Contains("update_mod_page", res.Summary);
        Assert.Empty(site.Posts);
    }

    [Fact]
    public async Task CreateMod_AmbiguousGame_ListsCandidates()
    {
        var site = new FakeSite();
        var res = await Adapter(site.Handler).ExecuteActionAsync(
            "create_mod_page", Args(a => a["game"] = "Oblivion Remastered"), dryRun: true);

        Assert.False(res.Success);
        Assert.Contains("87734", res.Summary);
        Assert.Contains("86379", res.Summary);
    }

    [Fact]
    public async Task CreateMod_UnknownOptionAndMissingLogo_AreReportedTogether()
    {
        var site = new FakeSite();
        var res = await Adapter(site.Handler).ExecuteActionAsync(
            "create_mod_page",
            Args(a => { a["genre"] = "Space Opera"; a["logo_path"] = Path.Combine(_dir, "missing.jpg"); }),
            dryRun: true);

        Assert.False(res.Success);
        Assert.Contains("'Space Opera' is not a ModDB genre", res.Summary);
        Assert.Contains("Role Playing", res.Summary);
        Assert.Contains("missing.jpg", res.Summary);
        Assert.Empty(site.Posts);
    }

    [Fact]
    public async Task CreateMod_EarlyAccessWithoutDate_Fails()
    {
        var site = new FakeSite();
        var res = await Adapter(site.Handler).ExecuteActionAsync(
            "create_mod_page", Args(a => a.Remove("release_date")), dryRun: true);

        Assert.False(res.Success);
        Assert.Contains("release_date", res.Summary);
    }

    [Fact]
    public async Task CreateMod_Refused_SaysNothingWasCreated()
    {
        var site = new FakeSite
        {
            Post = () => Html(Fixture("post-error.html").Replace("downloadsform", "modsform", StringComparison.Ordinal))
        };
        var res = await Adapter(site.Handler).ExecuteActionAsync("create_mod_page", Args(), dryRun: false);

        Assert.False(res.Success);
        Assert.Contains("No mod page was created", res.Summary);
    }

    [Fact]
    public async Task CreateMod_UnrecognizedAnswer_AsksToCheckMyModsFirst()
    {
        var site = new FakeSite { Post = () => Html("<html><body>Something else</body></html>") };
        var res = await Adapter(site.Handler).ExecuteActionAsync("create_mod_page", Args(), dryRun: false);

        Assert.False(res.Success);
        Assert.Contains("may or may not have been created", res.Summary);
        Assert.Contains($"{Base}/members/testmember/mods", res.Summary);
        Assert.Contains("before running again", res.Summary);
    }

    [Fact]
    public async Task CreateMod_NoCookie_FailsWithoutHttp()
    {
        var handler = new RecordingHttpHandler(_ => throw new InvalidOperationException("No HTTP expected"));
        var res = await Adapter(handler, cookie: null).ExecuteActionAsync("create_mod_page", Args(), dryRun: true);

        Assert.False(res.Success);
        Assert.Contains("MODDB_FREEMAN_COOKIE", res.Summary);
        Assert.Empty(handler.Calls);
    }
}
