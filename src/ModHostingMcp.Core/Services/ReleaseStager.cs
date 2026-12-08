using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ModHostingMcp.Core.Models;

namespace ModHostingMcp.Core.Services;

public sealed record ArchiveInspection
{
    public required string FullPath { get; init; }
    public required string FileName { get; init; }
    public required long SizeBytes { get; init; }
    public required string Sha256Hex { get; init; }
    public required string Extension { get; init; }
}

/// <summary>
/// Inspects mod archives (size + SHA-256) and writes deterministic Release Staging Kits
/// for operations or platforms where web UI submission is required (e.g., ModDB uploads,
/// NexusMods initial mod page creation).
/// </summary>
public sealed class ReleaseStager
{
    public static readonly HashSet<string> SupportedArchiveExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".7z", ".rar", ".tar", ".gz", ".tgz", ".jar", ".pak", ".omod", ".fomod"
    };

    public async Task<ArchiveInspection> InspectArchiveAsync(string archivePath, CancellationToken ct = default)
    {
        var fullPath = Path.GetFullPath(archivePath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Mod archive not found at '{fullPath}'.", fullPath);
        }

        var info = new FileInfo(fullPath);
        await using var stream = File.OpenRead(fullPath);
        var hash = await SHA256.HashDataAsync(stream, ct);
        var shaHex = Convert.ToHexStringLower(hash);

        return new ArchiveInspection
        {
            FullPath = fullPath,
            FileName = info.Name,
            SizeBytes = info.Length,
            Sha256Hex = shaHex,
            Extension = info.Extension
        };
    }

    public async Task<StagedReleaseKit> StageAsync(
        string site,
        string operationName,
        string version,
        string? outputRoot,
        string? title,
        string? summary,
        string? descriptionMarkdown,
        string? changelogMarkdown,
        ArchiveInspection? archive,
        IReadOnlyDictionary<string, string> formFields,
        IReadOnlyList<string> deepLinks,
        IReadOnlyList<string> manualSteps,
        bool writeFiles,
        CancellationToken ct = default)
    {
        var safeVersion = SanitizePathSegment(string.IsNullOrWhiteSpace(version) ? "draft" : version);
        var root = string.IsNullOrWhiteSpace(outputRoot)
            ? Path.Combine(Directory.GetCurrentDirectory(), ".modmcp", "staging")
            : Path.GetFullPath(outputRoot);
        var stagingDir = Path.Combine(root, SanitizePathSegment(site), safeVersion);

        var kitManifestPath = Path.Combine(stagingDir, "release-kit.json");
        var instructionsPath = Path.Combine(stagingDir, "INSTRUCTIONS.md");
        string? bbDescPath = string.IsNullOrWhiteSpace(descriptionMarkdown) ? null : Path.Combine(stagingDir, "description.bbcode");
        string? bbChangelogPath = string.IsNullOrWhiteSpace(changelogMarkdown) ? null : Path.Combine(stagingDir, "changelog.bbcode");

        if (writeFiles)
        {
            Directory.CreateDirectory(stagingDir);

            if (bbDescPath is not null)
            {
                await File.WriteAllTextAsync(bbDescPath, MarkdownToBbCodeConverter.Convert(descriptionMarkdown), ct);
            }

            if (bbChangelogPath is not null)
            {
                await File.WriteAllTextAsync(bbChangelogPath, MarkdownToBbCodeConverter.Convert(changelogMarkdown), ct);
            }

            var kitPayload = new
            {
                site,
                operation = operationName,
                version,
                generatedAtUtc = DateTimeOffset.UtcNow,
                title,
                summary,
                archive = archive is null ? null : new
                {
                    archive.FullPath,
                    archive.FileName,
                    archive.SizeBytes,
                    archive.Sha256Hex
                },
                formFields,
                deepLinks,
                manualSteps
            };

            await File.WriteAllTextAsync(
                kitManifestPath,
                JsonSerializer.Serialize(kitPayload, ManifestLoader.JsonOptions),
                ct);

            var md = BuildInstructionsMarkdown(site, operationName, version, title, summary, archive, formFields, deepLinks, manualSteps, bbDescPath, bbChangelogPath);
            await File.WriteAllTextAsync(instructionsPath, md, ct);
        }

        return new StagedReleaseKit
        {
            Site = site,
            StagingDirectory = stagingDir,
            KitManifestPath = kitManifestPath,
            InstructionsPath = instructionsPath,
            BbCodeDescriptionPath = bbDescPath,
            BbCodeChangelogPath = bbChangelogPath,
            ArchivePath = archive?.FullPath,
            ArchiveSizeBytes = archive?.SizeBytes,
            ArchiveSha256 = archive?.Sha256Hex,
            DeepLinks = deepLinks,
            ManualSteps = manualSteps
        };
    }

    private static string BuildInstructionsMarkdown(
        string site,
        string operationName,
        string version,
        string? title,
        string? summary,
        ArchiveInspection? archive,
        IReadOnlyDictionary<string, string> formFields,
        IReadOnlyList<string> deepLinks,
        IReadOnlyList<string> manualSteps,
        string? bbDescPath,
        string? bbChangelogPath)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Staged Release Kit — {site} ({operationName})");
        sb.AppendLine();
        sb.AppendLine($"- **Title:** {title ?? "(unspecified)"}");
        sb.AppendLine($"- **Version:** {version}");
        if (!string.IsNullOrWhiteSpace(summary))
        {
            sb.AppendLine($"- **Summary:** {summary}");
        }

        if (archive is not null)
        {
            sb.AppendLine($"- **Archive:** `{archive.FullPath}` ({archive.SizeBytes:N0} bytes)");
            sb.AppendLine($"- **SHA-256:** `{archive.Sha256Hex}`");
        }

        if (bbDescPath is not null)
        {
            sb.AppendLine($"- **BBCode Description:** `{bbDescPath}`");
        }

        if (bbChangelogPath is not null)
        {
            sb.AppendLine($"- **BBCode Changelog:** `{bbChangelogPath}`");
        }

        if (deepLinks.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## Direct Links");
            foreach (var link in deepLinks)
            {
                sb.AppendLine($"- {link}");
            }
        }

        if (formFields.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## Pre-Validated Form Fields");
            foreach (var kv in formFields)
            {
                sb.AppendLine($"- **{kv.Key}:** `{kv.Value}`");
            }
        }

        if (manualSteps.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## Steps");
            for (var i = 0; i < manualSteps.Count; i++)
            {
                sb.AppendLine($"{i + 1}. {manualSteps[i]}");
            }
        }

        return sb.ToString();
    }

    private static string SanitizePathSegment(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(value.Select(c => invalid.Contains(c) || c == '/' || c == '\\' ? '-' : c).ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? "default" : cleaned;
    }
}
