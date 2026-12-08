using System.Text.Encodings.Web;
using System.Text.Json;

namespace ModHostingMcp.Client;

public static class ClientConfigGenerator
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string Generate(string surface, string serverCommand, IReadOnlyList<string> serverArgs, string? httpUrl)
    {
        var normalized = surface.Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(httpUrl))
        {
            return normalized switch
            {
                "claude-code" => JsonSerializer.Serialize(new
                {
                    mcpServers = new Dictionary<string, object>
                    {
                        ["modhosting-mcp"] = new
                        {
                            type = "http",
                            url = httpUrl
                        }
                    }
                }, JsonOptions),
                _ => JsonSerializer.Serialize(new
                {
                    mcpServers = new Dictionary<string, object>
                    {
                        ["modhosting-mcp"] = new
                        {
                            serverUrl = httpUrl
                        }
                    }
                }, JsonOptions)
            };
        }

        var serverEntry = new Dictionary<string, object>
        {
            ["command"] = serverCommand,
            ["args"] = serverArgs,
            ["env"] = new Dictionary<string, string>
            {
                ["NEXUSMODS_API_KEY"] = "${NEXUSMODS_API_KEY}",
                ["MODMCP_DEFAULT_DRY_RUN"] = "true"
            }
        };

        return normalized switch
        {
            "claude-code" or "antigravity" or "cursor" or "claude-desktop" => JsonSerializer.Serialize(new
            {
                mcpServers = new Dictionary<string, object>
                {
                    ["modhosting-mcp"] = serverEntry
                }
            }, JsonOptions),
            _ => throw new ArgumentException($"Unsupported surface '{surface}'. Supported: claude-code, antigravity, cursor, claude-desktop.")
        };
    }
}
