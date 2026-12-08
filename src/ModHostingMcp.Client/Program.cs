using System.Text.Json;
using ModHostingMcp.Client;
using ModHostingMcp.Core.Models;
using ModHostingMcp.Core.Services;

return await RunAsync(args);

static async Task<int> RunAsync(string[] args)
{
    if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
    {
        PrintHelp();
        return 0;
    }

    // Parse global connection options before or after the subcommand
    string? httpUrl = null;
    string? serverBin = null;
    string? sitesFilter = null;
    var positional = new List<string>();
    var flags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    var boolFlags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    for (var i = 0; i < args.Length; i++)
    {
        var arg = args[i];
        switch (arg)
        {
            case "--url" when i + 1 < args.Length:
                httpUrl = args[++i];
                break;
            case "--server-bin" when i + 1 < args.Length:
                serverBin = args[++i];
                break;
            case "--server-sites" when i + 1 < args.Length:
                sitesFilter = args[++i];
                break;
            case "--live":
            case "--remote":
            case "--json":
                boolFlags.Add(arg);
                break;
            default:
                if (arg.StartsWith("--", StringComparison.Ordinal) && i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    flags[arg] = args[++i];
                }
                else
                {
                    positional.Add(arg);
                }
                break;
        }
    }

    if (positional.Count == 0)
    {
        PrintHelp();
        return 1;
    }

    var command = positional[0].ToLowerInvariant();

    // Offline helper commands (do not need a running server)
    if (command == "init-manifest")
    {
        var outPath = flags.GetValueOrDefault("--output") ?? "mod-manifest.json";
        var sample = new ModManifest
        {
            Id = "my-awesome-mod",
            Name = "My Awesome Mod",
            Version = "1.0.0",
            Summary = "Describe what your mod changes.",
            DescriptionFile = "README.md",
            ChangelogFile = "CHANGELOG.md",
            License = "MIT",
            Tags = ["gameplay"],
            Artifact = new ModArtifactSpec
            {
                Path = "dist/my-awesome-mod-1.0.0.zip",
                DisplayName = "My Awesome Mod v1.0.0",
                Category = "main",
                ReleaseType = "release"
            },
            Targets = new Dictionary<string, ModSiteTargetConfig>
            {
                ["nexusmods"] = new()
                {
                    Enabled = true,
                    GameDomain = "skyrimspecialedition",
                    ModId = "12345",
                    FileId = "67890"
                },
                ["moddb"] = new()
                {
                    Enabled = true,
                    GameDomain = "skyrim",
                    ModSlug = "my-awesome-mod"
                }
            }
        };

        var json = JsonSerializer.Serialize(sample, ManifestLoader.JsonOptions);
        await File.WriteAllTextAsync(outPath, json);
        Console.WriteLine($"Wrote starter manifest to {Path.GetFullPath(outPath)}");
        return 0;
    }

    if (command == "init-config")
    {
        var surface = flags.GetValueOrDefault("--surface") ?? "claude-code";
        var (cmd, cmdArgs) = ResolveServerLaunchCommand(serverBin, sitesFilter);
        var configJson = ClientConfigGenerator.Generate(surface, cmd, cmdArgs, httpUrl);
        Console.WriteLine(configJson);
        return 0;
    }

    // Connected MCP commands
    await using var session = await ConnectAsync(httpUrl, serverBin, sitesFilter);

    switch (command)
    {
        case "doctor":
        {
            await session.PingAsync();
            var tools = await session.ListToolsAsync();
            var resources = await session.ListResourcesAsync();
            var templates = await session.ListResourceTemplatesAsync();
            var prompts = await session.ListPromptsAsync();
            var (_, sitesJson) = await session.CallToolTextAsync("list_sites");
            var (_, authJson) = await session.CallToolTextAsync("validate_auth");

            Console.WriteLine($"Connected to: {session.ServerInfo?.Name ?? "(unknown)"} v{session.ServerInfo?.Version ?? "?"}");
            Console.WriteLine($"Transport:    {(httpUrl is not null ? $"Streamable HTTP ({httpUrl})" : "stdio")}");
            Console.WriteLine($"Tools ({tools.Count}):      {string.Join(", ", tools.Select(t => t.Name))}");
            Console.WriteLine($"Resources ({resources.Count} + {templates.Count} templates): {string.Join(", ", resources.Select(r => r.Uri).Concat(templates.Select(t => t.UriTemplate)))}");
            Console.WriteLine($"Prompts ({prompts.Count}):    {string.Join(", ", prompts.Select(p => p.Name))}");
            Console.WriteLine();
            Console.WriteLine("=== Sites & Capabilities ===");
            Console.WriteLine(sitesJson);
            Console.WriteLine();
            Console.WriteLine("=== Auth Status ===");
            Console.WriteLine(authJson);
            return 0;
        }

        case "sites":
        {
            var (isErr, text) = await session.CallToolTextAsync("list_sites");
            Console.WriteLine(text);
            return isErr ? 1 : 0;
        }

        case "auth":
        {
            var dict = new Dictionary<string, object?>();
            if (positional.Count > 1)
            {
                dict["site"] = positional[1];
            }
            var (isErr, text) = await session.CallToolTextAsync("validate_auth", dict);
            Console.WriteLine(text);
            return isErr ? 1 : 0;
        }

        case "actions":
        {
            if (positional.Count < 2)
            {
                Console.Error.WriteLine("Usage: modhosting-mcp-client actions <site>");
                return 1;
            }
            var (isErr, text) = await session.CallToolTextAsync("list_site_actions", new Dictionary<string, object?>
            {
                ["site"] = positional[1]
            });
            Console.WriteLine(text);
            return isErr ? 1 : 0;
        }

        case "action":
        {
            if (positional.Count < 3)
            {
                Console.Error.WriteLine("Usage: modhosting-mcp-client action <site> <action-name> [--args '{...}'] [--live]");
                return 1;
            }

            var (isErr, text) = await session.CallToolTextAsync("run_site_action", new Dictionary<string, object?>
            {
                ["site"] = positional[1],
                ["action"] = positional[2],
                ["parameters_json"] = flags.GetValueOrDefault("--args") ?? "{}",
                ["dry_run"] = !boolFlags.Contains("--live")
            });
            Console.WriteLine(text);
            return isErr ? 1 : 0;
        }

        case "plan":
        {
            var manifest = flags.GetValueOrDefault("--manifest") ?? (positional.Count > 1 ? positional[1] : "mod-manifest.json");
            var (isErr, text) = await session.CallToolTextAsync("plan_sync", new Dictionary<string, object?>
            {
                ["manifest_path"] = manifest,
                ["check_remote"] = boolFlags.Contains("--remote")
            });
            Console.WriteLine(text);
            return isErr ? 1 : 0;
        }

        case "publish":
        {
            var manifest = flags.GetValueOrDefault("--manifest");
            var sites = flags.GetValueOrDefault("--sites");
            var dict = new Dictionary<string, object?>
            {
                ["dry_run"] = !boolFlags.Contains("--live")
            };
            if (!string.IsNullOrWhiteSpace(manifest)) dict["manifest_path"] = manifest;
            if (!string.IsNullOrWhiteSpace(sites)) dict["sites"] = sites;
            if (flags.TryGetValue("--version", out var ver)) dict["version"] = ver;
            if (flags.TryGetValue("--archive", out var arc)) dict["archive_path"] = arc;
            if (flags.TryGetValue("--staging-dir", out var stg)) dict["staging_output_dir"] = stg;

            var (isErr, text) = await session.CallToolTextAsync("publish_release", dict);
            Console.WriteLine(text);
            return isErr ? 1 : 0;
        }

        case "call":
        {
            if (positional.Count < 2)
            {
                Console.Error.WriteLine("Usage: modhosting-mcp-client call <tool-name> [--args '{...}']");
                return 1;
            }
            var parsedArgs = ModHostingMcpClientSession.ParseJsonArguments(flags.GetValueOrDefault("--args"));
            var (isErr, text) = await session.CallToolTextAsync(positional[1], parsedArgs);
            Console.WriteLine(text);
            return isErr ? 1 : 0;
        }

        case "resource":
        {
            if (positional.Count < 2)
            {
                Console.Error.WriteLine("Usage: modhosting-mcp-client resource <uri>");
                return 1;
            }
            var text = await session.ReadResourceTextAsync(positional[1]);
            Console.WriteLine(text);
            return 0;
        }

        default:
            Console.Error.WriteLine($"Unknown command '{command}'.");
            PrintHelp();
            return 1;
    }
}

