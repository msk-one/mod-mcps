using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security;
using System.Text;
using System.Text.Json;

namespace ModHostingMcp.Adapters.NexusMods;

/// <summary>
/// Implements the official Nexus Mods API v3 file upload workflow:
/// single-part (&lt;= 100 MiB) or parallel multipart (&gt; 100 MiB) presigned uploads,
/// S3 CompleteMultipartUpload XML completion, /uploads/{id}/finalise, and polling until "available".
/// </summary>
public sealed class NexusV3UploadClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _http;
    private readonly NexusModsOptions _options;

    public NexusV3UploadClient(HttpClient http, NexusModsOptions options)
    {
        _http = http;
        _options = options;
    }

    public async Task<NexusUploadedBlobResult> UploadAndFinaliseAsync(
        string filePath,
        string apiKey,
        CancellationToken ct = default)
    {
        var fullPath = Path.GetFullPath(filePath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Archive not found for Nexus Mods upload: '{fullPath}'.", fullPath);
        }

        var fileInfo = new FileInfo(fullPath);
        var useMultipart = fileInfo.Length > _options.MultipartThresholdBytes;

        string uploadId;
        int partCount;

        if (!useMultipart)
        {
            var md5 = await ComputeMd5Async(fullPath, ct);
            var created = await CreateSingleUploadAsync(fileInfo.Name, fileInfo.Length, Convert.ToHexStringLower(md5), apiKey, ct);
            uploadId = created.Id;
            partCount = 1;
            await PutSingleFileAsync(fullPath, fileInfo.Name, md5, created.PresignedUrl, ct);
        }
        else
        {
            var created = await CreateMultipartUploadAsync(fileInfo.Name, fileInfo.Length, apiKey, ct);
            uploadId = created.Id;
            partCount = created.PartPresignedUrls.Count;
            var parts = await UploadPartsAsync(fullPath, created.PartPresignedUrls, created.PartSizeBytes, ct);
            await CompleteMultipartUploadAsync(created.CompletePresignedUrl, parts, ct);
        }

        await FinaliseUploadAsync(uploadId, apiKey, ct);
        var finalState = await PollUntilAvailableAsync(uploadId, apiKey, ct);

        return new NexusUploadedBlobResult
        {
            UploadId = uploadId,
            State = finalState.State,
            UsedMultipart = useMultipart,
            PartCount = partCount,
            SizeBytes = fileInfo.Length
        };
    }

    public async Task<JsonElement> CreateModFileAsync(NexusCreateModFileRequest request, string apiKey, CancellationToken ct = default)
    {
        using var message = CreateV3Request(HttpMethod.Post, "/mod-files", apiKey);
        message.Content = JsonContent.Create(request);
        using var response = await _http.SendAsync(message, ct);
        return await ReadJsonOrThrowAsync(response, "create mod file", ct);
    }

    public async Task<JsonElement> CreateModFileVersionAsync(string fileId, NexusCreateModFileVersionRequest request, string apiKey, CancellationToken ct = default)
    {
        using var message = CreateV3Request(HttpMethod.Post, $"/mod-files/{Uri.EscapeDataString(fileId)}/versions", apiKey);
        message.Content = JsonContent.Create(request);
        using var response = await _http.SendAsync(message, ct);
        return await ReadJsonOrThrowAsync(response, $"create mod file version for file '{fileId}'", ct);
    }

    public async Task<JsonElement> UpdateModFileAsync(string fileId, NexusUpdateModFileRequest request, string apiKey, CancellationToken ct = default)
    {
        using var message = CreateV3Request(HttpMethod.Put, $"/mod-files/{Uri.EscapeDataString(fileId)}", apiKey);
        message.Content = JsonContent.Create(request);
        using var response = await _http.SendAsync(message, ct);
        return await ReadJsonOrThrowAsync(response, $"update mod file '{fileId}'", ct);
    }

    public async Task<JsonElement> AddChangelogEntriesAsync(string modId, NexusAddChangelogRequest request, string apiKey, CancellationToken ct = default)
    {
        using var message = CreateV3Request(HttpMethod.Post, $"/mods/{Uri.EscapeDataString(modId)}/changelogs", apiKey);
        message.Content = JsonContent.Create(request);
        using var response = await _http.SendAsync(message, ct);
        return await ReadJsonOrThrowAsync(response, $"add changelog entries to mod '{modId}'", ct);
    }

    public async Task<JsonElement> GetModAsync(string gameDomain, string gameScopedId, string apiKey, CancellationToken ct = default)
    {
        using var message = CreateV3Request(
            HttpMethod.Get,
            $"/games/{Uri.EscapeDataString(gameDomain)}/mods/{Uri.EscapeDataString(gameScopedId)}",
            apiKey);
        using var response = await _http.SendAsync(message, ct);
        return await ReadJsonOrThrowAsync(response, $"get mod '{gameDomain}/{gameScopedId}'", ct);
    }

    /// <summary>
    /// GET /games/{game_domain}/mods/{game_scoped_id}. A credential is optional for this endpoint,
    /// so a null key sends the request without one.
    /// </summary>
    public async Task<JsonElement> GetModPageAsync(string gameDomain, string gameScopedId, string? apiKey, CancellationToken ct = default)
    {
        using var message = CreateV3Request(
            HttpMethod.Get,
            $"/games/{Uri.EscapeDataString(gameDomain)}/mods/{Uri.EscapeDataString(gameScopedId)}",
            apiKey);
        using var response = await _http.SendAsync(message, ct);
        return await ReadJsonOrThrowAsync(response, $"get mod '{gameDomain}/{gameScopedId}'", ct);
    }

    /// <summary>PATCH /mods/{id}: replaces the fields present in the request. Returns 204 on success.</summary>
    public async Task EditModAsync(string modId, NexusEditModRequest request, string apiKey, CancellationToken ct = default)
    {
        using var message = CreateV3Request(new HttpMethod("PATCH"), $"/mods/{Uri.EscapeDataString(modId)}", apiKey);
        message.Content = JsonContent.Create(request);
        using var response = await _http.SendAsync(message, ct);
        await ReadJsonOrThrowAsync(response, $"edit mod '{modId}'", ct);
    }

    public async Task<JsonElement> GetModFilesAsync(string modId, string apiKey, CancellationToken ct = default)
    {
        using var message = CreateV3Request(HttpMethod.Get, $"/mods/{Uri.EscapeDataString(modId)}/files", apiKey);
        using var response = await _http.SendAsync(message, ct);
        return await ReadJsonOrThrowAsync(response, $"get mod files for mod '{modId}'", ct);
    }

    public async Task<JsonElement> GetGameDlcsAsync(string gameDomain, string apiKey, CancellationToken ct = default)
    {
        using var message = CreateV3Request(HttpMethod.Get, $"/games/{Uri.EscapeDataString(gameDomain)}/dlcs", apiKey);
        using var response = await _http.SendAsync(message, ct);
        return await ReadJsonOrThrowAsync(response, $"get DLCs for game '{gameDomain}'", ct);
    }

    private static async Task<byte[]> ComputeMd5Async(string filePath, CancellationToken ct)
    {
        await using var stream = File.OpenRead(filePath);
        return await System.Security.Cryptography.MD5.HashDataAsync(stream, ct);
    }

    private async Task<NexusCreateUploadSuccess> CreateSingleUploadAsync(string filename, long sizeBytes, string md5Hex, string apiKey, CancellationToken ct)
    {
        using var message = CreateV3Request(HttpMethod.Post, "/uploads", apiKey);
        message.Content = JsonContent.Create(new NexusCreateUploadRequest
        {
            Filename = filename,
            SizeBytes = sizeBytes,
            Md5 = md5Hex
        });

        using var response = await _http.SendAsync(message, ct);
        var envelope = await ReadEnvelopeOrThrowAsync<NexusCreateUploadSuccess>(response, "create single upload", ct);
        return envelope.Data;
    }

    private async Task<NexusCreateMultipartUploadSuccess> CreateMultipartUploadAsync(string filename, long sizeBytes, string apiKey, CancellationToken ct)
    {
        using var message = CreateV3Request(HttpMethod.Post, "/uploads/multipart", apiKey);
        message.Content = JsonContent.Create(new NexusCreateUploadRequest
        {
            Filename = filename,
            SizeBytes = sizeBytes
        });

        using var response = await _http.SendAsync(message, ct);
        var envelope = await ReadEnvelopeOrThrowAsync<NexusCreateMultipartUploadSuccess>(response, "create multipart upload", ct);
        return envelope.Data;
    }

    // The presigned URL signs Content-Disposition, Content-MD5 and Content-Type, so all three must
    // match what Nexus signed: the filename from the create request and the file's MD5.
    private async Task PutSingleFileAsync(string filePath, string filename, byte[] md5, string presignedUrl, CancellationToken ct)
    {
        var bytes = await File.ReadAllBytesAsync(filePath, ct);
        using var request = new HttpRequestMessage(HttpMethod.Put, presignedUrl);
        request.Content = new ByteArrayContent(bytes);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileName = $"\"{filename}\"" };
        request.Content.Headers.ContentMD5 = md5;

        using var response = await _http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException($"Nexus presigned single upload PUT failed ({(int)response.StatusCode}): {body}");
        }
    }

    private async Task<IReadOnlyList<(int PartNumber, string ETag)>> UploadPartsAsync(
        string filePath,
        IReadOnlyList<string> partUrls,
        long partSizeBytes,
        CancellationToken ct)
    {
        if (partSizeBytes <= 0)
        {
            throw new InvalidOperationException("Nexus multipart upload returned a non-positive part_size_bytes.");
        }

        var fileBytes = await File.ReadAllBytesAsync(filePath, ct);
        var results = new (int PartNumber, string ETag)[partUrls.Count];
        var concurrency = Math.Max(1, _options.MultipartConcurrency);
        using var gate = new SemaphoreSlim(concurrency, concurrency);

        var tasks = partUrls.Select(async (url, index) =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var partNumber = index + 1;
                var offset = checked((int)(index * partSizeBytes));
                var length = Math.Min((int)partSizeBytes, Math.Max(0, fileBytes.Length - offset));

                using var request = new HttpRequestMessage(HttpMethod.Put, url);
                request.Content = new ByteArrayContent(fileBytes, offset, length);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

                using var response = await _http.SendAsync(request, ct);
                if (!response.IsSuccessStatusCode)
                {
                    var body = await response.Content.ReadAsStringAsync(ct);
                    throw new HttpRequestException($"Failed to upload multipart chunk {partNumber}/{partUrls.Count} ({(int)response.StatusCode}): {body}");
                }

                var etag = response.Headers.ETag?.Tag;
                if (string.IsNullOrWhiteSpace(etag) && response.Headers.TryGetValues("ETag", out var values))
                {
                    etag = values.FirstOrDefault();
                }

                if (string.IsNullOrWhiteSpace(etag))
                {
                    throw new InvalidOperationException($"No ETag header returned for multipart chunk {partNumber}.");
                }

                results[index] = (partNumber, etag.Trim('"'));
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(tasks);
        return results;
    }

    private async Task CompleteMultipartUploadAsync(
        string completeUrl,
        IReadOnlyList<(int PartNumber, string ETag)> parts,
        CancellationToken ct)
    {
        var xml = BuildCompleteMultipartXml(parts);
        using var request = new HttpRequestMessage(HttpMethod.Post, completeUrl)
        {
            Content = new StringContent(xml, Encoding.UTF8, "application/xml")
        };

        using var response = await _http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException($"Failed to complete Nexus multipart upload ({(int)response.StatusCode}): {body}");
        }
    }

    public static string BuildCompleteMultipartXml(IReadOnlyList<(int PartNumber, string ETag)> parts)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<CompleteMultipartUpload>");
        foreach (var (partNumber, etag) in parts.OrderBy(p => p.PartNumber))
        {
            sb.AppendLine("  <Part>");
            sb.Append("    <PartNumber>").Append(partNumber).AppendLine("</PartNumber>");
            sb.Append("    <ETag>").Append(SecurityElement.Escape(etag)).AppendLine("</ETag>");
            sb.AppendLine("  </Part>");
        }
        sb.Append("</CompleteMultipartUpload>");
        return sb.ToString();
    }

    private async Task FinaliseUploadAsync(string uploadId, string apiKey, CancellationToken ct)
    {
        using var message = CreateV3Request(HttpMethod.Post, $"/uploads/{Uri.EscapeDataString(uploadId)}/finalise", apiKey);
        using var response = await _http.SendAsync(message, ct);
        _ = await ReadJsonOrThrowAsync(response, $"finalise upload '{uploadId}'", ct);
    }

    private async Task<NexusUploadStateResponse> PollUntilAvailableAsync(string uploadId, string apiKey, CancellationToken ct)
    {
        var delay = _options.InitialPollInterval;

        for (var attempt = 0; attempt < _options.MaxPollAttempts; attempt++)
        {
            using var message = CreateV3Request(HttpMethod.Get, $"/uploads/{Uri.EscapeDataString(uploadId)}", apiKey);
            using var response = await _http.SendAsync(message, ct);
            var envelope = await ReadEnvelopeOrThrowAsync<NexusUploadStateResponse>(response, $"poll upload '{uploadId}'", ct);

            if (string.Equals(envelope.Data.State, "available", StringComparison.OrdinalIgnoreCase))
            {
                return envelope.Data;
            }

            if (string.Equals(envelope.Data.State, "failed", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Nexus upload '{uploadId}' failed processing on server.");
            }

            if (attempt + 1 < _options.MaxPollAttempts && delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, ct);
                var nextMs = Math.Min(delay.TotalMilliseconds * 1.5, _options.MaxPollInterval.TotalMilliseconds);
                delay = TimeSpan.FromMilliseconds(nextMs);
            }
        }

        throw new TimeoutException($"Nexus upload '{uploadId}' did not reach state 'available' after {_options.MaxPollAttempts} attempts.");
    }

    private HttpRequestMessage CreateV3Request(HttpMethod method, string relativePath, string? apiKey)
    {
        var request = new HttpRequestMessage(method, $"{_options.V3BaseUrl}{relativePath}");
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            request.Headers.Add("apikey", apiKey);
        }
        request.Headers.Add("Accept", "application/json");
        request.Headers.UserAgent.ParseAdd(_options.UserAgent);
        return request;
    }

    private static async Task<NexusDataEnvelope<T>> ReadEnvelopeOrThrowAsync<T>(HttpResponseMessage response, string operation, CancellationToken ct)
    {
        var text = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Nexus Mods API v3 {operation} failed ({(int)response.StatusCode}): {text}");
        }

        return JsonSerializer.Deserialize<NexusDataEnvelope<T>>(text, JsonOptions)
            ?? throw new InvalidDataException($"Nexus Mods API v3 {operation} returned an empty JSON body.");
    }

    private static async Task<JsonElement> ReadJsonOrThrowAsync(HttpResponseMessage response, string operation, CancellationToken ct)
    {
        var text = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Nexus Mods API v3 {operation} failed ({(int)response.StatusCode}): {text}");
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return JsonDocument.Parse("{}").RootElement.Clone();
        }

        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }
}
