namespace ModHostingMcp.Adapters.ModDb;

public sealed record ModDbOptions
{
    public const string BaseUrlEnvVar = "MODDB_BASE_URL";

    public string BaseUrl { get; init; } =
        Environment.GetEnvironmentVariable(BaseUrlEnvVar)?.Trim().TrimEnd('/')
        ?? "https://www.moddb.com";

    public string UserAgent { get; init; } = "ModHostingMCP/0.1.0 (ModDbAdapter; +https://github.com/msk-one/modhosting-mcp)";

    /// <summary>
    /// ModDB standard web uploader soft warning threshold (2 GiB).
    /// </summary>
    public long MaxRecommendedArchiveBytes { get; init; } = 2L * 1024 * 1024 * 1024;
}
