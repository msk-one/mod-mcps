using System.Text.Json;
using ModHostingMcp.Core.Models;

namespace ModHostingMcp.Core.Services;

public sealed record LoadedManifest
{
    public required string ManifestPath { get; init; }
    public required string BaseDirectory { get; init; }
    public required ModManifest Manifest { get; init; }
    public string? DescriptionMarkdown { get; init; }
    public string? ChangelogMarkdown { get; init; }
    public string? ResolvedArtifactPath { get; init; }

    /// <summary>Resolves a target's previewImage against the manifest folder, like artifact.path. Null when unset.</summary>
    public string? ResolvePreviewImage(ModSiteTargetConfig target)
        => string.IsNullOrWhiteSpace(target.PreviewImage)
            ? null
            : ManifestLoader.ResolveRelative(BaseDirectory, target.PreviewImage);
}

public static class ManifestLoader
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true
    };

    public static async Task<LoadedManifest> LoadAsync(string manifestPath, CancellationToken ct = default)
    {
        var fullPath = Path.GetFullPath(manifestPath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Mod manifest not found at '{fullPath}'.", fullPath);
        }

        var json = await File.ReadAllTextAsync(fullPath, ct);
        var manifest = JsonSerializer.Deserialize<ModManifest>(json, JsonOptions)
            ?? throw new InvalidDataException($"Failed to deserialize mod manifest '{fullPath}'.");

        Validate(manifest);

        var baseDir = Path.GetDirectoryName(fullPath) ?? Directory.GetCurrentDirectory();

        string? description = null;
        if (!string.IsNullOrWhiteSpace(manifest.DescriptionFile))
        {
            var descPath = ResolveRelative(baseDir, manifest.DescriptionFile);
            if (File.Exists(descPath))
            {
                description = await File.ReadAllTextAsync(descPath, ct);
            }
        }

        string? changelog = null;
        if (!string.IsNullOrWhiteSpace(manifest.ChangelogFile))
        {
            var clPath = ResolveRelative(baseDir, manifest.ChangelogFile);
            if (File.Exists(clPath))
            {
                changelog = await File.ReadAllTextAsync(clPath, ct);
            }
        }

        string? artifactPath = null;
        if (manifest.Artifact is not null && !string.IsNullOrWhiteSpace(manifest.Artifact.Path))
        {
            artifactPath = ResolveRelative(baseDir, manifest.Artifact.Path);
        }

        return new LoadedManifest
        {
            ManifestPath = fullPath,
            BaseDirectory = baseDir,
            Manifest = manifest,
            DescriptionMarkdown = description,
            ChangelogMarkdown = changelog,
            ResolvedArtifactPath = artifactPath
        };
    }

    public static void Validate(ModManifest manifest)
    {
        if (string.IsNullOrWhiteSpace(manifest.Id))
        {
            throw new InvalidDataException("Manifest 'id' is required.");
        }

        if (string.IsNullOrWhiteSpace(manifest.Name))
        {
            throw new InvalidDataException("Manifest 'name' is required.");
        }

        if (string.IsNullOrWhiteSpace(manifest.Version))
        {
            throw new InvalidDataException("Manifest 'version' is required.");
        }

        if (manifest.Artifact is not null && string.IsNullOrWhiteSpace(manifest.Artifact.Path) && string.IsNullOrWhiteSpace(manifest.Artifact.Url))
        {
            throw new InvalidDataException("Manifest 'artifact' needs a 'path', a 'url', or both.");
        }
    }

    internal static string ResolveRelative(string baseDir, string path)
        => Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(baseDir, path));
}
