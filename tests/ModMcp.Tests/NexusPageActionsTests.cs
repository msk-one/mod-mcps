using System.Net;
using System.Text;
using System.Text.Json;
using ModMcp.Adapters.NexusMods;
using ModMcp.Core.Services;
using Xunit;

namespace ModMcp.Tests;

public sealed class NexusPageActionsTests
{
    private const string ModUrl = "https://mock.nexusmods.test/v3/games/oblivionremastered/mods/5733";
    private const string PatchUrl = "https://mock.nexusmods.test/v3/mods/32585916880485";

    private static NexusModsOptions Options() => new()
    {
        V1BaseUrl = "https://mock.nexusmods.test/v1",
        V2GraphQlUrl = "https://mock.nexusmods.test/v2/graphql",
        V3BaseUrl = "https://mock.nexusmods.test/v3"
    };

    // The editor's storage format: a <br /> after every line break and HTML entities.
    private static string ToStored(string bbcode)
        => bbcode.Replace("&", "&amp;").Replace("\n", "\n<br />");

    private static string ModJson(string storedDescription) => JsonSerializer.Serialize(new
    {
        data = new
        {
            id = "32585916880485",
            game_scoped_id = "5733",
            name = "OBMP",
            version = "1.2.0",
            status = "published",
            description = storedDescription,
            primary_image = new { url = "https://img.test/primary.jpg" },
            gallery_images = new[] { new { id = "44940", title = "Oblivion MMO server UI", url = "https://img.test/44940.png" } }
        }
    });

    private static HttpResponseMessage Json(string json)
        => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static NexusModsAdapter Adapter(RecordingHttpHandler handler, string? apiKey = "test-key-1234")
        => new(
            new HttpClient(handler),
            new CredentialResolver(new Dictionary<string, string?> { ["NEXUSMODS_API_KEY"] = apiKey }),
            new ReleaseStager(),
            Options());

    private static JsonElement Params(object value) => JsonSerializer.SerializeToElement(value);

    [Fact]
    public void FromStored_RemovesEditorMarkup()
    {
        var stored = "[center]Title[/center]\n<br />Tom &amp; Jerry  here";
        Assert.Equal("[center]Title[/center]\nTom & Jerry  here", NexusBbCode.FromStored(stored));
    }

    [Fact]
    public void RenderEquivalent_IgnoresBreaksAroundBlockTagsOnly()
    {
        Assert.True(NexusBbCode.RenderEquivalent("[list]\n[*]a[/*]\n[/list]\nText\n\n\nMore", "[list][*]a[/*][/list]Text\nMore"));
        Assert.False(NexusBbCode.RenderEquivalent("Line one\nLine two", "Line one Line two"));
    }

    [Fact]
    public void Diff_CountsChangedLines()
    {
        var diff = NexusBbCode.Diff("a\nb\nc", "a\nB\nc\nd");
        Assert.False(diff.Equivalent);
        Assert.Equal(1, diff.LinesRemoved);
        Assert.Equal(2, diff.LinesAdded);
        Assert.Contains("- b", diff.Lines);
        Assert.Contains("+ d", diff.Lines);
    }

    [Fact]
    public async Task GetModPage_WorksWithoutKey_AndWritesDescription()
    {
        var handler = new RecordingHttpHandler(req =>
        {
            Assert.Equal(ModUrl, req.RequestUri!.ToString());
            Assert.False(req.Headers.Contains("apikey"));
            return Json(ModJson(ToStored("Hello &\nworld")));
        });

        var output = Path.Combine(Path.GetTempPath(), $"modmcp-desc-{Guid.NewGuid():N}.bbcode");
        try
        {
            var res = await Adapter(handler, apiKey: null).ExecuteActionAsync("get_mod_page",
                Params(new { game_domain = "oblivionremastered", mod_id = "5733", output_path = output }), dryRun: true);

            Assert.True(res.Success);
            Assert.Equal("Hello &\nworld", await File.ReadAllTextAsync(output));
            var data = res.Data!.Value;
            Assert.Equal("32585916880485", data.GetProperty("mod_id").GetString());
            Assert.Equal("https://img.test/44940.png", data.GetProperty("gallery_images")[0].GetProperty("url").GetString());
            Assert.Equal(64, data.GetProperty("live_sha256").GetString()!.Length);
        }
        finally
        {
            File.Delete(output);
        }
    }

