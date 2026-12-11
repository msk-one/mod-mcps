using System.ComponentModel;
using ModelContextProtocol.Server;

namespace ModHostingMcp.Server.Prompts;

[McpServerPromptType]
public sealed class ModHostingPrompts
{
    [McpServerPrompt(Name = "release_mod_wizard")]
    [Description("Step-by-step workflow to validate, dry-run, and publish a mod release across configured hosting sites.")]
    public static string ReleaseModWizard(
        [Description("Path to mod-manifest.json.")] string manifest_path = "mod-manifest.json",
        [Description("Comma-separated target sites (e.g. 'nexusmods,moddb').")] string sites = "nexusmods,moddb")
    {
        return $"""
            You are orchestrating a safe, auditable mod release using ModHosting MCP.
            Follow these steps in order:
            1. Call `list_sites` and `validate_auth` to inspect capabilities and credentials for [{sites}].
            2. Call `plan_sync` with `manifest_path="{manifest_path}"` to verify local artifact presence and target configuration.
            3. Call `publish_release` with `manifest_path="{manifest_path}"`, `sites="{sites}"`, and `dry_run=true` to review the exact upload/staging plan and SHA-256 hash.
            4. Summarize the dry-run plan for the user and ask for explicit confirmation before calling `publish_release` with `dry_run=false`.
            5. For any site operating in `staged_kit` mode (such as ModDB), present the generated staging folder path, BBCode files, and direct web submission links clearly.
            """;
    }

    [McpServerPrompt(Name = "cross_post_mod")]
    [Description("Workflow to onboard a new mod across Nexus Mods and ModDB from a local repository.")]
    public static string CrossPostMod(
        [Description("Mod name.")] string mod_name,
        [Description("Target game slug or domain (e.g. 'skyrimspecialedition').")] string game_domain)
    {
        return $"""
            Help the user cross-post '{mod_name}' (for '{game_domain}') to Nexus Mods and ModDB using ModHosting MCP:
            1. Read the repository README.md and CHANGELOG.md (or draft concise copy if missing).
            2. For ModDB, call `run_site_action` with site `moddb` and action `create_mod_page` as a dry run, show the user the planned values, and run it live only after they approve; then add at least 5 images with `add_images`, and tell the user to press Go Live on the page.
            3. For Nexus Mods, call `create_mod` with `dry_run=false` for `nexusmods` to produce a validated BBCode creation kit and the `/mods/add` link for the user to submit.
            4. Draft a unified `mod-manifest.json` using the `modmcp://manifest/template` resource so future version releases can be published with one command.
            """;
    }

    [McpServerPrompt(Name = "audit_mod_pages")]
    [Description("Audit live remote mod pages against the local mod-manifest.json to spot version drift.")]
    public static string AuditModPages(
        [Description("Path to mod-manifest.json.")] string manifest_path = "mod-manifest.json")
    {
        return $"""
            Audit all remote mod pages configured in '{manifest_path}':
            1. Call `plan_sync` with `manifest_path="{manifest_path}"` and `check_remote=true`.
            2. For each site that appears out of date, call `list_mod_files` to inspect recent hosted files.
            3. Produce a concise table comparing local version vs. remote version per site and list exact remediation tool calls.
            """;
    }
}
