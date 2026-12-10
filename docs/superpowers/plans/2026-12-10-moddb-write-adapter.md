# ModDB Write Adapter Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Publish to ModDB directly from ModHosting MCP: upload a new file per release, update the mod page description, and post changelogs as news, all through ModDB's own web forms with the user's signed-in session.

**Architecture:** ModDB has no write API, so the adapter does what the browser does. It loads a form page, reads its `formhash` and current values, uploads the archive to ModDB's upload host (or hands it a URL to fetch), then posts the form back. A `ModDbSession` owns the session cookie, the request pacing and the Cloudflare check; a `ModDbForm` parser turns form HTML into fields; the adapter's write actions build on both. Every write is a dry run by default, and edits to existing pages need the fingerprint from the dry run, like the Nexus page tools.

**Tech Stack:** .NET 10, HtmlAgilityPack 1.13.1 (already used by the ModDB adapter), Markdig (new, for Markdown to HTML), xUnit with `RecordingHttpHandler`.

**Spec:** this document's Findings section. It records what was read from ModDB's live forms on 2026-12-08, signed in as the owner of a mod. There is no separate spec file.

## Findings (the spec)

**Session.** Signing in by any method (password, Steam, Google, Twitter, Facebook) leaves a `freeman` cookie on `www.moddb.com`, and that cookie is the whole session. A signed-in page has `#searchbox span.member a[href="/members/<nameid>"]`. Without a session, an add or edit page returns HTTP 200 with the text "You do not have permission to add the requested downloads content" and no form.

**Form pages.** Each GET of a form page issues a new 32-hex `formhash` in `<input type="hidden" name="formhash">`. The upload and the form post must use the hash from the same page load.

