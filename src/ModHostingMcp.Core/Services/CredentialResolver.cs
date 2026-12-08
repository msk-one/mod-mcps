namespace ModHostingMcp.Core.Services;

public interface ICredentialResolver
{
    string? GetSecret(string envVarName);
    string Mask(string? secret);
}

/// <summary>
/// Resolves site credentials from process environment variables (or optional override dictionary for testing)
/// and guarantees safe masking before anything reaches logs or MCP tool responses.
/// </summary>
public sealed class CredentialResolver : ICredentialResolver
{
    private readonly IReadOnlyDictionary<string, string?>? _overrides;

    public CredentialResolver(IReadOnlyDictionary<string, string?>? overrides = null)
    {
        _overrides = overrides;
    }

    public string? GetSecret(string envVarName)
    {
        if (string.IsNullOrWhiteSpace(envVarName))
        {
            return null;
        }

        if (_overrides is not null && _overrides.TryGetValue(envVarName, out var value))
        {
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }

        var env = Environment.GetEnvironmentVariable(envVarName);
        return string.IsNullOrWhiteSpace(env) ? null : env.Trim();
    }

    public string Mask(string? secret)
    {
        if (string.IsNullOrWhiteSpace(secret))
        {
            return "<not-set>";
        }

        var trimmed = secret.Trim();
        if (trimmed.Length <= 8)
        {
            return new string('*', trimmed.Length);
        }

        return $"{trimmed[..4]}...{trimmed[^4..]}";
    }
}
