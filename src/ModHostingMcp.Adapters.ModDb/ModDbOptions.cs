namespace ModHostingMcp.Adapters.ModDb;

public sealed record ModDbOptions
{
    public const string BaseUrlEnvVar = "MODDB_BASE_URL";
    public const string SessionCookieEnvVar = "MODDB_FREEMAN_COOKIE";

    public string BaseUrl { get; init; } =
        Environment.GetEnvironmentVariable(BaseUrlEnvVar)?.Trim().TrimEnd('/')
        ?? "https://www.moddb.com";

    public string UserAgent { get; init; } = "ModHostingMCP/0.1.0 (ModDbAdapter; +https://github.com/msk-one/modhosting-mcp)";

    /// <summary>
    /// ModDB standard web uploader soft warning threshold (2 GiB).
    /// </summary>
    public long MaxRecommendedArchiveBytes { get; init; } = 2L * 1024 * 1024 * 1024;

    /// <summary>Minimum gap between requests to the base host.</summary>
    public TimeSpan MinRequestInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Most requests to the base host allowed in <see cref="Window"/>.</summary>
    public int WindowRequestLimit { get; init; } = 40;

    public TimeSpan Window { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Gap between progress polls when ModDB fetches a file from a URL.</summary>
    public TimeSpan UploadPollInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Longest a single upload (local or from a URL) may take.</summary>
    public TimeSpan UploadTimeout { get; init; } = TimeSpan.FromMinutes(60);
}