    [Fact]
    public async Task UpdateDescription_DryRun_OnlyReads()
    {
        var handler = new RecordingHttpHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            return Json(ModJson(ToStored("Old text")));
        });

        var res = await Adapter(handler).ExecuteActionAsync("update_mod_description",
            Params(new { game_domain = "oblivionremastered", mod_id = "5733", description = "New text" }), dryRun: true);

        Assert.True(res.Success);
        Assert.True(res.DryRun);
        Assert.Single(handler.Calls);
        Assert.Contains("expected_live_sha256=" + NexusBbCode.Sha256Hex(ToStored("Old text")), res.Summary);
    }

    [Fact]
    public async Task UpdateDescription_Live_RequiresExpectedSha()
    {
        var handler = new RecordingHttpHandler(_ => throw new InvalidOperationException("No HTTP call expected."));
        await Assert.ThrowsAsync<ArgumentException>(() => Adapter(handler).ExecuteActionAsync("update_mod_description",
            Params(new { game_domain = "oblivionremastered", mod_id = "5733", description = "New text" }), dryRun: false));
        Assert.Empty(handler.Calls);
    }

    [Fact]
    public async Task UpdateDescription_Live_RefusesWhenPageChangedSinceDryRun()
    {
        var handler = new RecordingHttpHandler(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            return Json(ModJson(ToStored("Edited on the website")));
        });

        var res = await Adapter(handler).ExecuteActionAsync("update_mod_description",
            Params(new
            {
                game_domain = "oblivionremastered",
                mod_id = "5733",
                description = "New text",
                expected_live_sha256 = NexusBbCode.Sha256Hex(ToStored("Old text"))
            }), dryRun: false);

        Assert.False(res.Success);
        Assert.DoesNotContain(handler.Calls, c => c.Method.Method == "PATCH");
    }

    [Fact]
    public async Task UpdateDescription_Live_PatchesAndVerifies()
    {
        var stored = ToStored("Old text");
        var expected = NexusBbCode.Sha256Hex(stored);
        string? patchBody = null;

        var handler = new RecordingHttpHandler((req, body) =>
        {
            if (req.Method.Method == "PATCH")
            {
                Assert.Equal(PatchUrl, req.RequestUri!.ToString());
                Assert.Equal("test-key-1234", req.Headers.GetValues("apikey").Single());
                patchBody = body;
                using var doc = JsonDocument.Parse(body!);
                stored = ToStored(doc.RootElement.GetProperty("description").GetString()!);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            return Json(ModJson(stored));
        });

        var res = await Adapter(handler).ExecuteActionAsync("update_mod_description",
            Params(new { game_domain = "oblivionremastered", mod_id = "5733", description = "[list]\n[*]New & better[/*]\n[/list]", expected_live_sha256 = expected }),
            dryRun: false);

        Assert.True(res.Success);
        Assert.True(res.Data!.Value.GetProperty("verified").GetBoolean());
        Assert.Empty(res.Warnings);
        Assert.NotNull(patchBody);
        Assert.DoesNotContain("summary", patchBody);
        Assert.Equal(3, handler.Calls.Count);
    }

    [Fact]
    public async Task UpdateDescription_RejectsUnfilledImagePlaceholders()
    {
        var handler = new RecordingHttpHandler(_ => throw new InvalidOperationException("No HTTP call expected."));
        await Assert.ThrowsAsync<ArgumentException>(() => Adapter(handler).ExecuteActionAsync("update_mod_description",
            Params(new { game_domain = "oblivionremastered", mod_id = "5733", description = "[img]{{img:hero.png}}[/img]" }), dryRun: true));
    }
}
