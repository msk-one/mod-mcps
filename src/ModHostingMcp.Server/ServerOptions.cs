namespace ModHostingMcp.Server;

public sealed record ServerOptions
{
    public string Transport { get; init; } = "stdio"; // "stdio" | "http"
    public string Host { get; init; } = "127.0.0.1";
    public int Port { get; init; } = 8080;
    public string EndpointPath { get; init; } = "/mcp";
    public IReadOnlyList<string> EnabledSites { get; init; } = [];
    public bool DefaultDryRun { get; init; } = true;

    public static ServerOptions Parse(string[] args)
    {
        var transport = Environment.GetEnvironmentVariable("MODMCP_TRANSPORT") ?? "stdio";
        var host = Environment.GetEnvironmentVariable("MODMCP_HOST") ?? "127.0.0.1";
        var port = int.TryParse(Environment.GetEnvironmentVariable("MODMCP_PORT"), out var envPort) ? envPort : 8080;
        var endpoint = Environment.GetEnvironmentVariable("MODMCP_ENDPOINT") ?? "/mcp";
        var defaultDryRun = !string.Equals(Environment.GetEnvironmentVariable("MODMCP_DEFAULT_DRY_RUN"), "false", StringComparison.OrdinalIgnoreCase);

        var sitesRaw = Environment.GetEnvironmentVariable("MODMCP_SITES");
        var enabledSites = string.IsNullOrWhiteSpace(sitesRaw)
            ? new List<string>()
            : sitesRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--transport" when i + 1 < args.Length:
                    transport = args[++i];
                    break;
                case "--host" when i + 1 < args.Length:
                    host = args[++i];
                    break;
                case "--port" when i + 1 < args.Length && int.TryParse(args[i + 1], out var p):
                    port = p;
                    i++;
                    break;
                case "--endpoint" when i + 1 < args.Length:
                    endpoint = args[++i];
                    break;
                case "--sites" when i + 1 < args.Length:
                    enabledSites = args[++i]
                        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .ToList();
                    break;
                case "--allow-live-by-default":
                    defaultDryRun = false;
                    break;
                case "--default-dry-run" when i + 1 < args.Length && bool.TryParse(args[i + 1], out var dr):
                    defaultDryRun = dr;
                    i++;
                    break;
            }
        }

        return new ServerOptions
        {
            Transport = transport.Trim().ToLowerInvariant(),
            Host = host,
            Port = port,
            EndpointPath = endpoint.StartsWith('/') ? endpoint : "/" + endpoint,
            EnabledSites = enabledSites,
            DefaultDryRun = defaultDryRun
        };
    }
}
