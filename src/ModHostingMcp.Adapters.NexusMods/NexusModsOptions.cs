namespace ModHostingMcp.Adapters.NexusMods;

public sealed record NexusModsOptions
{
    public const string ApiKeyEnvVar = "NEXUSMODS_API_KEY";
    public const string ApiBaseV1EnvVar = "NEXUSMODS_API_V1_BASE";
    public const string ApiBaseV2EnvVar = "NEXUSMODS_API_V2_GRAPHQL";
    public const string ApiBaseV3EnvVar = "NEXUSMODS_API_BASE";

    public string V1BaseUrl { get; init; } =
        Environment.GetEnvironmentVariable(ApiBaseV1EnvVar)?.Trim().TrimEnd('/')
        ?? "https://api.nexusmods.com/v1";

    public string V2GraphQlUrl { get; init; } =
        Environment.GetEnvironmentVariable(ApiBaseV2EnvVar)?.Trim()
        ?? "https://api.nexusmods.com/v2/graphql";

    public string V3BaseUrl { get; init; } =
        Environment.GetEnvironmentVariable(ApiBaseV3EnvVar)?.Trim().TrimEnd('/')
        ?? "https://api.nexusmods.com/v3";

    public string UserAgent { get; init; } = "ModHostingMCP/0.1.0 (NexusModsAdapter)";

    /// <summary>
    /// Nexus Mods v3 requires multipart uploads for files larger than 100 MiB.
    /// Overridable for deterministic unit tests.
    /// </summary>
    public long MultipartThresholdBytes { get; init; } = 100L * 1024 * 1024;

    public int MultipartConcurrency { get; init; } = 6;
    public TimeSpan InitialPollInterval { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan MaxPollInterval { get; init; } = TimeSpan.FromSeconds(30);
    public int MaxPollAttempts { get; init; } = 60;
}
