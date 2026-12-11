<h1 align="center">ModHosting MCP</h1>

<p align="center">
  <b>An MCP server and command-line client for publishing and maintaining game mods on Nexus Mods and ModDB. Other mod sites can be added through one adapter interface.</b>
</p>

<p align="center">
  <a href="LICENSE"><img src="https://img.shields.io/github/license/msk-one/modhosting-mcp?label=License&color=1558BC" alt="License: Apache 2.0"></a>
  <a href="https://dotnet.microsoft.com/download/dotnet/10.0"><img src="https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white" alt=".NET 10"></a>
  <a href="https://modelcontextprotocol.io"><img src="https://img.shields.io/badge/Model_Context_Protocol-stdio_%2B_HTTP-000000" alt="Model Context Protocol: stdio and Streamable HTTP"></a>
</p>

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/images/how-it-works-dark.svg">
    <img src="docs/images/how-it-works-light.svg" width="900" alt="How ModHosting MCP works: you ask, it shows a dry run, you say OK, then it publishes through an adapter for each site. The Nexus Mods adapter uses the official API. The ModDB adapter works on top of ModDB's submission system, filling its forms with your signed-in session to create and edit the page, add images, upload files and post news. Steam Workshop, CurseForge and Modrinth adapters are coming next.">
  </picture>
</p>

<p align="center">
  <img src="docs/images/publish-description.svg" width="860" alt="Terminal: a dry run of update_mod_description lists the changed lines and a fingerprint, then the live run publishes the description and confirms the page matches the local file. Sample values.">
</p>

## What you can ask

| Ask your assistant | What runs |
| --- | --- |
| "Upload this build as 2.1.0 and keep it the main download" | `push_file_version`, dry run first |
| "Publish dist/description.bbcode to our Nexus page" | `update_mod_description`, diff first |
| "Did anyone edit the Nexus page since we last published?" | `diff_mod_description` |
| "List the gallery images on the page with their URLs" | `get_mod_page` |
| "Add the 2.1.0 changelog on Nexus Mods and ModDB" | `update_changelog` |
| "Update our ModDB description from this Markdown file" | `update_mod_page` through `run_site_action`, dry run first |
| "Create a ModDB page for this mod and add these screenshots" | `create_mod_page`, then `add_images`, dry run first |
| "Upload 2.1.0 to ModDB from our download link" | `publish_release` with `archive_url` |
| "Is the manifest's version live on every site?" | `plan_sync` |

<p align="center">
  <img src="docs/images/push-file-version.svg" width="860" alt="Terminal: a dry run of push_file_version validates the archive and lists the three API calls it will make, then the live run uploads it as version 2.1.0. Sample values.">
</p>

<p align="center">
  <img src="docs/images/create-mod-page.svg" width="860" alt="Terminal: a dry run of create_mod_page finds the game with ModDB's game search, checks that no mod has the same name and that every value fits the form, then the live run registers the page on ModDB. Sample values.">
</p>

Writes are dry runs until you pass `dry_run=false` (`--live` in the client). Where a site has no API for an action and no signed-in session is available, ModHosting MCP prepares a kit for the website form: the BBCode, file hashes and field values, plus a link to the page. The kit goes to `.modmcp/staging/<site>/<version>/` as `release-kit.json`, `INSTRUCTIONS.md` and, when there is a description, `description.bbcode`.

`modhosting-mcp-client` in the images is the client CLI in `src/ModHostingMcp.Client`. From a clone you run it with `dotnet run --project src/ModHostingMcp.Client --`. The MCP server that your AI client starts is `src/ModHostingMcp.Server`.

## Supported AI clients

ModHosting MCP works with any client that speaks the Model Context Protocol over stdio or Streamable HTTP. The client CLI writes ready-to-paste config for these:

* Claude Code
* Claude Desktop
* Cursor
* Google Antigravity

## Prerequisites

