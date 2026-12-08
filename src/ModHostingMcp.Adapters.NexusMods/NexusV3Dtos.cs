using System.Text.Json.Serialization;

namespace ModHostingMcp.Adapters.NexusMods;

public sealed record NexusDataEnvelope<T>
{
    [JsonPropertyName("data")]
    public required T Data { get; init; }
}

public sealed record NexusCreateUploadRequest
{
    [JsonPropertyName("filename")]
    public required string Filename { get; init; }

    [JsonPropertyName("size_bytes")]
    public required long SizeBytes { get; init; }

    /// <summary>Hex MD5 of the file. Required for single-part uploads since 2026-12-01; it binds the presigned URL to this file.</summary>
    [JsonPropertyName("md5")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Md5 { get; init; }
}

public sealed record NexusCreateUploadSuccess
{
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    [JsonPropertyName("state")]
    public string State { get; init; } = string.Empty;

    [JsonPropertyName("presigned_url")]
    public required string PresignedUrl { get; init; }
}

public sealed record NexusCreateMultipartUploadSuccess
{
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    [JsonPropertyName("state")]
    public string State { get; init; } = string.Empty;

    [JsonPropertyName("part_size_bytes")]
    public required long PartSizeBytes { get; init; }

    [JsonPropertyName("part_presigned_urls")]
    public required IReadOnlyList<string> PartPresignedUrls { get; init; }

    [JsonPropertyName("complete_presigned_url")]
    public required string CompletePresignedUrl { get; init; }
}

public sealed record NexusUploadStateResponse
{
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    [JsonPropertyName("state")]
    public required string State { get; init; }
}

public sealed record NexusCreateModFileRequest
{
    [JsonPropertyName("upload_id")]
    public required string UploadId { get; init; }

    [JsonPropertyName("mod_id")]
    public required string ModId { get; init; }

    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("version")]
    public required string Version { get; init; }

    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonPropertyName("file_category")]
    public required string FileCategory { get; init; }

    [JsonPropertyName("primary_mod_manager_download")]
    public bool PrimaryModManagerDownload { get; init; }

    [JsonPropertyName("allow_mod_manager_download")]
    public bool AllowModManagerDownload { get; init; } = true;

    [JsonPropertyName("show_requirements_pop_up")]
    public bool ShowRequirementsPopUp { get; init; }
}

public sealed record NexusCreateModFileVersionRequest
{
    [JsonPropertyName("upload_id")]
    public required string UploadId { get; init; }

    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("description")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; init; }

    [JsonPropertyName("version")]
    public required string Version { get; init; }

    [JsonPropertyName("file_category")]
    public required string FileCategory { get; init; }

    [JsonPropertyName("primary_mod_manager_download")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? PrimaryModManagerDownload { get; init; }

    [JsonPropertyName("allow_mod_manager_download")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? AllowModManagerDownload { get; init; }

    [JsonPropertyName("show_requirements_pop_up")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ShowRequirementsPopUp { get; init; }

    [JsonPropertyName("update_mod_version")]
    public bool UpdateModVersion { get; init; } = true;

    [JsonPropertyName("archive_existing_file")]
    public bool ArchiveExistingFile { get; init; } = true;
}

public sealed record NexusUpdateModFileRequest
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }
}

/// <summary>PATCH /mods/{id} body. Fields left null are not sent, so Nexus leaves them as they are.</summary>
public sealed record NexusEditModRequest
{
    [JsonPropertyName("summary")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Summary { get; init; }

    [JsonPropertyName("description")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; init; }
}

public sealed record NexusAddChangelogRequest
{
    [JsonPropertyName("version")]
    public required string Version { get; init; }

    [JsonPropertyName("changelog")]
    public required string Changelog { get; init; }
}

public sealed record NexusUploadedBlobResult
{
    public required string UploadId { get; init; }
    public required string State { get; init; }
    public required bool UsedMultipart { get; init; }
    public required int PartCount { get; init; }
    public required long SizeBytes { get; init; }
}
