using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using BlrClientUpdate.Protocol;

namespace BlrClientUpdate.Cli;

/// <summary>
/// Thrown when the Client Update Admin API returns a non-success HTTP status or malformed response.
/// </summary>
public sealed class PublisherApiException : Exception
{
    public PublisherApiException(string message, HttpStatusCode statusCode, string? errorCode = null, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        ErrorCode = errorCode;
    }

    public HttpStatusCode StatusCode { get; }

    public string? ErrorCode { get; }
}

/// <summary>
/// Options controlling a full directory scan, delta blob upload, local Ed25519 signing, and release publish operation.
/// </summary>
public sealed record PushDirectoryOptions(
    string LiveDirectory,
    PublisherKeyFile PublisherKey,
    string? Version = null,
    string? Notes = null,
    bool Activate = true,
    LiveScanOptions? ScanOptions = null);

/// <summary>
/// Outcome returned by <see cref="PublisherClient.PushDirectoryAsync(PushDirectoryOptions, TextWriter?, CancellationToken)"/>.
/// </summary>
public sealed record PushResult(
    string Version,
    string KeyFingerprint,
    int FileCount,
    long TotalBytes,
    int TotalUniqueBlobs,
    int UploadedBlobCount,
    int DeduplicatedBlobCount,
    long UploadedBytes,
    bool IsActive,
    SignedReleaseEnvelope Envelope,
    ReleaseSummaryDto ReleaseSummary,
    IReadOnlyList<SkippedRefusedFile> SkippedFiles);

/// <summary>
/// Typed HTTP client for the <c>BlrClientUpdate.Server</c> Admin &amp; Publisher API (<c>/api/admin/*</c>).
/// Safe to construct around either a live <see cref="HttpClient"/> or an in-memory <c>TestServer</c> <see cref="HttpClient"/>.
/// </summary>
public sealed class PublisherClient(HttpClient httpClient)
{
    private const int StreamBufferSize = 64 * 1024;

    private readonly HttpClient _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
    private readonly string? _bearerToken;
    private readonly Uri? _baseUri;

    /// <summary>
    /// Creates a <see cref="PublisherClient"/> that applies per-request bearer authorization and base URL resolution
    /// without mutating <paramref name="httpClient"/> properties.
    /// </summary>
    public PublisherClient(HttpClient httpClient, string? bearerToken, Uri? baseUri = null)
        : this(httpClient)
    {
        _bearerToken = string.IsNullOrWhiteSpace(bearerToken) ? null : bearerToken.Trim();
        _baseUri = baseUri;
    }

    /// <summary>
    /// Queries <c>GET /api/admin/overview</c> for active version, blob store metrics, publisher count, and release summaries.
    /// </summary>
    public async Task<ServerOverviewResponse> GetOverviewAsync(CancellationToken ct = default)
    {
        using HttpRequestMessage request = CreateRequest(HttpMethod.Get, "api/admin/overview");
        using HttpResponseMessage response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        string body = await ReadSuccessStringAsync(request, response, ct).ConfigureAwait(false);
        return DeserializeOrThrow<ServerOverviewResponse>(body, "GET /api/admin/overview");
    }

    /// <summary>
    /// Queries <c>GET /api/admin/releases</c> for published release summaries.
    /// Supports both direct JSON array responses and <c>{ "releases": [...] }</c> envelopes.
    /// </summary>
    public async Task<IReadOnlyList<ReleaseSummaryDto>> GetReleasesAsync(CancellationToken ct = default)
    {
        using HttpRequestMessage request = CreateRequest(HttpMethod.Get, "api/admin/releases");
        using HttpResponseMessage response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            ServerOverviewResponse overview = await GetOverviewAsync(ct).ConfigureAwait(false);
            return overview.Releases ?? [];
        }