* The [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
* For Nexus Mods: a personal API key from [your Nexus Mods account](https://www.nexusmods.com/settings/api-keys). Writes need the account to be on the mod's team, and `get_mod_page` reads a public page without a key.
* For ModDB: no key for reading, which uses public pages and RSS. Publishing needs your `freeman` session cookie, see [Publishing to ModDB](#publishing-to-moddb). Without it, publishing writes a kit for you to submit in your browser.

## Build and test

```bash
git clone https://github.com/msk-one/modhosting-mcp.git
cd modhosting-mcp
dotnet build ModHostingMcp.slnx -c Release
dotnet test ModHostingMcp.slnx -c Release
```

## How to connect

**Claude Code:** after building, add the server and pass your API key through from the environment:

```bash
claude mcp add modhosting-mcp \
  -e NEXUSMODS_API_KEY="$NEXUSMODS_API_KEY" \
  -e MODMCP_DEFAULT_DRY_RUN="true" \
  -- dotnet /path/to/modhosting-mcp/src/ModHostingMcp.Server/bin/Release/net10.0/modhosting-mcp-server.dll --transport stdio
```

Or copy [`examples/claude-code.mcp.json`](examples/claude-code.mcp.json) to `.mcp.json` in your project and replace `/path/to/modhosting-mcp` with the folder you cloned into.

**Claude Desktop, Cursor and Antigravity:** print the config for your client and paste it into its MCP settings:

```bash
dotnet run --project src/ModHostingMcp.Client -c Release -- init-config --surface claude-desktop
dotnet run --project src/ModHostingMcp.Client -c Release -- init-config --surface cursor
dotnet run --project src/ModHostingMcp.Client -c Release -- init-config --surface antigravity
```

**Over HTTP:** run the server on a port and point a client at `/mcp`:

```bash
dotnet run --project src/ModHostingMcp.Server -c Release -- --transport http --host 127.0.0.1 --port 8080
dotnet run --project src/ModHostingMcp.Client -c Release -- --url http://127.0.0.1:8080/mcp doctor
```

**Check the setup:** `doctor` connects, lists the tools, resources and prompts, and reports which sites have working credentials. `auth` shows the Nexus Mods account the key belongs to, with the key masked.

```bash
dotnet run --project src/ModHostingMcp.Client -c Release -- doctor
dotnet run --project src/ModHostingMcp.Client -c Release -- auth
```

## Supported capabilities

### Tools that work across sites

| Tool | What it does |
| --- | --- |
| `list_sites` | Lists the site adapters and what each can do |
| `validate_auth` | Checks the credentials for each site |
| `get_mod` | Reads a mod's name, version, author and stats |
| `list_mod_files` | Lists a mod's files |
| `create_mod` | Builds the kit for a new mod page's website form. For ModDB, the `create_mod_page` site action registers the page directly |
| `publish_release` | Uploads a new version, or prepares the release kit where no upload is possible (ModDB without `MODDB_FREEMAN_COOKIE`) |
| `update_changelog` | Adds changelog entries for a version |
| `plan_sync` | Checks a `mod-manifest.json` and its build files, optionally against the live versions, and plans what to publish where |
| `list_site_actions` | Lists the actions one site adds on top of the shared tools |
| `run_site_action` | Runs one of those actions |

The shared tools read one `mod-manifest.json` that describes the mod and where it lives on each site. [`examples/mod-manifest.example.json`](examples/mod-manifest.example.json) shows the format, and `modmcp://manifest/template` serves a starting point.

### What each site supports

| | Nexus Mods (`nexusmods`) | ModDB (`moddb`) |
| --- | --- | --- |
| Read a mod and its files | API v1, GraphQL v2 and API v3 | Public pages and RSS feeds |
| Create a mod page | Kit for the website form; API support is coming soon | Add-mod form, with `create_mod_page` |
| Upload files and versions | API v3: single-part up to 100 MiB, multipart above. The version a new upload replaces is archived | New file entry through the web form; release kit without `MODDB_FREEMAN_COOKIE` |
| Changelogs | API v3 | News article through the web form; kit without `MODDB_FREEMAN_COOKIE` |
| Page description and summary | Read, diff and publish through API v3 | Edit form, with `update_mod_page` |
| Gallery images | Read through API v3; uploads are web-only | Image form, with `add_images` |

An AI client calls these through `run_site_action`, with the site, the action and its parameters as JSON, and `list_site_actions` lists the parameters. The client CLI's `action` command does the same from a terminal.

**Nexus Mods actions**

| Action | What it does |
| --- | --- |
| `upload_blob` | Uploads an archive to Nexus storage (multipart above 100 MiB) and waits until it's available |
| `create_mod_file` | Uploads an archive and creates a new file entry on a mod |
| `push_file_version` | Uploads a new version of an existing file |
| `update_mod_file` | Renames a file |
| `add_changelog` | Adds changelog entries for a version |
| `list_game_dlcs` | Lists a game's DLCs |
| `get_mod_graphql` | Runs a read-only GraphQL v2 query |
| `prepare_mod_page_kit` | Builds the BBCode and a link for the mod page form |
| `get_mod_page` | Reads the description, summary and gallery |
| `diff_mod_description` | Compares a local description with the live one |
| `update_mod_description` | Publishes a description or summary, dry run first |

`add_changelog` and `prepare_mod_page_kit` are the Nexus Mods forms of the shared `update_changelog` and `create_mod`, with Nexus-specific parameters.

**ModDB actions**

| Action | What it does |
| --- | --- |
| `parse_mod_page` | Reads a mod page's public details |
| `list_rss_updates` | Reads a mod's downloads or news RSS feed |
| `create_mod_page` | Registers a new mod page through the add-mod form. Needs `MODDB_FREEMAN_COOKIE` |
| `add_images` | Adds images to the mod's gallery, one post per image. Needs `MODDB_FREEMAN_COOKIE` |
| `update_mod_page` | Edits the mod's description (from a Markdown file) and summary through its edit form. Needs `MODDB_FREEMAN_COOKIE` |
| `prepare_release_kit` | Checks an archive and builds the kit for the upload form. This is what `publish_release` and `update_changelog` write when `MODDB_FREEMAN_COOKIE` is not set |
| `validate_archive` | Checks an archive against ModDB's format and size advice and hashes it |

### Pushing a new file version to Nexus Mods

`push_file_version` uploads a local archive or installer (`archive_path`) as the newest version of an existing file. Take the file ID from `list_mod_files`; it identifies the mod too, so you don't pass a mod ID. By default the mod's version changes to match (`update_mod_version`), and the version it replaces moves to the archived files on the mod's Files tab (`archive_existing_file`). Set either to `false` to skip it. If you leave out `primary_mod_manager_download` and `allow_mod_manager_download`, the new version keeps the file's current settings, so a file that is the mod's default download stays the default.

```bash
dotnet run --project src/ModHostingMcp.Client -c Release -- action nexusmods push_file_version --args '{"file_id":"<file id>","archive_path":"RiverwoodMarketStalls-2.1.0.7z","name":"Riverwood Market Stalls","version":"2.1.0","update_mod_version":true,"archive_existing_file":true,"description":"Main file for 2.1.0."}'
```

Add `--live` before `--args` to upload for real.

### Keeping a Nexus Mods description in a file

Three actions keep a mod page's description in a local BBCode file and publish it through `PATCH /v3/mods/{id}`. They take the mod's `game_domain` and `mod_id` from its page URL: `nexusmods.com/skyrimspecialedition/mods/51234` is `skyrimspecialedition` and `51234`.

* `get_mod_page` reads the page: the description as BBCode (the same text the Nexus editor shows), the summary, `live_sha256` (a fingerprint of the description and summary together), and every gallery image with its title and URL. Pass `output_path` to save the description to a file.
* `diff_mod_description` compares a local BBCode file with the live description. Nexus stores descriptions with a `<br />` after each line break and drops some line breaks around block tags like `[list]` and `[center]`, so the comparison ignores those and reports only lines that render differently.
* `update_mod_description` replaces the description, the summary (up to 350 characters) or both. A dry run returns the diff and `live_sha256`. A live run needs that value back as `expected_live_sha256`. If the description or summary changed after the dry run, it stops without sending anything, so it won't overwrite an edit someone made on the website in between. After an update it reads the page back and checks that it matches the local file.

```bash
# Save the live description; the output also lists the gallery image URLs
dotnet run --project src/ModHostingMcp.Client -c Release -- action nexusmods get_mod_page --args '{"game_domain":"skyrimspecialedition","mod_id":"51234","output_path":"live.bbcode"}'

# Dry run: review the diff and note live_sha256
dotnet run --project src/ModHostingMcp.Client -c Release -- action nexusmods update_mod_description --args '{"game_domain":"skyrimspecialedition","mod_id":"51234","local_path":"dist/description.bbcode"}'

# Publish
dotnet run --project src/ModHostingMcp.Client -c Release -- action nexusmods update_mod_description --live --args '{"game_domain":"skyrimspecialedition","mod_id":"51234","local_path":"dist/description.bbcode","expected_live_sha256":"<live_sha256 from the dry run>"}'
```

### Publishing to ModDB

ModDB has no public write API. With `MODDB_FREEMAN_COOKIE` set, `publish_release`, `update_changelog`, `create_mod_page`, `add_images` and `update_mod_page` load ModDB's web forms and post them as the signed-in member, at most one request a second. Every run checks the values against the form's limits first, and a dry run only reads the forms.

* `publish_release` adds a new file entry with the version in its name. It uploads the build from `archive_path`, or asks ModDB to fetch `archive_url` (or the manifest's `artifact.url`), which is required for files over 30 GB. With `archive_url` set, no local file is needed, and a manifest can leave out `artifact.path` when all its targets fetch from a URL. A new file needs a preview image: `preview_image_path`, or `previewImage` under `targets.moddb` in the manifest.
* `update_changelog` posts the changelog as a News article. It needs a preview image too, from `preview_image_path`; this tool does not read the manifest.
* `create_mod_page` (site action) registers a new mod page through ModDB's add-mod form: name, summary, game, genre, theme, players, release state, homepage, tags, description, logo, icon and header. It looks the game up with ModDB's game search, so pass the game's name as ModDB lists it or its numeric id, and it refuses when you already have a mod with the same name. ModDB keeps a new page as a draft until it has 5 images and you press Go Live on the mod's page on moddb.com, which sends it to ModDB staff for approval.
* `add_images` (site action) adds images to a mod's gallery, one post per image with its own title and description. It skips titles the gallery already has, so a rerun does not add an image twice.
* `update_mod_page` posts the mod's edit form back whole with only the description and summary changed. The dry run returns `form_sha256`, and a live run needs it back as `expected_form_sha256`. If the page changed in between, nothing is sent. The page's images are not touched.

ModDB staff may review new files, articles and edits before they show publicly. The tool's result then says the item is "awaiting authorisation", in ModDB's words.

To get the cookie, sign in at moddb.com with any method (password, Steam, Google, Twitter or Facebook), then copy the value of the cookie named `freeman` for `www.moddb.com` from your browser's storage or cookies panel. It is a full session for your account, so treat it like a password. When it expires, `validate_auth` says so and you copy a fresh one.

On macOS you can keep it in Keychain and load it from your shell profile:

```bash
security add-generic-password -a "$USER" -s MODDB_FREEMAN_COOKIE -w
# in ~/.zshrc
export MODDB_FREEMAN_COOKIE="$(security find-generic-password -a "$USER" -s MODDB_FREEMAN_COOKIE -w)"
```

Pass it to the server like the Nexus Mods key, for example with `-e MODDB_FREEMAN_COOKIE="$MODDB_FREEMAN_COOKIE"` in `claude mcp add`. The cookie is sent only to `www.moddb.com`, never to ModDB's upload server (`upload.moddb.com`), and tools show it only masked.

Without the cookie, `publish_release` and `update_changelog` write the kit described above, and the result says how to set the cookie.

### Resources and prompts

| Resource | Contents |
| --- | --- |
| `modmcp://sites` | Every site adapter and its capabilities |
| `modmcp://sites/{site}/capabilities` | One site's capabilities and actions |
| `modmcp://manifest/template` | A starting `mod-manifest.json` |

The server also offers three prompts, which give the AI client a step-by-step plan:

* `release_mod_wizard`: check, dry-run and publish a release on the sites you pick.
* `cross_post_mod`: set up a new mod on Nexus Mods and ModDB from a local repository: the ModDB page directly, the Nexus Mods page as a kit.
* `audit_mod_pages`: compare the live pages with `mod-manifest.json` to find version drift.

## What it can't do

* **Creating a mod page on Nexus Mods.** `create_mod` builds the kit and you submit the form on the website. Creating it through the API is coming soon.
* **Uploading gallery images to Nexus Mods.** The v3 API has no image upload. Upload them on the website, then `get_mod_page` returns their URLs by title.
* **Deleting files on either site, or archiving a Nexus Mods file on its own.** Archiving works for the version a new upload replaces, which `push_file_version` and `publish_release` do by default. The Nexus Mods v3 API has no call to delete a file or to archive one without uploading a new version.
* **Replacing a ModDB file in place.** Each release is a new file entry.
* **Pressing Go Live on a new ModDB page.** You press it on the website, and it sends the page to ModDB staff for approval.

## Adding a site

Each site is one class that implements [`IModSiteAdapter`](src/ModHostingMcp.Core/Adapters/IModSiteAdapter.cs). Register it in `RegisterCoreServices` in [`ServerBootstrap.cs`](src/ModHostingMcp.Server/ServerBootstrap.cs), and its capabilities and actions show up in `list_sites` and `list_site_actions`.

## Data and security

* **Credentials:** the Nexus Mods API key comes from the `NEXUSMODS_API_KEY` environment variable, and the ModDB session cookie from `MODDB_FREEMAN_COOKIE`. Tools and `auth` show them only masked.
* **Dry run by default:** every tool that changes something defaults to `dry_run=true`. Set `MODMCP_DEFAULT_DRY_RUN=false` only if you want writes to run live without `dry_run=false` on each call.
* **Account permissions:** ModHosting MCP acts as the account that owns the key. It can't do anything on Nexus Mods that account can't do on the website.
* **ModDB:** when ModDB answers 403, 429 or 503 with a CAPTCHA or Cloudflare challenge page, ModHosting MCP stops and does not retry or try to get past it. Writes go through the same add and edit form pages you use on the website, signed in as the member whose cookie you set, so they can do only what that member can do.

## Environment variables

| Variable | What it does |
| --- | --- |
| `NEXUSMODS_API_KEY` | Personal API key from your Nexus Mods account settings, sent in the `apikey` header |
| `MODMCP_DEFAULT_DRY_RUN` | `true` by default. `false` lets write tools run live without `dry_run=false` on each call |
| `MODMCP_SITES` | Comma-separated list of the site adapters to enable, for example `nexusmods,moddb`. Unset enables all of them |
| `MODMCP_TRANSPORT` | `stdio` (default) or `http` |
| `NEXUSMODS_API_BASE` | Override for the Nexus Mods v3 base URL (default `https://api.nexusmods.com/v3`) |
| `MODDB_FREEMAN_COOKIE` | The `freeman` cookie from a signed-in `www.moddb.com` session. Enables direct publishing to ModDB |
| `MODDB_BASE_URL` | Override for the ModDB base URL (default `https://www.moddb.com`) |

## FAQ

### Do I need an API key to read a mod?

On a public Nexus Mods page, `get_mod_page` and `diff_mod_description` work without a key. `get_mod` and `list_mod_files` call endpoints that need one, and so do uploads, changelogs and description updates, which also need the key's account to be on the mod's team. Reading on ModDB needs no key; publishing there needs `MODDB_FREEMAN_COOKIE`.

### Can it delete my files or my mod?

No. ModHosting MCP makes no delete calls to either site. The closest it comes is archiving, on Nexus Mods, the version a new upload replaces, which `push_file_version` and `publish_release` do by default. Pass `archive_existing_file=false` to keep that version where it is.

### What do I do when a live update stops because the page changed?

Someone edited the page on the website after your dry run. On Nexus Mods, run `diff_mod_description` to see the change, merge it into your local file if you want to keep it, and run a new dry run. On ModDB, run `update_mod_page` as a new dry run, check its changes and pass its new `form_sha256`.

### Is this affiliated with Nexus Mods or ModDB?

No. ModHosting MCP is an independent project that uses their public APIs and pages.

## License

Apache License 2.0. See [LICENSE](LICENSE) and [NOTICE](NOTICE).

Copyright 2026 Msk.
