using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModHostingMcp.Adapters.ModDb;
using ModHostingMcp.Adapters.NexusMods;
using ModHostingMcp.Core.Adapters;
using ModHostingMcp.Core.Services;
using ModHostingMcp.Server.Prompts;
using ModHostingMcp.Server.Resources;
using ModHostingMcp.Server.Tools;

namespace ModHostingMcp.Server;

public static class ServerBootstrap
{
    public static void RegisterCoreServices(
        IServiceCollection services,
        ServerOptions options,
        ICredentialResolver? credentialResolver = null,
        HttpMessageHandler? httpHandler = null,
        NexusModsOptions? nexusOptions = null,
        ModDbOptions? modDbOptions = null)
    {
        services.AddSingleton(options);
        services.AddSingleton<ICredentialResolver>(_ => credentialResolver ?? new CredentialResolver());
        services.AddSingleton<ReleaseStager>();

        services.AddSingleton(_ =>
        {
            var client = httpHandler is not null
                ? new HttpClient(httpHandler, disposeHandler: false)
                : new HttpClient();
            client.Timeout = TimeSpan.FromMinutes(10);
            return client;
        });

        services.AddSingleton<IModSiteAdapter>(sp => new NexusModsAdapter(
            sp.GetRequiredService<HttpClient>(),
            sp.GetRequiredService<ICredentialResolver>(),
            sp.GetRequiredService<ReleaseStager>(),
            nexusOptions));

        services.AddSingleton<IModSiteAdapter>(sp => new ModDbAdapter(
            httpHandler is not null
                ? sp.GetRequiredService<HttpClient>()
                : new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(10) },
            sp.GetRequiredService<ReleaseStager>(),
            modDbOptions,
            sp.GetRequiredService<ICredentialResolver>(),
            // Uploads to ModDB's upload host can run for hours on multi-GB builds; ModDbOptions.UploadTimeout
            // bounds them instead of the client. This client never carries the session cookie.
            httpHandler is not null
                ? new HttpClient(httpHandler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan }
                : new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = Timeout.InfiniteTimeSpan }));

        services.AddSingleton(sp => new SiteAdapterRegistry(
            sp.GetServices<IModSiteAdapter>(),
            options.EnabledSites));
    }

    public static IMcpServerBuilder AddModHostingMcpPrimitives(this IMcpServerBuilder builder)
    {
        return builder
            .WithTools<ModHostingTools>()
            .WithResources<ModHostingResources>()
            .WithPrompts<ModHostingPrompts>();
    }

    public static WebApplication BuildHttpApp(
        ServerOptions options,
        ICredentialResolver? credentialResolver = null,
        HttpMessageHandler? httpHandler = null,
        NexusModsOptions? nexusOptions = null,
        ModDbOptions? modDbOptions = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddConsole(c => c.LogToStandardErrorThreshold = LogLevel.Trace);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);

        builder.WebHost.UseUrls($"http://{options.Host}:{options.Port}");

        RegisterCoreServices(builder.Services, options, credentialResolver, httpHandler, nexusOptions, modDbOptions);

        builder.Services
            .AddMcpServer(mcp =>
            {
                mcp.ServerInfo = new() { Name = "modhosting-mcp-server", Version = "0.1.0" };
                mcp.ServerInstructions = "Unified Mod Hosting MCP server for Nexus Mods and ModDB. Call list_sites first to inspect per-site capabilities and dry-run defaults.";
            })
            .WithHttpTransport()
            .AddModHostingMcpPrimitives();

        var app = builder.Build();
        app.MapGet("/health", (SiteAdapterRegistry reg) => Results.Ok(new
        {
            status = "ok",
            server = "modhosting-mcp-server",
            version = "0.1.0",
            sites = reg.ListAll().Select(s => s.SiteId).ToArray()
        }));
        app.MapMcp(options.EndpointPath);

        return app;
    }

    public static IHost BuildStdioHost(
        ServerOptions options,
        ICredentialResolver? credentialResolver = null,
        HttpMessageHandler? httpHandler = null,
        NexusModsOptions? nexusOptions = null,
        ModDbOptions? modDbOptions = null)
    {
        var builder = Host.CreateApplicationBuilder();
        // CRITICAL for stdio MCP transport: stdout is reserved exclusively for JSON-RPC frames.
        builder.Logging.ClearProviders();
        builder.Logging.AddConsole(c => c.LogToStandardErrorThreshold = LogLevel.Trace);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);

        RegisterCoreServices(builder.Services, options, credentialResolver, httpHandler, nexusOptions, modDbOptions);

        builder.Services
            .AddMcpServer(mcp =>
            {
                mcp.ServerInfo = new() { Name = "modhosting-mcp-server", Version = "0.1.0" };
                mcp.ServerInstructions = "Unified Mod Hosting MCP server for Nexus Mods and ModDB. Call list_sites first to inspect per-site capabilities and dry-run defaults.";
            })
            .WithStdioServerTransport()
            .AddModHostingMcpPrimitives();

        return builder.Build();
    }
}
