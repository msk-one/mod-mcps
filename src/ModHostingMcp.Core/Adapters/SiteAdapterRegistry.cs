namespace ModHostingMcp.Core.Adapters;

/// <summary>
/// Central registry of enabled mod hosting site adapters.
/// Supports case-insensitive lookup and alias resolution (e.g. "nexus" -> "nexusmods").
/// </summary>
public sealed class SiteAdapterRegistry
{
    private readonly Dictionary<string, IModSiteAdapter> _adapters = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["nexus"] = "nexusmods",
        ["nexus-mods"] = "nexusmods",
        ["nexus_mods"] = "nexusmods",
        ["mod-db"] = "moddb",
        ["mod_db"] = "moddb"
    };

    public SiteAdapterRegistry(IEnumerable<IModSiteAdapter> adapters, IEnumerable<string>? enabledSiteFilter = null)
    {
        HashSet<string>? filter = null;
        if (enabledSiteFilter is not null)
        {
            var list = enabledSiteFilter
                .Select(NormalizeSiteId)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (list.Count > 0)
            {
                filter = list;
            }
        }

        foreach (var adapter in adapters)
        {
            if (filter is not null && !filter.Contains(adapter.SiteId))
            {
                continue;
            }

            _adapters[adapter.SiteId] = adapter;
        }
    }

    public string NormalizeSiteId(string rawSiteId)
    {
        var trimmed = rawSiteId.Trim();
        return _aliases.TryGetValue(trimmed, out var canonical) ? canonical : trimmed.ToLowerInvariant();
    }

    public IReadOnlyList<IModSiteAdapter> ListAll() => _adapters.Values.OrderBy(a => a.SiteId, StringComparer.OrdinalIgnoreCase).ToList();

    public bool TryGet(string siteId, out IModSiteAdapter adapter)
    {
        var normalized = NormalizeSiteId(siteId);
        return _adapters.TryGetValue(normalized, out adapter!);
    }

    public IModSiteAdapter GetRequired(string siteId)
    {
        if (TryGet(siteId, out var adapter))
        {
            return adapter;
        }

        var available = string.Join(", ", _adapters.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase));
        throw new KeyNotFoundException($"Unknown or disabled mod hosting site '{siteId}'. Available sites: [{available}].");
    }
}
