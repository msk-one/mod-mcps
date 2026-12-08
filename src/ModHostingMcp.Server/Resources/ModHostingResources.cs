using System.ComponentModel;
using System.Text.Encodings.Web;
using System.Text.Json;
using ModHostingMcp.Core.Adapters;
using ModHostingMcp.Core.Models;
using ModelContextProtocol.Server;

namespace ModHostingMcp.Server.Resources;

[McpServerResourceType]
public sealed class ModHostingResources
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly SiteAdapterRegistry _registry;

    public ModHostingResources(SiteAdapterRegistry registry)
    {
        _registry = registry;
    }

    [McpServerResource(UriTemplate = "modmcp://sites", Name = "Mod Hosting Sites Catalog", MimeType = "application/json")]
    [Description("JSON catalog of all enabled mod hosting sites, capabilities, and site-specific action names.")]
    public string GetSitesCatalog()
    {
        var payload = _registry.ListAll().Select(a => new
        {
            a.SiteId,
            a.DisplayName,
            a.HomepageUrl,
            a.Capabilities,
            actionNames = a.SiteActions.Select(x => x.Name).ToList()
        });
        return JsonSerializer.Serialize(payload, JsonOptions);
    }

    [McpServerResource(UriTemplate = "modmcp://sites/{site}/capabilities", Name = "Site Capabilities & Actions", MimeType = "application/json")]
    [Description("Detailed capability matrix and per-site action definitions for a specific mod hosting site.")]
    public string GetSiteCapabilities(string site)
    {
        var adapter = _registry.GetRequired(site);
        return JsonSerializer.Serialize(new
        {
            adapter.SiteId,
            adapter.DisplayName,
            adapter.HomepageUrl,
            adapter.Capabilities,
            adapter.SiteActions
        }, JsonOptions);
    }

    [McpServerResource(UriTemplate = "modmcp://manifest/template", Name = "Mod Manifest Template", MimeType = "application/json")]
    [Description("Starter template for a unified cross-site mod-manifest.json file.")]
    public string GetManifestTemplate()
    {
        var template = new ModManifest
        {
            Id = "my-awesome-mod",
            Name = "My Awesome Mod",
            Version = "1.0.0",
            Summary = "Short one-line summary of your mod.",
            DescriptionFile = "README.md",
            ChangelogFile = "CHANGELOG.md",
            License = "MIT",
            Tags = ["gameplay", "overhaul"],
            Artifact = new ModArtifactSpec
            {
                Path = "dist/my-awesome-mod-1.0.0.zip",
                DisplayName = "My Awesome Mod v1.0.0",
                Category = "main",
                ReleaseType = "release",
                ArchiveExistingFile = true,
                UpdateModVersion = true
            },
            Targets = new Dictionary<string, ModSiteTargetConfig>
            {
                ["nexusmods"] = new()
                {
                    Enabled = true,
                    GameDomain = "skyrimspecialedition",
                    ModId = "12345",
                    FileId = "67890",
                    Category = "main"
                },
                ["moddb"] = new()
                {
                    Enabled = true,
                    GameDomain = "skyrim",
                    ModSlug = "my-awesome-mod",
                    Category = "main"
                }
            }
        };

        return JsonSerializer.Serialize(template, JsonOptions);
    }
}
