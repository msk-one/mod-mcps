using ModHostingMcp.Server;

var options = ServerOptions.Parse(args);

if (string.Equals(options.Transport, "http", StringComparison.OrdinalIgnoreCase)
    || string.Equals(options.Transport, "streamable-http", StringComparison.OrdinalIgnoreCase))
{
    var app = ServerBootstrap.BuildHttpApp(options);
    Console.Error.WriteLine($"[modhosting-mcp-server] Listening via Streamable HTTP on http://{options.Host}:{options.Port}{options.EndpointPath}");
    await app.RunAsync();
}
else
{
    var host = ServerBootstrap.BuildStdioHost(options);
    await host.RunAsync();
}
