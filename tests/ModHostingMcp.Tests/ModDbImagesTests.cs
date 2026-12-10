using System.Net;
using System.Text;
using System.Text.Json;
using ModHostingMcp.Adapters.ModDb;
using ModHostingMcp.Core.Services;
using Xunit;

namespace ModHostingMcp.Tests;

public sealed class ModDbImagesTests : IDisposable
{
    private const string Base = "https://mock.moddb.test";
    private const string Member = """<div id="searchbox"><span class="member"><a href="/members/testmember">TestMember</a></span></div>""";

    private readonly string _dir = Directory.CreateTempSubdirectory("modmcp-moddb-images-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private sealed class FakeSite
    {
        private int _hash;
        public string Gallery { get; set; } = $"<html><body>{Member}</body></html>";
        public Func<int, HttpResponseMessage>? Post { get; set; }
        public List<List<(string Name, string? FileName, string? Value)>> Posts { get; } = [];
        public List<string> FormHashesServed { get; } = [];
        public RecordingHttpHandler Handler { get; }

        public FakeSite() => Handler = new RecordingHttpHandler(Respond);

        private HttpResponseMessage Respond(HttpRequestMessage req)
        {
            Assert.Equal("mock.moddb.test", req.RequestUri!.Host);
            switch (req.Method.Method, req.RequestUri.AbsolutePath)
            {
                case ("GET", "/"):
                    return Html($"<html><body>{Member}</body></html>");
                case ("GET", "/mods/my-mod/images"):
                    return Html(Gallery);
                case ("GET", "/mods/my-mod/images/add"):
                    var hash = (++_hash).ToString("x32");
                    FormHashesServed.Add(hash);
                    return Html(Fixture("images-add.html").Replace("0123456789abcdef0123456789abcdef", hash, StringComparison.Ordinal));
                case ("POST", "/mods/my-mod/images/add/"):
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
                        return Post(Posts.Count);
                    }

                    var r = new HttpResponseMessage(HttpStatusCode.Found);
                    r.Headers.Location = new Uri($"/mods/my-mod/images/shot-{Posts.Count}", UriKind.Relative);
                    return r;
                case ("GET", var p) when p.StartsWith("/mods/my-mod/images/shot-", StringComparison.Ordinal):
                    return Html($"<html><body>{Member}<div class=\"image\">ok</div></body></html>");
                default:
                    throw new InvalidOperationException($"Unexpected request {req.Method} {req.RequestUri}");
            }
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

    private JsonElement Args(params (string File, string Title)[] images) => JsonSerializer.SerializeToElement(new
    {
        mod_slug = "my-mod",
        tags = "multiplayer",
        images = images.Select(i => new { path = Image(i.File), title = i.Title, description = $"About {i.Title}." }).ToArray()
    });

    private static string? Value(List<(string Name, string? FileName, string? Value)> parts, string name) =>
        parts.Where(p => p.Name == name && p.FileName is null).Select(p => p.Value).FirstOrDefault();

    [Fact]
    public async Task AddImages_DryRun_ListsImagesAndPostsNothing()
    {
        var site = new FakeSite();
        var res = await Adapter(site.Handler).ExecuteActionAsync("add_images", Args(("a.jpg", "Bridge"), ("b.png", "Portal")), dryRun: true);

        Assert.True(res.Success, res.Summary);
        Assert.Empty(site.Posts);
        Assert.Equal(2, res.Data!.Value.GetProperty("images").GetArrayLength());
    }

    [Fact]
    public async Task AddImages_Live_PostsOneImagePerFormLoadWithItsOwnTitle()
    {
        var site = new FakeSite();
        var res = await Adapter(site.Handler).ExecuteActionAsync("add_images", Args(("a.jpg", "Bridge"), ("b.png", "Portal")), dryRun: false);

        Assert.True(res.Success, res.Summary);
        Assert.Equal(2, site.Posts.Count);
        Assert.Equal("Bridge", Value(site.Posts[0], "name"));
        Assert.Equal("About Bridge.", Value(site.Posts[0], "summary"));
        Assert.Equal("multiplayer", Value(site.Posts[0], "tags"));
        Assert.Equal("Save media", Value(site.Posts[0], "media"));
        Assert.Contains(site.Posts[0], p => p.Name == "filedata[]" && p.FileName == "a.jpg");
        Assert.Equal("Portal", Value(site.Posts[1], "name"));
        Assert.Contains(site.Posts[1], p => p.Name == "filedata[]" && p.FileName == "b.png");
        Assert.Equal(site.FormHashesServed[0], Value(site.Posts[0], "formhash"));
        Assert.Equal(site.FormHashesServed[1], Value(site.Posts[1], "formhash"));
    }

    [Fact]
    public async Task AddImages_SkipsTitlesTheGalleryAlreadyHas()
    {
        var site = new FakeSite
        {
            Gallery = $"<html><body>{Member}<a href=\"/mods/my-mod/images/bridge#imagebox\" title=\"Bridge\"><img alt=\"View media\"></a></body></html>"
        };
        var res = await Adapter(site.Handler).ExecuteActionAsync("add_images", Args(("a.jpg", "Bridge"), ("b.png", "Portal")), dryRun: false);

        Assert.True(res.Success, res.Summary);
        var post = Assert.Single(site.Posts);
        Assert.Equal("Portal", Value(post, "name"));
        Assert.Contains(res.Warnings, w => w.Contains("Skipped 'Bridge'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AddImages_WrongFileType_FailsBeforePosting()
    {
        var site = new FakeSite();
        var res = await Adapter(site.Handler).ExecuteActionAsync("add_images", Args(("a.webp", "Bridge")), dryRun: true);

        Assert.False(res.Success);
        Assert.Contains("file type", res.Summary);
        Assert.Empty(site.Posts);
    }

    [Fact]
    public async Task AddImages_UnclearAnswer_StopsAndNamesWhatWasAdded()
    {
        var site = new FakeSite { Post = n => n == 1 ? Html($"<html><body>{Member}ok</body></html>") : Html("<html><body>odd</body></html>") };
        var res = await Adapter(site.Handler).ExecuteActionAsync(
            "add_images", Args(("a.jpg", "Bridge"), ("b.png", "Portal"), ("c.png", "Tavern")), dryRun: false);

        Assert.False(res.Success);
        Assert.Equal(2, site.Posts.Count);
        Assert.Contains("may or may not have been added", res.Summary);
        Assert.Contains("Added before it: Bridge", res.Summary);
        Assert.Contains($"{Base}/mods/my-mod/images", res.Summary);
    }

    [Fact]
    public async Task AddImages_NoCookie_FailsWithoutHttp()
    {
        var handler = new RecordingHttpHandler(_ => throw new InvalidOperationException("No HTTP expected"));
        var res = await Adapter(handler, cookie: null).ExecuteActionAsync("add_images", Args(("a.jpg", "Bridge")), dryRun: true);

        Assert.False(res.Success);
        Assert.Contains("MODDB_FREEMAN_COOKIE", res.Summary);
        Assert.Empty(handler.Calls);
    }
}