static async Task<ModHostingMcpClientSession> ConnectAsync(string? httpUrl, string? serverBin, string? sitesFilter)
{
    if (!string.IsNullOrWhiteSpace(httpUrl))
    {
        return await ModHostingMcpClientSession.ConnectHttpAsync(httpUrl);
    }

    var (cmd, cmdArgs) = ResolveServerLaunchCommand(serverBin, sitesFilter);
    return await ModHostingMcpClientSession.ConnectStdioAsync(cmd, cmdArgs);
}

static (string Command, IReadOnlyList<string> Arguments) ResolveServerLaunchCommand(string? explicitServerBin, string? sitesFilter)
{
    var extra = new List<string> { "--transport", "stdio" };
    if (!string.IsNullOrWhiteSpace(sitesFilter))
    {
        extra.Add("--sites");
        extra.Add(sitesFilter);
    }

    if (!string.IsNullOrWhiteSpace(explicitServerBin))
    {
        if (explicitServerBin.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            return ("dotnet", [explicitServerBin, .. extra]);
        }
        return (explicitServerBin, extra);
    }

    // 1. Check sibling built modhosting-mcp-server binary next to modhosting-mcp-client
    var baseDir = AppContext.BaseDirectory;
    var siblingExe = Path.Combine(baseDir, OperatingSystem.IsWindows() ? "modhosting-mcp-server.exe" : "modhosting-mcp-server");
    if (File.Exists(siblingExe))
    {
        return (siblingExe, extra);
    }

    // 2. Check workspace build output (src/ModHostingMcp.Server/bin/{Config}/net10.0/modhosting-mcp-server.dll)
    var dir = new DirectoryInfo(Directory.GetCurrentDirectory());
    while (dir is not null)
    {
        var serverProj = Path.Combine(dir.FullName, "src", "ModHostingMcp.Server", "ModHostingMcp.Server.csproj");
        if (File.Exists(serverProj))
        {
            foreach (var cfg in new[] { "Release", "Debug" })
            {
                var dll = Path.Combine(dir.FullName, "src", "ModHostingMcp.Server", "bin", cfg, "net10.0", "modhosting-mcp-server.dll");
                if (File.Exists(dll))
                {
                    return ("dotnet", [dll, .. extra]);
                }
            }

            return ("dotnet", ["run", "--project", serverProj, "--no-launch-profile", "--", .. extra]);
        }
        dir = dir.Parent;
    }

    // 3. Fallback to PATH
    return ("modhosting-mcp-server", extra);
}