| Form | Page | `form name` | Fields (`!` = required, `[n]` = max length) |
|---|---|---|---|
| New file | `/mods/{slug}/downloads/add` | `downloadsform` | `formhash`, `legacy`=0, `platformstemp`=1, `filedata` (file), `logo` (file!), `datechoose` (0 = release now, 1 = at `datebuild`), `datebuild`[23], `category`!, `tags`[400], `name`![80], `summary`!, `description`, `links[]` (platforms, multi), `links[]` (linked mod, multi), submit `downloads` |
| Edit file | `/mods/{slug}/downloads/{file}/edit` | `downloadsform` | As above minus `datechoose` and `datebuild`, plus `nameid`[80] (the file's URL slug) |
| Edit mod | `/mods/{slug}/edit` | `modsform` | `formhash`, `icon`, `logo`, `header` (files), `tbd`, `year`, `month`, `day`, `genre`, `theme`, `players`, `game`, `gamenamer`[50], `developer`, `developernamer`[50], `homepage`[150], `tags`[400], `nameid`[80], `name`![80], `summary`!, `description`, `admin[articles]`, `admin[media]`, `admin[downloads]` (checkboxes), submit `mods` |
| News article | `/mods/{slug}/articles/add` | `articlesform` | `formhash`, `platformstemp`=1, `logo` (file!), `type` (1 = News), `subtype`, `meta`, `datechoose` (0 = release everywhere), `datebuild`[23], `tags`[400], `name`![100], `summary`!, `description`!, `links[]` (platforms), `links[]` (linked mod), submit `articles` |

Length limits come from inline scripts: `$("#downloadssummary").formCounter(1000, 50, "")` and `$("#modssummary").formCounter(1000, 50, "")` mean 50 to 1,000 characters; `$("#articlessummary").formCounter(500, 50, "")` means 50 to 500. File limits come from `$("#downloadsfiledata").validateFile(52428800, "zip|rar|7z|exe|...")` (size in KB, so 50 GB) and `$("#downloadslogo").validateFile(8192, "gif|jpg|jpeg|png")` (8 MB). ModDB's script refuses local files over 30,000,000,000 bytes and asks for a URL instead.

File categories on the add form: 2 Full Version, 3 Demo, 4 Patch, 5 Server, 24 Other, and more (read them from the form).

**Upload.** The add and edit pages call `$("#downloadsfiledata").handleUpload({uploadUrl: "https://upload.moddb.com/downloads/ajax/upload/{formhash}", ...})`.
- Local file: one multipart POST to `uploadUrl` with the file in field `filedata`. No chunking.
- From a URL: POST `wget=t&filedataWget=<url>` (form-urlencoded) to `uploadUrl`. The URL is encoded with JavaScript `escape()`, then every `+` is replaced with `PLUS`. Direct links, Dropbox and Google Drive links work; links to web pages and redirects fail. The JSON answer is `{"success": true, "wget": {"name", "size_bytes", "pid", "date", "hash"}}`, or `success` false with `wget.output` holding the error. Then poll `https://upload.moddb.com/html/scripts/uploadprogress.php?temp=&name=<escape(name)>&size_bytes=..&pid=..&date=..&hash=..` until the JSON has `done`. `cancel_upload` equal to 9 means still waiting (the page gives up after 10 of those); any other truthy `cancel_upload` means the upload failed.
- In both cases the form post then carries `filedataUp=<file name>` and no `filedata` part.
- The browser sends no cookies to `upload.moddb.com` (plain cross-origin XHR). The `formhash` in the URL is the authorization.

**Descriptions are HTML**, edited in TinyMCE with this allowlist: `p`, `a[name|href|target|title|rel|class|style]`, `span`, `div`, `video`, `source`, `iframe`, `object`, `param`, `code`, `pre`, `embed`, `img[src|alt|title|width|height|class|align|style]`, `br`, `acronym`, `strong` (h1, h4, h5 and h6 become `strong`), `h2`, `h3`, `em`, `del`, `u`, `blockquote`, `ol`, `ul`, `li`, `sub`, `sup`, `center`, `hr`.

**Result of a post** (from ClementJ18/moddb PR #70 and the library's `raise_for_status`): a successful file post returns a page with `a#downloadmirrorstoggle`. A failed post returns the form again with `div.tooltip.errortooltip`, which holds a `ul` of `li` messages or a single `p`. New content can show "is currently awaiting authorisation" while ModDB staff review it.

**Pacing.** The ClementJ18/moddb library allows 5 requests a second and 40 per 5 minutes. This plan uses at most 1 request a second and the same 40 per 5 minutes on `www.moddb.com`.

**Cloudflare.** Plain `curl` gets 403 from `www.moddb.com`, while the adapter's .NET `HttpClient` currently gets through. The adapter must not disguise itself to pass a challenge. If a challenge comes back, it stops with an error.

## Global Constraints

- Session cookie env var: `MODDB_FREEMAN_COOKIE`, read through `ICredentialResolver`. Any output that mentions it uses `ICredentialResolver.Mask`, and it is never logged or written to a staging kit.
- The cookie goes only to `www.moddb.com` (the configured `BaseUrl` host). Requests to `upload.moddb.com` carry no cookie.
- The user agent stays `ModDbOptions.UserAgent`. The adapter does not impersonate a browser, at the HTTP or the TLS level, and does not solve CAPTCHAs.
- Msk confirmed that ModDB's operator approved automated add and edit actions. `EnsureRobotsAllowed` today only blocks `/downloads/start/`, and it stays as is; do not add `/add/` or `/edit/` blocks.
- Every write defaults to `dry_run=true`. A dry run may GET form pages but makes no POST.
- Each release is a new file entry with the version in its name. Replacing a file in place is out of scope.
- Preview image: `PreviewImagePath` on the request, else `previewImage` from the manifest's `targets.moddb`, else the dry run fails with a message naming both.
- Upload: `ArchiveUrl` when given (ModDB fetches it), else the local `ArchivePath`.
- Without `MODDB_FREEMAN_COOKIE`, the old staged-kit behavior stays, with a warning that says how to set the cookie.
- No em dashes or en dashes in any user-facing string, README text or commit message. No Claude attribution lines in commits.

## Review Focus

1. **Expired cookie.** A form page with no `form[name=downloadsform]` and the "You do not have permission" text should stop the run with "ModDB session expired or not signed in; sign in again and update MODDB_FREEMAN_COOKIE", before any upload. Test in Task 6.
2. **Stale `formhash`.** If the form post fails after an upload, a second run must GET a fresh form and upload again, never reuse the earlier hash. Test in Task 6.
3. **Edit round trip.** Posting the edit-mod form must send back every current value it did not change: selected options of every `select`, every `links[]` entry, checked checkboxes only, and empty file inputs. A dropped value silently wipes a field on the live page. Test in Task 7.
4. **Unsafe Markdown.** A changelog with raw `<script>` or `<style>` must not reach ModDB as markup; it is escaped as text. Test in Task 3.
5. **URL upload of a web page.** `success: false` from the upload host should surface `wget.output` and ModDB's own hint (links to web pages and redirects do not work), not a generic error. Test in Task 4.

---

## File Structure

New, in `src/ModHostingMcp.Adapters.ModDb/`:
- `ModDbSession.cs`: cookie header, signed-in check, pacing, Cloudflare check, GET and multipart POST helpers.
- `ModDbForm.cs`: form model, parser, limits from inline scripts, fingerprint, post-result parser.
- `ModDbUploadClient.cs`: local and URL uploads to the upload host.
- `ModDbHtml.cs`: Markdown to ModDB-safe HTML.
- `ModDbAdapter.Write.cs`: partial class with the three write flows.

Changed:
- `ModDbAdapter.cs`: becomes `partial`; constructor takes `ICredentialResolver`; capabilities; `ValidateAuthAsync`; `PublishReleaseAsync` and `UpdateChangelogAsync` route to the live path when signed in.
- `ModDbOptions.cs`: env var name and pacing values.
- `ModHostingMcp.Adapters.ModDb.csproj`: add Markdig.
- `src/ModHostingMcp.Core/Models/OperationResults.cs`: `ArchiveUrl`, `PreviewImagePath` on requests.
- `src/ModHostingMcp.Core/Models/ModManifest.cs`: `previewImage` on the site target, `url` on the artifact.
- `src/ModHostingMcp.Server/ServerBootstrap.cs`, `src/ModHostingMcp.Server/Tools/ModHostingTools.cs`: pass the resolver; new tool parameters.
- `README.md`: ModDB setup and what each action does.

Tests, in `tests/ModHostingMcp.Tests/`: `ModDbSessionTests.cs`, `ModDbFormTests.cs`, `ModDbHtmlTests.cs`, `ModDbUploadClientTests.cs`, `ModDbWriteTests.cs`, plus HTML fixtures in `tests/ModHostingMcp.Tests/Fixtures/ModDb/` built by hand from the field table above (no live page dumps, so no real hashes or member names get committed).

---

### Task 1: Session

**Files:**
- Create: `src/ModHostingMcp.Adapters.ModDb/ModDbSession.cs`
- Modify: `src/ModHostingMcp.Adapters.ModDb/ModDbOptions.cs`, `src/ModHostingMcp.Adapters.ModDb/ModDbAdapter.cs` (constructor, `ValidateAuthAsync`), `src/ModHostingMcp.Server/ServerBootstrap.cs:43-46`
- Test: `tests/ModHostingMcp.Tests/ModDbSessionTests.cs`

**Interfaces:**
- Produces:
  - `ModDbOptions.SessionCookieEnvVar = "MODDB_FREEMAN_COOKIE"`, `TimeSpan MinRequestInterval = 1 s`, `int WindowRequestLimit = 40`, `TimeSpan Window = 5 min`.
  - `sealed class ModDbSession(HttpClient http, ModDbOptions options, string freemanCookie, TimeProvider? time = null)`
  - `Task<string?> GetSignedInMemberAsync(CancellationToken ct)`: GET `{BaseUrl}/`, returns the `nameid` from `#searchbox span.member a`, or null.
  - `Task<ModDbPage> GetAsync(string url, CancellationToken ct)` where `record ModDbPage(Uri FinalUrl, HttpStatusCode Status, string Html)`.
  - `Task<ModDbPage> PostMultipartAsync(string url, MultipartFormDataContent content, CancellationToken ct)`
  - Both throw `ModDbChallengeException : InvalidOperationException` when `ModDbHtmlParser.LooksLikeAntiBotChallenge` is true, with the existing "does not bypass CAPTCHA" wording.
  - `ModDbAdapter(HttpClient http, ReleaseStager stager, ModDbOptions? options = null, ICredentialResolver? credentials = null)`; null resolver means `new CredentialResolver()`.

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public async Task Session_SendsFreemanCookieOnlyToBaseHost()
// GET https://mock.moddb.test/x and POST https://upload.mock.test/y through one session.
// Assert the first request has header Cookie "freeman=abc123", the second has no Cookie header.

[Fact] public async Task Session_ReadsSignedInMember()
// Home page HTML with <div id="searchbox"><span class="member"><a href="/members/readycode">ReadyCode</a></span></div>
Assert.Equal("readycode", await session.GetSignedInMemberAsync(ct));

[Fact] public async Task Session_ThrowsOnChallenge_WithoutRetry()
// 403 with "Just a moment..." body. Assert ModDbChallengeException, message contains "does not bypass CAPTCHA", handler.Calls.Count == 1.

[Fact] public async Task Session_PacesRequests()
// FakeTimeProvider: two GETs back to back; assert the second waits MinRequestInterval.

[Fact] public async Task ValidateAuth_ReportsMemberAndMasksCookie()
// Resolver override MODDB_FREEMAN_COOKIE = "abcdefghijkl". Assert Valid, Identity "readycode", MaskedCredential "abcd...ijkl".
```

- [ ] **Step 2: Run and confirm they fail**

Run: `dotnet test --filter FullyQualifiedName~ModDbSessionTests`
Expected: build error, `ModDbSession` not defined.

- [ ] **Step 3: Implement `ModDbSession`, the options and the constructor change**

Add the cookie per request (`Cookie: freeman=<value>`) only when the request host equals the `BaseUrl` host. Pacing uses `TimeProvider` so the test can fake time. Use `Microsoft.Extensions.TimeProvider.Testing` in the test project if it is not referenced yet. `ValidateAuthAsync` without a cookie keeps today's message plus "Set MODDB_FREEMAN_COOKIE to publish directly."

- [ ] **Step 4: Run the tests**

Run: `dotnet test --filter FullyQualifiedName~ModDb`
Expected: PASS, including the existing `ModDbAdapterTests`.

- [ ] **Step 5: Commit**

```bash
git add src/ModHostingMcp.Adapters.ModDb src/ModHostingMcp.Server/ServerBootstrap.cs tests/ModHostingMcp.Tests/ModDbSessionTests.cs
git commit -m "Add a signed-in ModDB session with pacing and a cookie that stays on www"
```

### Task 2: Form parser and fingerprint

**Files:**
- Create: `src/ModHostingMcp.Adapters.ModDb/ModDbForm.cs`, `tests/ModHostingMcp.Tests/Fixtures/ModDb/downloads-add.html`, `downloads-add-guest.html`, `mods-edit.html`, `articles-add.html`, `post-success.html`, `post-error.html`, `post-error-single.html`
- Modify: `tests/ModHostingMcp.Tests/ModHostingMcp.Tests.csproj` (copy `Fixtures/**` to output)
- Test: `tests/ModHostingMcp.Tests/ModDbFormTests.cs`

**Interfaces:**
- Produces:
  - `sealed record ModDbFormField(string Name, string Kind, IReadOnlyList<string> Values, IReadOnlyList<(string Value, string Text)> Options, int? MaxLength, bool Required)`; `Kind` is one of `hidden`, `text`, `textarea`, `select`, `multiselect`, `checkbox`, `file`, `submit`. `Values` holds selected options, the checked checkbox value, or the text.
  - `sealed record ModDbForm(string Name, Uri Action, string FormHash, IReadOnlyList<ModDbFormField> Fields, Uri? UploadUrl, IReadOnlyDictionary<string, (int Min, int Max)> TextLimits, IReadOnlyDictionary<string, (long MaxKb, IReadOnlyList<string> Extensions)> FileLimits)`
  - `static ModDbForm? ModDbForm.Parse(string html, Uri pageUrl, string formName)`: null when the form is missing.
  - `string ModDbForm.Fingerprint()`: lowercase hex SHA-256 of the sorted lines `name=value` for every non-file, non-submit field except `formhash`, joined with `\n`.
  - `IReadOnlyList<KeyValuePair<string, string>> ModDbForm.RoundTripValues()`: every field's current values in document order, skipping `file` fields and unchecked checkboxes, `links[]` repeated once per selected option.
  - `sealed record ModDbPostOutcome(bool Success, bool AwaitingAuthorisation, IReadOnlyList<string> Errors, Uri FinalUrl)` and `static ModDbPostOutcome ModDbForm.ParsePostResult(ModDbPage page, string formName)`.

- [ ] **Step 1: Write the fixtures and failing tests**

Fixtures are minimal HTML with the exact field names from the Findings table, the inline `formCounter`, `validateFile` and `handleUpload` lines, and placeholder values (`formhash` = `0123456789abcdef0123456789abcdef`). `mods-edit.html` must include a multi-select with two selected `links[]` options, all three `admin[...]` checkboxes with one unchecked, and a `game` select with one selected option.

```csharp
[Fact] public void Parse_AddForm_ReadsHashUploadUrlAndLimits()
Assert.Equal("0123456789abcdef0123456789abcdef", form.FormHash);
Assert.Equal("https://upload.moddb.com/downloads/ajax/upload/0123456789abcdef0123456789abcdef", form.UploadUrl!.ToString());
Assert.Equal((50, 1000), form.TextLimits["summary"]);
Assert.Equal(52428800L, form.FileLimits["filedata"].MaxKb);
Assert.Contains("zip", form.FileLimits["filedata"].Extensions);
Assert.Equal(8192L, form.FileLimits["logo"].MaxKb);

[Fact] public void Parse_GuestPage_ReturnsNull()

[Fact] public void RoundTrip_KeepsEverySelectedOptionAndOnlyCheckedBoxes()
// Expect both selected links[] entries, game's selected value, two admin[...] entries, no file fields.

[Fact] public void Fingerprint_ChangesWhenAnyValueChanges_AndIgnoresFormHash()

[Fact] public void ParsePostResult_Success_Errors_SingleError_Awaiting()
// post-success.html -> Success; post-error.html (ul of two li) -> two Errors; post-error-single.html (p) -> one Error;
// a page containing "is currently awaiting authorisation" -> Success and AwaitingAuthorisation.
```

- [ ] **Step 2: Run and confirm they fail**

Run: `dotnet test --filter FullyQualifiedName~ModDbFormTests`
Expected: build error, `ModDbForm` not defined.

- [ ] **Step 3: Implement `ModDbForm`**

HtmlAgilityPack for the form. Regexes over the raw HTML for the scripts:
`handleUpload\(\{uploadUrl:\s*"([^"]+)"`, `#(\w+)"\)\.formCounter\((\d+),\s*(\d+)` (first number is the max, second the min), `#(\w+)"\)\.validateFile\((\d+),\s*"([^"]*)"\)`. Field ids are the form name minus the trailing `form` plus the field name (`downloadssummary` is `summary` on `downloadsform`), so map script ids back to field names that way. Success for forms other than files: no error tooltip and no `form[name={formName}]` on the returned page.

- [ ] **Step 4: Run the tests**

Run: `dotnet test --filter FullyQualifiedName~ModDbFormTests`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/ModHostingMcp.Adapters.ModDb/ModDbForm.cs tests/ModHostingMcp.Tests
git commit -m "Parse ModDB forms, their limits and post results"
```

### Task 3: Markdown to ModDB HTML

**Files:**
- Create: `src/ModHostingMcp.Adapters.ModDb/ModDbHtml.cs`
- Modify: `src/ModHostingMcp.Adapters.ModDb/ModHostingMcp.Adapters.ModDb.csproj` (add the current stable `Markdig`)
- Test: `tests/ModHostingMcp.Tests/ModDbHtmlTests.cs`

**Interfaces:**
- Produces: `static string ModDbHtml.FromMarkdown(string markdown)` and `static string ModDbHtml.PlainText(string markdown, int maxLength)` (for summaries; collapses whitespace, cuts at a word boundary).

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public void Headings_MapToModDbSet()
// "# A\n## B\n### C\n#### D" -> "<strong>A</strong>", "<h2>B</h2>", "<h3>C</h3>", "<strong>D</strong>"

[Fact] public void Lists_Links_Emphasis_Code_Blockquote_Rule()
// Assert <ul><li>, <ol><li>, <a href="https://example.com">, <strong>, <em>, <code>, <pre>, <blockquote>, <hr />

[Fact] public void RawHtml_IsEscaped()
// "<script>alert(1)</script>" -> output contains "&lt;script&gt;" and no "<script"

[Fact] public void Output_UsesOnlyAllowedTags()
// Parse output with HtmlAgilityPack over a mixed sample; every element name is in the Findings allowlist.

[Fact] public void PlainText_StripsMarkupAndCutsAtWord()
```

- [ ] **Step 2: Run and confirm they fail**

Run: `dotnet test --filter FullyQualifiedName~ModDbHtmlTests`
Expected: build error.

- [ ] **Step 3: Implement with Markdig**

Pipeline with `DisableHtml()` and emphasis extras; render, then rewrite `h1`, `h4`, `h5`, `h6` to `strong` and drop any element outside the allowlist while keeping its text.

- [ ] **Step 4: Run the tests**

Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/ModHostingMcp.Adapters.ModDb tests/ModHostingMcp.Tests/ModDbHtmlTests.cs
git commit -m "Convert Markdown to the HTML subset ModDB keeps"
```

### Task 4: Upload client

**Files:**
- Create: `src/ModHostingMcp.Adapters.ModDb/ModDbUploadClient.cs`
- Test: `tests/ModHostingMcp.Tests/ModDbUploadClientTests.cs`

**Interfaces:**
- Consumes: `ModDbForm.UploadUrl`, `ModDbForm.FileLimits` (Task 2).
- Produces:
  - `sealed class ModDbUploadClient(HttpClient http, ModDbOptions options, TimeProvider? time = null)`
  - `Task<string> UploadLocalAsync(Uri uploadUrl, string path, CancellationToken ct)`: returns the file name for `filedataUp`.
  - `Task<string> UploadFromUrlAsync(Uri uploadUrl, string fileUrl, CancellationToken ct)`: returns `wget.name` once the progress endpoint reports `done`.
  - `static string ModDbUploadClient.JsEscape(string s)`: JavaScript `escape()`; leaves `A-Za-z0-9@*_+-./` as is, `%XX` for other characters up to 0xFF, `%uXXXX` above.
  - `ModDbOptions.UploadPollInterval = 5 s`, `ModDbOptions.UploadTimeout = 60 min`.
  - `ModDbUploadException : InvalidOperationException`.

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public async Task Local_PostsFiledataMultipart_NoCookie()
// Assert POST to uploadUrl, multipart part named "filedata" with the file name, no Cookie header; returns "build-1.3.0.zip".

[Fact] public async Task Local_ErrorJson_Throws()
// Response {"error": true, "text": "Bad file"} -> ModDbUploadException containing "Bad file".

[Fact] public async Task Url_SendsWgetBody_PollsUntilDone()
// Body equals "wget=t&filedataWget=" + JsEscape("https://x.blob.core.windows.net/a+b.zip").Replace("+", "PLUS").
// First poll {"cancel_upload": 9}, second {"done": true}. Assert the poll URL starts with
// "https://upload.moddb.com/html/scripts/uploadprogress.php?temp=&name=" and includes pid and hash; returns wget.name.

[Fact] public async Task Url_Failure_SurfacesOutputAndHint()
// {"success": false, "wget": {"output": "HTTP 200 text/html"}} -> message contains "HTTP 200 text/html"
// and "Links to webpages or redirects will not work".

[Fact] public async Task Url_CancelUpload_OtherThan9_Throws()

[Fact] public async Task Url_TimesOut()
// FakeTimeProvider, never done -> ModDbUploadException after UploadTimeout.

[Fact] public void JsEscape_MatchesBrowser()
// "a b+c/é" -> "a%20b+c/%E9"
```

- [ ] **Step 2: Run and confirm they fail**

Run: `dotnet test --filter FullyQualifiedName~ModDbUploadClientTests`
Expected: build error.

- [ ] **Step 3: Implement**

Stream the local file (`StreamContent`), do not buffer it. The progress URL host is the upload URL's host. Check the file against `FileLimits["filedata"]` before sending; a local file over 30,000,000,000 bytes fails with "Files over 30 GB must be uploaded from a URL; pass archive_url".

- [ ] **Step 4: Run the tests**

Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/ModHostingMcp.Adapters.ModDb/ModDbUploadClient.cs tests/ModHostingMcp.Tests/ModDbUploadClientTests.cs
git commit -m "Upload builds to ModDB from disk or from a URL"
```

### Task 5: Request and manifest fields

**Files:**
- Modify: `src/ModHostingMcp.Core/Models/OperationResults.cs`, `src/ModHostingMcp.Core/Models/ModManifest.cs`, `src/ModHostingMcp.Server/Tools/ModHostingTools.cs` (`publish_release`, `update_changelog`)
- Test: `tests/ModHostingMcp.Tests/CoreTests.cs`

**Interfaces:**
- Produces:
  - `PublishReleaseRequest.ArchiveUrl` (`string?`), `PublishReleaseRequest.PreviewImagePath` (`string?`), `UpdateChangelogRequest.PreviewImagePath` (`string?`).
  - `ModSiteTargetConfig.PreviewImage` (`[JsonPropertyName("previewImage")] string?`), resolved against the manifest's folder like `artifact.path`.
  - `ModArtifactSpec.Url` (`[JsonPropertyName("url")] string?`).
  - Tool parameters `archive_url` and `preview_image_path` on `publish_release`, and `preview_image_path` on `update_changelog`. Explicit parameters win over the manifest.

- [ ] **Step 1: Write the failing test**

```csharp
[Fact] public async Task Manifest_ResolvesModDbPreviewImageAndArtifactUrl()
// Manifest with targets.moddb.previewImage "art/preview.png" and artifact.url "https://example.com/b.zip".
// Assert the resolved preview path is <manifest dir>/art/preview.png and the URL passes through.
```

- [ ] **Step 2: Run and confirm it fails**, then **Step 3: implement**, then **Step 4: run `dotnet test`** (all tests PASS; Nexus ignores the new fields).

- [ ] **Step 5: Commit**

```bash
git add src/ModHostingMcp.Core src/ModHostingMcp.Server tests/ModHostingMcp.Tests/CoreTests.cs
git commit -m "Add archive URL and preview image to release requests and the manifest"
```

### Task 6: Publish a new file

**Files:**
- Create: `src/ModHostingMcp.Adapters.ModDb/ModDbAdapter.Write.cs`
- Modify: `src/ModHostingMcp.Adapters.ModDb/ModDbAdapter.cs` (`partial`, `PublishReleaseAsync`, `Capabilities`)
- Test: `tests/ModHostingMcp.Tests/ModDbWriteTests.cs`

**Interfaces:**
- Consumes: Tasks 1 to 5.
- Produces: `PublishReleaseAsync` with a cookie set returns `Mode = "live_web"` (or `"dry_run"`), `ModFileId` = the new file's slug from the final URL, `WebUrl` = the file page.

Field values the flow sends (from the Findings table):
- `name`: `FileDisplayName`, else `"{mod name} {version}"`, at most 80 characters.
- `summary`: `FileDescription`, else `ModDbHtml.PlainText(ChangelogMarkdown, 1000)`; must fit the form's `TextLimits["summary"]`.
- `description`: `ModDbHtml.FromMarkdown(ChangelogMarkdown)` when there is one, else empty.
- `category`: `main` to 2, `patch` or `update` to 4, `server` to 5, `optional` or `miscellaneous` to 24, a number as is; anything else fails listing the form's options.
- `datechoose` 0. `tags`, `links[]`, `legacy`, `platformstemp`: the form's current values.
- `logo`: the preview image file. `filedataUp`: the uploaded name. Submit field `downloads` with its own value.

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public async Task Publish_DryRun_ReadsFormOnly_ReportsPlannedFields()
// Assert handler saw exactly GET /mods/skyrim-overhaul/downloads/add (plus the members check), no POST.
// PlannedSteps mention the upload host, name "Skyrim Overhaul 1.4.3", category 2.

[Fact] public async Task Publish_DryRun_SummaryTooShort_Fails()

[Fact] public async Task Publish_DryRun_MissingPreviewImage_FailsNamingBothSources()

[Fact] public async Task Publish_Live_LocalFile_UploadsThenPostsForm()
// Order: GET add, POST upload host, POST add form. Form body has filedataUp, no "filedata" part,
// formhash equal to the GET's, logo part named preview.png. Result Success, Mode "live_web".

[Fact] public async Task Publish_Live_ArchiveUrl_UsesWget()

[Fact] public async Task Publish_Live_FormErrors_AreReturnedVerbatim()

[Fact] public async Task Publish_Live_RetryFetchesFreshFormHash()      // Review Focus 2
// First run's form post returns post-error.html; second run must GET the form again and upload to the new hash.

[Fact] public async Task Publish_ExpiredCookie_StopsBeforeUpload()      // Review Focus 1
// GET returns downloads-add-guest.html. Assert the error text from Review Focus 1 and no POST.

[Fact] public async Task Publish_NoCookie_KeepsStagedKit()
```

- [ ] **Step 2: Run and confirm they fail**

Run: `dotnet test --filter FullyQualifiedName~ModDbWriteTests`

- [ ] **Step 3: Implement the flow in `ModDbAdapter.Write.cs`**

Order: signed-in check, GET form, `ModDbForm.Parse` (null means expired session), validate every value against the form's limits and the archive and image against `FileLimits`, then on a live run upload, build `MultipartFormDataContent` from `RoundTripValues()` with the overrides above, post, `ParsePostResult`. Update `Capabilities`: `CanUploadNewFile`, `CanPushFileVersion`, `CanUpdateChangelog`, `CanEditModMetadata` true; `AuthType` "ModDB session cookie (freeman)"; `AuthEnvVar` "MODDB_FREEMAN_COOKIE"; `MarkupFormat` "html"; `Notes` describing the form-based writes.

- [ ] **Step 4: Run the tests**

Run: `dotnet test`
Expected: PASS. The old `PublishRelease_GeneratesValidatedStagedReleaseKit` test still passes because it sets no cookie.

- [ ] **Step 5: Commit**

```bash
git add src/ModHostingMcp.Adapters.ModDb tests/ModHostingMcp.Tests/ModDbWriteTests.cs
git commit -m "Publish new ModDB files through the upload form"
```

### Task 7: Update the mod page

**Files:**
- Modify: `src/ModHostingMcp.Adapters.ModDb/ModDbAdapter.Write.cs`, `src/ModHostingMcp.Adapters.ModDb/ModDbAdapter.cs` (`SiteActions`, `ExecuteActionAsync`)
- Test: `tests/ModHostingMcp.Tests/ModDbWriteTests.cs`

**Interfaces:**
- Produces: site action `update_mod_page` with parameters `mod_slug` (required), `description_path` (Markdown file), `summary` (text), `expected_form_sha256` (required when `dry_run` is false). At least one of `description_path` or `summary` is required. Returns `Data` with `form_sha256` and `changes`, a list of `{ field, before, after }` for each field the run would change. The ModDB project does not reference the Nexus one, so this is a small helper in `ModDbAdapter.Write.cs`, not a reuse of `NexusBbCode.Diff`.

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public async Task UpdatePage_DryRun_ReturnsFingerprintAndDiff()

[Fact] public async Task UpdatePage_Live_RequiresFingerprint()

[Fact] public async Task UpdatePage_Live_StopsWhenPageChanged()
// expected_form_sha256 from an older fixture -> error, no POST.

[Fact] public async Task UpdatePage_Live_RoundTripsEveryOtherField()     // Review Focus 3
// Post body equals RoundTripValues() of mods-edit.html with only description and summary replaced:
// both selected links[], the selected game, exactly two admin[...] entries, no icon/logo/header parts.
```

- [ ] **Step 2: Run and confirm they fail**, **Step 3: implement**, **Step 4: run `dotnet test`** (PASS).

- [ ] **Step 5: Commit**

```bash
git add src/ModHostingMcp.Adapters.ModDb tests/ModHostingMcp.Tests/ModDbWriteTests.cs
git commit -m "Update the ModDB mod page with a fingerprint guard"
```

### Task 8: Post changelogs as news

**Files:**
- Modify: `src/ModHostingMcp.Adapters.ModDb/ModDbAdapter.Write.cs`, `src/ModHostingMcp.Adapters.ModDb/ModDbAdapter.cs` (`UpdateChangelogAsync`)
- Test: `tests/ModHostingMcp.Tests/ModDbWriteTests.cs`

**Interfaces:**
- Produces: `UpdateChangelogAsync` with a cookie posts `articlesform` with `type` 1, `name` `"{mod name} {version}"` (at most 100), `summary` `ModDbHtml.PlainText(ChangelogMarkdown, 500)` (50 to 500), `description` `ModDbHtml.FromMarkdown(ChangelogMarkdown)`, `logo` the preview image, `datechoose` 0, everything else round-tripped. `ResourceId` is the article slug from the final URL.

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public async Task Changelog_DryRun_ValidatesSummaryLength()
[Fact] public async Task Changelog_Live_PostsNewsArticle()
[Fact] public async Task Changelog_Live_AwaitingAuthorisation_IsSuccessWithWarning()
[Fact] public async Task Changelog_UnsafeMarkdown_IsEscaped()        // Review Focus 4, end to end
```

- [ ] **Step 2: Run and confirm they fail**, **Step 3: implement**, **Step 4: run `dotnet test`** (PASS).

- [ ] **Step 5: Commit**

```bash
git add src/ModHostingMcp.Adapters.ModDb tests/ModHostingMcp.Tests/ModDbWriteTests.cs
git commit -m "Post ModDB changelogs as news articles"
```

### Task 9: README and end-to-end check

**Files:**
- Modify: `README.md` (ModDB setup, the actions table, the "no upload API" lines that are no longer true), `tests/ModHostingMcp.Tests/McpEndToEndTests.cs` if it asserts ModDB capability values
- Test: full suite

- [ ] **Step 1: Update the README**

ModDB section: how to get the `freeman` cookie (sign in at moddb.com, copy the cookie from the browser's storage panel), how to store it in Keychain under `MODDB_FREEMAN_COOKIE` the same way as the Nexus key, what `publish_release`, `update_changelog` and `update_mod_page` do on ModDB, that new files and articles need a preview image (`previewImage` in the manifest or `preview_image_path`), and that ModDB staff may review new items before they show. Keep `prepare_release_kit` documented as the no-cookie fallback. Replace the diagram's ModDB box text only if it now says something false ("No upload API: you submit the kit in your browser"); regenerating the SVGs is a separate follow-up.

- [ ] **Step 2: Run the full suite and the doctor check**

Run: `dotnet test` and `dotnet run --project src/ModHostingMcp.Client -- doctor`
Expected: all tests PASS; doctor lists the ModDB actions including `update_mod_page`.

- [ ] **Step 3: Commit**

```bash
git add README.md tests/ModHostingMcp.Tests
git commit -m "Document direct ModDB publishing"
```

### Task 10: First live run (with Msk)

No code. Msk sets `MODDB_FREEMAN_COOKIE` and picks the mod.

- [ ] **Step 1:** `validate_auth` for `moddb` reports the signed-in member.
- [ ] **Step 2:** Dry runs of `publish_release`, `update_changelog` and `update_mod_page` against the chosen mod. Check that the planned fields match the live forms.
- [ ] **Step 3:** Compare the edit form's field list with the browser's. Signed in, open `/mods/{slug}/edit` and run `[...new FormData(document.forms.modsform).keys()]` in the DevTools console. Compare the output with `round_trip_fields` in the `update_mod_page` dry run's `Data`. Two differences are expected: the browser's list also has `icon`, `logo` and `header` (file inputs, which the update does not send, so the images stay), and it has no `mods`, because FormData leaves out the submit button when it is built without a submitter. Any other difference means the parser reads the form differently from the browser; stop and fix that before any live `update_mod_page`.
- [ ] **Step 4:** One live `publish_release` that Msk approves. This is the first real request to `upload.moddb.com` from .NET; if Cloudflare challenges it, stop and plan a browser-driven upload instead.
- [ ] **Step 5:** Open the new file page and confirm name, category, summary, preview image and download.
- [ ] **Step 6:** One live `update_changelog`, as a watched run. For the news form and the edit form, the adapter counts "the form is gone and there is no error tooltip" as success, and nobody has yet seen ModDB's real answer to either post. Whatever the result says, Msk opens `/mods/{slug}/articles` and checks for the new article before anyone runs it again.
- [ ] **Step 7:** One live `update_mod_page` with the `expected_form_sha256` of a fresh dry run, also watched. Msk opens the mod page and checks the changed description or summary, and the fields that were sent back unchanged (tags, homepage, game, links and the admin checkboxes), before any retry. If the result is not a success, check the page first and start again from a new dry run only if nothing changed.
