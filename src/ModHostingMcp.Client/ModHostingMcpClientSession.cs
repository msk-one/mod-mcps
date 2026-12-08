using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace ModHostingMcp.Client;

/// <summary>
/// Reusable MCP client session connecting to ModHosting MCP Server over stdio or Streamable HTTP.
/// </summary>
public sealed class ModHostingMcpClientSession : IAsyncDisposable
{
    private readonly McpClient _client;

    private ModHostingMcpClientSession(McpClient client)
    {
        _client = client;
    }

    public Implementation? ServerInfo => _client.ServerInfo;
    public string? ServerInstructions => _client.ServerInstructions;

    public static async Task<ModHostingMcpClientSession> ConnectStdioAsync(
        string command,
        IReadOnlyList<string> arguments,
        string? workingDirectory = null,
        IDictionary<string, string?>? environmentVariables = null,
        CancellationToken ct = default)
    {
        var transportOptions = new StdioClientTransportOptions
        {
            Name = "modhosting-mcp-server",
            Command = command,
            Arguments = arguments.ToList(),
            WorkingDirectory = workingDirectory
        };

        if (environmentVariables is not null)
        {
            transportOptions.EnvironmentVariables = environmentVariables;
        }

        var transport = new StdioClientTransport(transportOptions);
        var client = await McpClient.CreateAsync(
            transport,
            new McpClientOptions
            {
                ClientInfo = new Implementation { Name = "modhosting-mcp-client", Version = "0.1.0" }
            },
            cancellationToken: ct);

        return new ModHostingMcpClientSession(client);
    }

    public static async Task<ModHostingMcpClientSession> ConnectHttpAsync(
        string endpointUrl,
        IDictionary<string, string>? additionalHeaders = null,
        CancellationToken ct = default)
    {
        var transportOptions = new HttpClientTransportOptions
        {
            Name = "modhosting-mcp-server-http",
            Endpoint = new Uri(endpointUrl)
        };

        if (additionalHeaders is not null && additionalHeaders.Count > 0)
        {
            transportOptions.AdditionalHeaders = additionalHeaders;
        }

        var transport = new HttpClientTransport(transportOptions);
        var client = await McpClient.CreateAsync(
            transport,
            new McpClientOptions
            {
                ClientInfo = new Implementation { Name = "modhosting-mcp-client", Version = "0.1.0" }
            },
            cancellationToken: ct);

        return new ModHostingMcpClientSession(client);
    }

    /// <summary>
    /// Verifies server liveness. Uses MCP 'ping' on protocol versions that support it,
    /// and falls back cleanly to 'tools/list' on newer MCP versions (e.g. 2026-07-28) where 'ping' was removed.
    /// </summary>
    public async Task PingAsync(CancellationToken ct = default)
    {
        try
        {
            await _client.PingAsync(cancellationToken: ct);
        }
        catch (Exception ex) when (
            ex.Message.Contains("ping", StringComparison.OrdinalIgnoreCase) &&
            (ex.Message.Contains("not available", StringComparison.OrdinalIgnoreCase)
             || ex.Message.Contains("-32601", StringComparison.OrdinalIgnoreCase)
             || ex.Message.Contains("Not Found", StringComparison.OrdinalIgnoreCase)))
        {
            _ = await _client.ListToolsAsync(cancellationToken: ct);
        }
    }

    public async Task<IReadOnlyList<McpClientTool>> ListToolsAsync(CancellationToken ct = default)
        => (await _client.ListToolsAsync(cancellationToken: ct)).ToList();

    public async Task<IReadOnlyList<McpClientResource>> ListResourcesAsync(CancellationToken ct = default)
        => (await _client.ListResourcesAsync(cancellationToken: ct)).ToList();

    public async Task<IReadOnlyList<McpClientResourceTemplate>> ListResourceTemplatesAsync(CancellationToken ct = default)
        => (await _client.ListResourceTemplatesAsync(cancellationToken: ct)).ToList();

    public async Task<IReadOnlyList<McpClientPrompt>> ListPromptsAsync(CancellationToken ct = default)
        => (await _client.ListPromptsAsync(cancellationToken: ct)).ToList();

    public async Task<(bool IsError, string Text)> CallToolTextAsync(
        string toolName,
        IReadOnlyDictionary<string, object?>? arguments = null,
        CancellationToken ct = default)
    {
        var result = await _client.CallToolAsync(toolName, arguments, cancellationToken: ct);
        var text = string.Join(
            Environment.NewLine,
            result.Content.OfType<TextContentBlock>().Select(b => b.Text));
        return (result.IsError ?? false, text);
    }

    public async Task<string> ReadResourceTextAsync(string uri, CancellationToken ct = default)
    {
        var result = await _client.ReadResourceAsync(uri, cancellationToken: ct);
        return string.Join(
            Environment.NewLine,
            result.Contents.OfType<TextResourceContents>().Select(c => c.Text));
    }

    public async Task<string> GetPromptTextAsync(
        string promptName,
        IReadOnlyDictionary<string, object?>? arguments = null,
        CancellationToken ct = default)
    {
        var result = await _client.GetPromptAsync(promptName, arguments, cancellationToken: ct);
        return string.Join(
            Environment.NewLine,
            result.Messages.Select(m => m.Content).OfType<TextContentBlock>().Select(b => b.Text));
    }

    public static IReadOnlyDictionary<string, object?> ParseJsonArguments(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new Dictionary<string, object?>();
        }

        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("Tool arguments must be a JSON object.");
        }

        var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var prop in doc.RootElement.EnumerateObject())
        {
            dict[prop.Name] = ConvertJsonValue(prop.Value);
        }

        return dict;
    }

    private static object? ConvertJsonValue(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.String => el.GetString(),
        JsonValueKind.Number => el.TryGetInt64(out var i) ? i : el.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null => null,
        _ => el.Clone()
    };

    public ValueTask DisposeAsync() => _client.DisposeAsync();
}