        string body = await ReadSuccessStringAsync(request, response, ct).ConfigureAwait(false);
        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                return doc.RootElement.Deserialize<IReadOnlyList<ReleaseSummaryDto>>(ProtocolJson.Options) ?? [];
            }

            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("releases", out JsonElement releasesProp) &&
                releasesProp.ValueKind == JsonValueKind.Array)
            {
                return releasesProp.Deserialize<IReadOnlyList<ReleaseSummaryDto>>(ProtocolJson.Options) ?? [];
            }

            throw new PublisherApiException(
                "Unexpected JSON shape from GET /api/admin/releases.",
                response.StatusCode);
        }
        catch (JsonException ex)
        {
            throw new PublisherApiException(
                $"Malformed JSON from GET /api/admin/releases: {ex.Message}",
                response.StatusCode,
                innerException: ex);
        }
    }

    /// <summary>
    /// Queries <c>POST /api/admin/blobs/missing</c> to determine which SHA-256 blobs are absent on the server.
    /// </summary>
    public async Task<MissingBlobsResponse> GetMissingBlobsAsync(
        IEnumerable<string> sha256Hashes,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sha256Hashes);

        var normalizedHashes = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string hash in sha256Hashes)
        {
            string normalized = Sha256Helper.NormalizeHexSha256(hash);
            if (seen.Add(normalized))
            {
                normalizedHashes.Add(normalized);
            }
        }

        if (normalizedHashes.Count == 0)
        {
            return new MissingBlobsResponse([], 0);
        }

        var payload = new MissingBlobsRequest(normalizedHashes);
        using HttpRequestMessage request = CreateJsonRequest(HttpMethod.Post, "api/admin/blobs/missing", payload);
        using HttpResponseMessage response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        string body = await ReadSuccessStringAsync(request, response, ct).ConfigureAwait(false);
        MissingBlobsResponse parsed = DeserializeOrThrow<MissingBlobsResponse>(body, "POST /api/admin/blobs/missing");
        string[] normalizedMissing = (parsed.Missing ?? [])
            .Select(Sha256Helper.NormalizeHexSha256)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        return parsed with { Missing = normalizedMissing };
    }

    /// <summary>
    /// Streams a local file to <c>PUT /api/admin/blobs/{sha256}</c> as <c>application/octet-stream</c>.
    /// </summary>
    public async Task<BlobUploadResult> UploadBlobAsync(
        string sha256,
        string filePath,
        CancellationToken ct = default)
    {
        string normalizedHash = Sha256Helper.NormalizeHexSha256(sha256);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        var fileInfo = new FileInfo(Path.GetFullPath(filePath));
        if (!fileInfo.Exists)
        {
            throw new FileNotFoundException($"Blob source file not found at '{fileInfo.FullName}'.", fileInfo.FullName);
        }

        await using var fileStream = new FileStream(
            fileInfo.FullName,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            StreamBufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        return await UploadBlobAsync(normalizedHash, fileStream, fileInfo.Length, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Streams <paramref name="content"/> to <c>PUT /api/admin/blobs/{sha256}</c> as <c>application/octet-stream</c>.
    /// </summary>
    public async Task<BlobUploadResult> UploadBlobAsync(
        string sha256,
        Stream content,
        long? contentLength = null,
        CancellationToken ct = default)
    {
        string normalizedHash = Sha256Helper.NormalizeHexSha256(sha256);
        ArgumentNullException.ThrowIfNull(content);

        string endpoint = $"api/admin/blobs/{normalizedHash}";
        using HttpRequestMessage request = CreateRequest(HttpMethod.Put, endpoint);
        var streamContent = new StreamContent(content, StreamBufferSize);
        streamContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

        long? effectiveLength = contentLength ?? (content.CanSeek ? content.Length - content.Position : null);
        if (effectiveLength is >= 0)
        {
            streamContent.Headers.ContentLength = effectiveLength.Value;
        }

        request.Content = streamContent;

        using HttpResponseMessage response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        string body = await ReadSuccessStringAsync(request, response, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(body))
        {
            return new BlobUploadResult(normalizedHash, effectiveLength ?? 0L, AlreadyExisted: false);
        }

        return DeserializeOrThrow<BlobUploadResult>(body, $"PUT /{endpoint}");
    }

    /// <summary>
    /// Publishes a locally signed <see cref="SignedReleaseEnvelope"/> via <c>POST /api/admin/releases</c>.
    /// </summary>
    public Task<ReleaseSummaryDto> PublishReleaseAsync(
        SignedReleaseEnvelope envelope,
        bool activate = true,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        PublishReleaseRequest request = PublishReleaseRequest.FromEnvelope(envelope, activate);
        return PublishReleaseAsync(request, ct);
    }

    /// <summary>
    /// Sends <paramref name="publishRequest"/> to <c>POST /api/admin/releases</c> and returns the published <see cref="ReleaseSummaryDto"/>.
    /// </summary>
    public async Task<ReleaseSummaryDto> PublishReleaseAsync(
        PublishReleaseRequest publishRequest,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(publishRequest);

        using HttpRequestMessage request = CreateJsonRequest(HttpMethod.Post, "api/admin/releases", publishRequest);
        using HttpResponseMessage response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        string body = await ReadSuccessStringAsync(request, response, ct).ConfigureAwait(false);
        return ParseReleaseSummaryFromResponse(body, response.StatusCode, "POST /api/admin/releases");
    }

    /// <summary>
    /// Switches or rolls back the active client release via <c>POST /api/admin/releases/active</c>
    /// and returns the canonical activated version string.
    /// </summary>
    public async Task<string> SetActiveReleaseAsync(string version, CancellationToken ct = default)
    {
        ReleaseVersion parsed = ReleaseVersion.Parse(version?.Trim());
        var payload = new SetActiveReleaseRequest(parsed.Value);

        using HttpRequestMessage request = CreateJsonRequest(HttpMethod.Post, "api/admin/releases/active", payload);
        using HttpResponseMessage response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        string body = await ReadSuccessStringAsync(request, response, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(body))
        {
            return parsed.Value;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("active_version", out JsonElement activeProp) &&
                    activeProp.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(activeProp.GetString()))
                {
                    return activeProp.GetString()!;
                }

                if (doc.RootElement.TryGetProperty("version", out JsonElement verProp) &&
                    verProp.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(verProp.GetString()))
                {
                    return verProp.GetString()!;
                }
            }
        }
        catch (JsonException)
        {
            // Fall back to validated requested version when response is a non-object 2xx acknowledgement.
        }

        return parsed.Value;
    }

    /// <summary>
    /// Scans <paramref name="liveDirectory"/>, queries missing SHA-256 blobs, uploads only new blobs,
    /// signs the canonical manifest locally with <paramref name="publisherKey"/>, and publishes the release.
    /// </summary>
    public Task<PushResult> PushDirectoryAsync(
        string liveDirectory,
        PublisherKeyFile publisherKey,
        string? version = null,
        string? notes = null,
        bool activate = true,
        LiveScanOptions? scanOptions = null,
        TextWriter? progressOutput = null,
        CancellationToken ct = default)
    {
        var options = new PushDirectoryOptions(
            LiveDirectory: liveDirectory,
            PublisherKey: publisherKey,
            Version: version,
            Notes: notes,
            Activate: activate,
            ScanOptions: scanOptions);

        return PushDirectoryAsync(options, progressOutput, ct);
    }

    /// <summary>
    /// Executes the full end-to-end client release push workflow against the Admin API.
    /// </summary>
    public async Task<PushResult> PushDirectoryAsync(
        PushDirectoryOptions options,
        TextWriter? progressOutput = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.LiveDirectory);

        PublisherKeyFile validatedKey = Ed25519Signing.ValidateKeyFile(options.PublisherKey);

        // 1. Resolve target version (explicit --version or auto-increment from GET /api/admin/releases).
        ReleaseVersion targetVersion;
        if (!string.IsNullOrWhiteSpace(options.Version))
        {
            targetVersion = ReleaseVersion.Parse(options.Version.Trim());
        }
        else
        {
            IReadOnlyList<ReleaseSummaryDto> existingReleases = await GetReleasesAsync(ct).ConfigureAwait(false);
            targetVersion = ComputeNextVersion(existingReleases);
        }

        // 2. Scan live source directory.
        LiveScanOptions effectiveScanOptions = options.ScanOptions ?? new LiveScanOptions
        {
            AutoIncludeProxyBlrIni = true
        };

        LiveScanResult scanResult = await LiveTreeScanner.ScanAsync(
                options.LiveDirectory,
                effectiveScanOptions,
                ct)
            .ConfigureAwait(false);

        // Preserve deterministic path order for representative display paths and unique blob queries.
        var uniqueHashes = new List<string>(scanResult.UniqueBlobCount);
        var representativePathByHash = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (ManifestFileEntry entry in scanResult.Files)
        {
            if (representativePathByHash.TryAdd(entry.Sha256, entry.Path))
            {
                uniqueHashes.Add(entry.Sha256);
            }
        }

        // 3. Query missing SHA-256 blobs on the server.
        MissingBlobsResponse missingResponse = await GetMissingBlobsAsync(uniqueHashes, ct).ConfigureAwait(false);
        var missingSet = new HashSet<string>(missingResponse.Missing, StringComparer.Ordinal);
        string[] orderedMissing = uniqueHashes.Where(missingSet.Contains).ToArray();

        // Also include any hash reported by server that wasn't in uniqueHashes if present in BlobsBySha256.
        if (orderedMissing.Length < missingSet.Count)
        {
            orderedMissing = orderedMissing
                .Concat(missingSet.Where(h => !representativePathByHash.ContainsKey(h) && scanResult.BlobsBySha256.ContainsKey(h)))
                .ToArray();
        }

        // 4. Stream ONLY missing blobs via PUT /api/admin/blobs/{sha256}.
        long uploadedBytes = 0;
        for (int idx = 0; idx < orderedMissing.Length; idx++)
        {
            ct.ThrowIfCancellationRequested();
            string sha256 = orderedMissing[idx];
            if (!scanResult.BlobsBySha256.TryGetValue(sha256, out FileInfo? blobFile))
            {
                throw new InvalidOperationException(
                    $"Server requested missing blob '{sha256}', which was not found in local scan map.");
            }

            string displayPath = representativePathByHash.GetValueOrDefault(sha256, blobFile.Name);
            if (progressOutput is not null)
            {
                await progressOutput.WriteLineAsync(
                        $"[{idx + 1}/{orderedMissing.Length}] Uploading {displayPath} ({FormatByteSize(blobFile.Length)})")
                    .ConfigureAwait(false);
            }

            await UploadBlobAsync(sha256, blobFile.FullName, ct).ConfigureAwait(false);
            uploadedBytes += blobFile.Length;
        }

        int uploadedCount = orderedMissing.Length;
        int deduplicatedCount = Math.Max(0, scanResult.UniqueBlobCount - uploadedCount);

        // 5. Build, sign, and locally verify canonical manifest + SignedReleaseEnvelope.
        SignedReleaseEnvelope envelope = ManifestSerializer.CreateSignedEnvelope(
            targetVersion.Value,
            scanResult.Files,
            validatedKey,
            options.Notes);

        ManifestVerifier.VerifyAndParse(envelope, validatedKey.PublicKey);

        // 6. Publish signed release manifest to Admin API.
        ReleaseSummaryDto rawPublished = await PublishReleaseAsync(envelope, options.Activate, ct)
            .ConfigureAwait(false);

        ReleaseSummaryDto publishedSummary = rawPublished with
        {
            Version = string.IsNullOrWhiteSpace(rawPublished.Version) ? envelope.Version : rawPublished.Version,
            Notes = rawPublished.Notes ?? envelope.Notes,
            PublishedAt = string.IsNullOrWhiteSpace(rawPublished.PublishedAt) ? envelope.PublishedAt : rawPublished.PublishedAt,
            PublishedBy = rawPublished.PublishedBy ?? string.Empty,
            KeyFingerprint = string.IsNullOrWhiteSpace(rawPublished.KeyFingerprint)
                ? envelope.Signature.KeyFingerprint
                : rawPublished.KeyFingerprint,
            FileCount = rawPublished.FileCount > 0 ? rawPublished.FileCount : scanResult.Files.Count,
            TotalBytes = rawPublished.TotalBytes > 0 ? rawPublished.TotalBytes : scanResult.TotalBytes
        };

        return new PushResult(
            Version: publishedSummary.Version,
            KeyFingerprint: envelope.Signature.KeyFingerprint,
            FileCount: scanResult.Files.Count,
            TotalBytes: scanResult.TotalBytes,
            TotalUniqueBlobs: scanResult.UniqueBlobCount,
            UploadedBlobCount: uploadedCount,
            DeduplicatedBlobCount: deduplicatedCount,
            UploadedBytes: uploadedBytes,
            IsActive: publishedSummary.IsActive,
            Envelope: envelope,
            ReleaseSummary: publishedSummary,
            SkippedFiles: scanResult.SkippedFiles);
    }

    /// <summary>
    /// Computes the next monotonic <see cref="ReleaseVersion"/> (<c>highest.Next()</c>,
    /// or <c>v140-build-v1.0.1</c> when no releases exist yet). Beta releases are ignored: a beta needs an explicit version.
    /// </summary>
    public static ReleaseVersion ComputeNextVersion(IEnumerable<ReleaseSummaryDto>? existingReleases)
    {
        ReleaseVersion? highest = null;
        if (existingReleases is not null)
        {
            foreach (ReleaseSummaryDto release in existingReleases)
            {
                if (ReleaseVersion.TryParse(release.Version, out ReleaseVersion? parsed) &&
                    !parsed.IsBeta &&
                    (highest is null || parsed > highest))
                {
                    highest = parsed;
                }
            }
        }

        return highest is null
            ? ReleaseVersion.FromRevision(1)
            : highest.Next();
    }

    internal static string FormatByteSize(long bytes)
    {
        if (bytes < 1024)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes} B");
        }

        if (bytes < 1024 * 1024)
        {
            double kib = bytes / 1024.0;
            return string.Create(CultureInfo.InvariantCulture, $"{kib:F1} KiB");
        }

        double mib = bytes / (1024.0 * 1024.0);
        return string.Create(CultureInfo.InvariantCulture, $"{mib:F2} MiB");
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string relativeEndpoint)
    {
        Uri requestUri = BuildEndpointUri(relativeEndpoint);
        var request = new HttpRequestMessage(method, requestUri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (_bearerToken is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _bearerToken);
        }

        if (_httpClient.DefaultRequestHeaders.UserAgent.Count == 0)
        {
            request.Headers.TryAddWithoutValidation("User-Agent", BlrConstants.UserAgent);
        }

        return request;
    }

    private HttpRequestMessage CreateJsonRequest<T>(HttpMethod method, string relativeEndpoint, T payload)
    {
        HttpRequestMessage request = CreateRequest(method, relativeEndpoint);
        string json = JsonSerializer.Serialize(payload, ProtocolJson.Options);
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        return request;
    }

    private Uri BuildEndpointUri(string relativeEndpoint)
    {
        string trimmedRelative = relativeEndpoint.TrimStart('/');
        Uri? effectiveBase = _baseUri ?? _httpClient.BaseAddress;
        if (effectiveBase is null)
        {
            throw new InvalidOperationException(
                "PublisherClient requires either an explicit baseUri or HttpClient.BaseAddress to be configured.");
        }

        string baseText = effectiveBase.AbsoluteUri;
        if (!baseText.EndsWith('/'))
        {
            effectiveBase = new Uri(baseText + "/", UriKind.Absolute);
        }

        return new Uri(effectiveBase, trimmedRelative);
    }

    private static async Task<string> ReadSuccessStringAsync(
        HttpRequestMessage request,
        HttpResponseMessage response,
        CancellationToken ct)
    {
        string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (response.IsSuccessStatusCode)
        {
            return body;
        }

        string? apiError = null;
        string? apiCode = null;
        if (!string.IsNullOrWhiteSpace(body) && !LooksLikeHtml(body))
        {
            try
            {
                ApiErrorResponse? parsedErr = JsonSerializer.Deserialize<ApiErrorResponse>(body, ProtocolJson.Options);
                if (!string.IsNullOrWhiteSpace(parsedErr?.Error))
                {
                    apiError = parsedErr.Error.Trim();
                    apiCode = parsedErr.Code;
                }
                else
                {
                    using JsonDocument doc = JsonDocument.Parse(body);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        if (doc.RootElement.TryGetProperty("detail", out JsonElement detail) &&
                            detail.ValueKind == JsonValueKind.String)
                        {
                            apiError = detail.GetString()?.Trim();
                        }
                        else if (doc.RootElement.TryGetProperty("title", out JsonElement title) &&
                                 title.ValueKind == JsonValueKind.String)
                        {
                            apiError = title.GetString()?.Trim();
                        }
                    }
                }
            }
            catch (JsonException)
            {
                string compact = CollapseSingleLine(body, maxLength: 240);
                if (!string.IsNullOrEmpty(compact))
                {
                    apiError = compact;
                }
            }
        }

        string endpointDisplay = request.RequestUri?.PathAndQuery ?? "<unknown>";
        int numericCode = (int)response.StatusCode;
        string message = !string.IsNullOrEmpty(apiError)
            ? $"Admin API {request.Method} {endpointDisplay} failed ({numericCode} {response.ReasonPhrase}): {apiError}"
            : $"Admin API {request.Method} {endpointDisplay} failed ({numericCode} {response.ReasonPhrase}).";

        throw new PublisherApiException(message, response.StatusCode, apiCode);
    }

    private static T DeserializeOrThrow<T>(string json, string endpointLabel)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new PublisherApiException(
                $"Empty JSON response from {endpointLabel}.",
                HttpStatusCode.OK);
        }

        try
        {
            return JsonSerializer.Deserialize<T>(json, ProtocolJson.Options)
                   ?? throw new PublisherApiException(
                       $"Null JSON response from {endpointLabel}.",
                       HttpStatusCode.OK);
        }
        catch (JsonException ex)
        {
            throw new PublisherApiException(
                $"Malformed JSON response from {endpointLabel}: {ex.Message}",
                HttpStatusCode.OK,
                innerException: ex);
        }
    }

    private static ReleaseSummaryDto ParseReleaseSummaryFromResponse(
        string json,
        HttpStatusCode statusCode,
        string endpointLabel)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new PublisherApiException($"Empty JSON response from {endpointLabel}.", statusCode);
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("envelope", out _))
            {
                ReleaseDetailDto detail = doc.RootElement.Deserialize<ReleaseDetailDto>(ProtocolJson.Options)
                                          ?? throw new PublisherApiException($"Null detail JSON from {endpointLabel}.", statusCode);
                return new ReleaseSummaryDto(
                    Version: detail.Version,
                    Notes: detail.Notes,
                    BuiltAt: detail.BuiltAt,
                    PublishedAt: detail.PublishedAt,
                    PublishedBy: detail.PublishedBy,
                    KeyFingerprint: detail.Envelope.Signature.KeyFingerprint,
                    FileCount: detail.Envelope.Files.Count,
                    TotalBytes: detail.TotalBytes,
                    IsActive: detail.IsActive);
            }

            return doc.RootElement.Deserialize<ReleaseSummaryDto>(ProtocolJson.Options)
                   ?? throw new PublisherApiException($"Null summary JSON from {endpointLabel}.", statusCode);
        }
        catch (JsonException ex)
        {
            throw new PublisherApiException(
                $"Malformed JSON response from {endpointLabel}: {ex.Message}",
                statusCode,
                innerException: ex);
        }
    }

    private static bool LooksLikeHtml(string text)
    {
        ReadOnlySpan<char> trimmed = text.AsSpan().TrimStart();
        return trimmed.StartsWith("<!DOCTYPE", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("<html", StringComparison.OrdinalIgnoreCase);
    }

    private static string CollapseSingleLine(string text, int maxLength)
    {
        var sb = new StringBuilder(Math.Min(text.Length, maxLength));
        bool lastWasSpace = false;
        foreach (char ch in text.AsSpan().Trim())
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!lastWasSpace)
                {
                    sb.Append(' ');
                    lastWasSpace = true;
                }
            }
            else if (!char.IsControl(ch))
            {
                sb.Append(ch);
                lastWasSpace = false;
            }

            if (sb.Length >= maxLength)
            {
                sb.Append("...");
                break;
            }
        }

        return sb.ToString();
    }
}
