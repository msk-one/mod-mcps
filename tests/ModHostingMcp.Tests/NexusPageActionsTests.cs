using System.Net;
using System.Text;
using System.Text.Json;
using ModHostingMcp.Adapters.NexusMods;
using ModHostingMcp.Core.Services;
using Xunit;

namespace ModHostingMcp.Tests;

public sealed class NexusPageActionsTests
{
    private const string ModUrl = "https://mock.nexusmods.test/v3/games/skyrimspecialedition/mods/51234";
    private const string PatchUrl = "https://mock.nexusmods.test/v3/mods/3258591600051234";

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
            id = "3258591600051234",
            game_scoped_id = "51234",
            name = "Riverwood Market Stalls",
            version = "1.2.0",
            status = "published",
            description = storedDescription,
            primary_image = new { url = "https://img.test/primary.jpg" },
            gallery_images = new[] { new { id = "44940", title = "Stalls in Riverwood", url = "https://img.test/44940.png" } }
        }
    });

    private const string GraphQlUrl = "https://mock.nexusmods.test/v2/graphql";

    private static HttpResponseMessage Json(string json)
        => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage SummaryJson(string summary)
        => Json(JsonSerializer.Serialize(new { data = new { legacyModsByDomain = new { nodes = new[] { new { summary } } } } }));

    private static bool IsGraphQl(HttpRequestMessage req) => req.RequestUri!.ToString() == GraphQlUrl;

    // The page fingerprint: raw stored description and summary.
    private static string Fingerprint(string storedDescription, string summary)
        => NexusBbCode.Sha256Hex(storedDescription + "\u0000" + summary);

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
    public void RenderEquivalent_IgnoresBreaksBetweenListItems()
    {
        Assert.True(NexusBbCode.RenderEquivalent("[list]\n[*]a[/*]\n[*]b[/*]\n[/list]", "[list][*]a[/*][*]b[/*][/list]"));
        Assert.True(NexusBbCode.RenderEquivalent("[list=1]\n[*]a\n[*]b\n[/list]", "[list=1][*]a[*]b[/list]"));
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
            Assert.False(req.Headers.Contains("apikey"));
            if (IsGraphQl(req)) return SummaryJson("Short summary");
            Assert.Equal(ModUrl, req.RequestUri!.ToString());
            return Json(ModJson(ToStored("Hello &\nworld")));
        });

        var output = Path.Combine(Path.GetTempPath(), $"modmcp-desc-{Guid.NewGuid():N}.bbcode");
        try
        {
            var res = await Adapter(handler, apiKey: null).ExecuteActionAsync("get_mod_page",
                Params(new { game_domain = "skyrimspecialedition", mod_id = "51234", output_path = output }), dryRun: true);

            Assert.True(res.Success);
            Assert.Equal("Hello &\nworld", await File.ReadAllTextAsync(output));
            var data = res.Data!.Value;
            Assert.Equal("3258591600051234", data.GetProperty("mod_id").GetString());
            Assert.Equal("https://img.test/44940.png", data.GetProperty("gallery_images")[0].GetProperty("url").GetString());
            Assert.Equal("Short summary", data.GetProperty("summary").GetString());
            Assert.Equal(Fingerprint(ToStored("Hello &\nworld"), "Short summary"), data.GetProperty("live_sha256").GetString());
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
            if (IsGraphQl(req)) return SummaryJson("Old summary");
            Assert.Equal(HttpMethod.Get, req.Method);
            return Json(ModJson(ToStored("Old text")));
        });

        var res = await Adapter(handler).ExecuteActionAsync("update_mod_description",
            Params(new { game_domain = "skyrimspecialedition", mod_id = "51234", description = "New text" }), dryRun: true);

        Assert.True(res.Success);
        Assert.True(res.DryRun);
        Assert.Equal(2, handler.Calls.Count);
        Assert.DoesNotContain(handler.Calls, c => c.Method.Method == "PATCH");
        Assert.Contains("expected_live_sha256=" + Fingerprint(ToStored("Old text"), "Old summary"), res.Summary);
    }

    [Fact]
    public async Task UpdateDescription_Live_RequiresExpectedSha()
    {
        var handler = new RecordingHttpHandler(_ => throw new InvalidOperationException("No HTTP call expected."));
        await Assert.ThrowsAsync<ArgumentException>(() => Adapter(handler).ExecuteActionAsync("update_mod_description",
            Params(new { game_domain = "skyrimspecialedition", mod_id = "51234", description = "New text" }), dryRun: false));
        Assert.Empty(handler.Calls);
    }

    [Fact]
    public async Task UpdateDescription_Live_RefusesWhenPageChangedSinceDryRun()
    {
        var handler = new RecordingHttpHandler(req =>
        {
            if (IsGraphQl(req)) return SummaryJson("Old summary");
            Assert.Equal(HttpMethod.Get, req.Method);
            return Json(ModJson(ToStored("Edited on the website")));
        });

        var res = await Adapter(handler).ExecuteActionAsync("update_mod_description",
            Params(new
            {
                game_domain = "skyrimspecialedition",
                mod_id = "51234",
                description = "New text",
                expected_live_sha256 = Fingerprint(ToStored("Old text"), "Old summary")
            }), dryRun: false);

        Assert.False(res.Success);
        Assert.DoesNotContain(handler.Calls, c => c.Method.Method == "PATCH");
    }

    [Fact]
    public async Task UpdateDescription_Live_RefusesWhenOnlySummaryChangedSinceDryRun()
    {
        var handler = new RecordingHttpHandler(req =>
        {
            if (IsGraphQl(req)) return SummaryJson("Summary edited on the website");
            Assert.Equal(HttpMethod.Get, req.Method);
            return Json(ModJson(ToStored("Old text")));
        });

        var res = await Adapter(handler).ExecuteActionAsync("update_mod_description",
            Params(new
            {
                game_domain = "skyrimspecialedition",
                mod_id = "51234",
                summary = "My new summary",
                expected_live_sha256 = Fingerprint(ToStored("Old text"), "Old summary")
            }), dryRun: false);

        Assert.False(res.Success);
        Assert.DoesNotContain(handler.Calls, c => c.Method.Method == "PATCH");
    }

    [Fact]
    public async Task UpdateDescription_Live_PatchesAndVerifies()
    {
        var stored = ToStored("Old text");
        var expected = Fingerprint(stored, "Old summary");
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
            if (IsGraphQl(req)) return SummaryJson("Old summary");
            return Json(ModJson(stored));
        });

        var res = await Adapter(handler).ExecuteActionAsync("update_mod_description",
            Params(new { game_domain = "skyrimspecialedition", mod_id = "51234", description = "[list]\n[*]New & better[/*]\n[/list]", expected_live_sha256 = expected }),
            dryRun: false);

        Assert.True(res.Success);
        Assert.True(res.Data!.Value.GetProperty("verified").GetBoolean());
        Assert.Empty(res.Warnings);
        Assert.NotNull(patchBody);
        Assert.DoesNotContain("summary", patchBody);
        Assert.Equal(5, handler.Calls.Count);
    }

    [Fact]
    public async Task UpdateDescription_RejectsUnfilledImagePlaceholders()
    {
        var handler = new RecordingHttpHandler(_ => throw new InvalidOperationException("No HTTP call expected."));
        await Assert.ThrowsAsync<ArgumentException>(() => Adapter(handler).ExecuteActionAsync("update_mod_description",
            Params(new { game_domain = "skyrimspecialedition", mod_id = "51234", description = "[img]{{img:hero.png}}[/img]" }), dryRun: true));
    }
}