static void PrintHelp()
{
    Console.WriteLine("""
        ModHosting MCP Client CLI — Unified Mod Hosting MCP Client (stdio & Streamable HTTP)

        Usage:
          modhosting-mcp-client <command> [options]

        Commands:
          doctor                                  Handshake, ping, list tools/resources/prompts, check sites & auth
          sites                                   List enabled mod hosting sites and capability matrix
          auth [site]                             Validate credentials for one or all sites
          actions <site>                          List per-site specific actions and schemas (e.g. nexusmods, moddb)
          action <site> <name> [--args JSON]      Invoke a per-site specific action (dry-run by default; pass --live to write)
          plan [--manifest PATH] [--remote]       Inspect mod-manifest.json and plan cross-site sync
          publish --manifest PATH [--sites LIST]  Publish/stage release across sites (dry-run by default; pass --live to execute)
          call <tool> [--args JSON]               Invoke any MCP tool directly by name
          resource <uri>                          Read an MCP resource (e.g. modmcp://sites)
          init-manifest [--output PATH]           Create a starter mod-manifest.json
          init-config --surface NAME              Generate MCP config for claude-code|antigravity|cursor|claude-desktop

        Connection Options:
          --url <http://host:port/mcp>            Connect to a Streamable HTTP ModHosting MCP server instead of spawning stdio
          --server-bin <path>                     Path to modhosting-mcp-server binary or .dll for stdio transport
          --server-sites <nexusmods,moddb>        Restrict enabled site adapters when spawning stdio server
        """);
}
