using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BlrClientUpdate.Protocol;

namespace BlrClientUpdate.Launcher;

/// <summary>
/// High-level outcome of checking the Client Update Server against a local <c>Live</c> directory.
/// </summary>
public enum ClientCheckStatus
{
    NoServerConfigured,
    ServerUnreachable,
    NoReleasePublished,
    UpToDate,
    UpdateAvailable
}

/// <summary>Which releases a check accepts. See <see cref="ReleaseVersion.IsBeta"/>.</summary>
public enum ReleaseTrack
{
    Any,
    Live,
    Beta
}

/// <summary>
/// Raised when checking or applying a client delta update fails due to HTTP, blob hash/size, or filesystem errors.
/// </summary>
public class ClientUpdateException : Exception
{
    public ClientUpdateException(string message)
        : base(message)
    {
    }

    public ClientUpdateException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Raised when a target game file (such as <c>Binaries/Win32/dinput8.dll</c>) is locked by a running process.
/// </summary>
public sealed class LockedFileException : ClientUpdateException
{
    public LockedFileException(string relativePath, string message, Exception? innerException = null)
        : base(message, innerException!)
    {
        RelativePath = relativePath;
    }

    public string RelativePath { get; }
}

/// <summary>
/// Result returned by <see cref="ClientPatchService.CheckForUpdatesAsync"/> and <see cref="ClientPatchService.ApplyDeltaUpdateAsync"/>.
/// </summary>
public sealed record ClientCheckResult(
    ClientCheckStatus Status,
    string Version,
    string Notes,
    string Message,
    IReadOnlyList<FileInspectionItem> Items,
    bool NeedsUpdate,
    SignedReleaseEnvelope? Envelope = null,
    ClientReleaseManifest? Manifest = null)
{
    /// <summary>Files that an earlier beta release added and that this release does not have. Applying it removes them.</summary>
    public IReadOnlyList<string> LeftoverBetaFiles { get; init; } = [];

    public int FilesToDownloadCount => Items.Count(static i => i.NeedsDownload);

    public long TotalBytesToDownload => Items.Where(static i => i.NeedsDownload).Sum(static i => i.Size);
}

/// <summary>
/// Byte-accurate delta update progress report emitted by <see cref="ClientPatchService.ApplyDeltaUpdateAsync"/>.
/// </summary>
public sealed record UpdateProgressReport(
    long DownloadedBytes,
    long TotalBytesToDownload,
    int CurrentFileIndex,
    int TotalFilesToDownload,
    string CurrentRelativePath,
    string StatusText)
{
    public double Fraction =>
        TotalBytesToDownload > 0
            ? Math.Clamp((double)DownloadedBytes / TotalBytesToDownload, 0.0, 1.0)
            : 1.0;
}

/// <summary>
/// Formats byte counts into compact human-readable strings (B, KB, MB, GB).
/// </summary>
public static class FileSizeFormatter
{
    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024L)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes} B");
        }

        if (bytes < 1024L * 1024L)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:F1} KB");
        }

        if (bytes < 1024L * 1024L * 1024L)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0):F1} MB");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB");
    }

    public static string FormatProgressPair(long downloadedBytes, long totalBytes)
    {
        if (totalBytes >= 1024L * 1024L)
        {
            double dlMb = downloadedBytes / (1024.0 * 1024.0);
            double totalMb = totalBytes / (1024.0 * 1024.0);
            return string.Create(CultureInfo.InvariantCulture, $"{dlMb:F1} / {totalMb:F1} MB");
        }

        if (totalBytes >= 1024L)
        {
            double dlKb = downloadedBytes / 1024.0;
            double totalKb = totalBytes / 1024.0;
            return string.Create(CultureInfo.InvariantCulture, $"{dlKb:F1} / {totalKb:F1} KB");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{downloadedBytes} / {totalBytes} B");
    }
}

/// <summary>
/// UI-independent client update engine that fetches Ed25519-signed manifests from the Public Player API,
/// inspects local <c>Live</c> files, performs pre-flight file-lock checks, and downloads missing/outdated blobs atomically.
/// </summary>
public sealed class ClientPatchService : IDisposable
{
    private const int MaxManifestBytes = 4 * 1024 * 1024;
    private const int DownloadBufferBytes = 64 * 1024;
    private static readonly TimeSpan DefaultManifestTimeout = TimeSpan.FromSeconds(20);

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly StockExePin _stockExePin;

    public ClientPatchService(HttpClient? httpClient = null, StockExePin? stockExePin = null)
    {
        _stockExePin = stockExePin ?? StockExePin.Default;

        if (httpClient is not null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                ConnectTimeout = TimeSpan.FromSeconds(10),
                AutomaticDecompression = DecompressionMethods.None
            };

            _httpClient = new HttpClient(handler, disposeHandler: true)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(BlrConstants.UserAgent);
            _ownsHttpClient = true;
        }
    }

    /// <summary>
    /// Fetches <c>GET {updateUrl}/v1/manifest</c>, verifies its Ed25519 signature against <paramref name="pinnedPublicKey"/>,
    /// and inspects all tracked files inside <paramref name="liveRoot"/>. A release of another track than
    /// <paramref name="track"/> is refused.
    /// </summary>
    public async Task<ClientCheckResult> CheckForUpdatesAsync(
        string updateUrl,
        string liveRoot,
        string pinnedPublicKey,
        ReleaseTrack track = ReleaseTrack.Any,
        CancellationToken ct = default)
    {
        string trimmedUrl = (updateUrl ?? string.Empty).Trim().TrimEnd('/');
        if (trimmedUrl.Length == 0)
        {
            return new ClientCheckResult(
                Status: ClientCheckStatus.NoServerConfigured,
                Version: string.Empty,
                Notes: string.Empty,
                Message: "No update server configured. Open Settings... to set an Update Server URL.",
                Items: [],
                NeedsUpdate: false);
        }

        Uri manifestUri = BuildEndpointUri(trimmedUrl, "/v1/manifest");
        string effectiveKey = ResolvePinnedKey(pinnedPublicKey);

        using var request = new HttpRequestMessage(HttpMethod.Get, manifestUri);
        ApplyStandardHeaders(request, acceptJson: true);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(DefaultManifestTimeout);

        HttpResponseMessage response;
        try
        {
            response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ClientCheckResult(
                Status: ClientCheckStatus.ServerUnreachable,
                Version: string.Empty,
                Notes: string.Empty,
                Message: "Update server timed out (offline play remains available).",
                Items: [],
                NeedsUpdate: false);
        }
        catch (HttpRequestException ex)
        {
            return new ClientCheckResult(
                Status: ClientCheckStatus.ServerUnreachable,
                Version: string.Empty,
                Notes: string.Empty,
                Message: $"Update server unreachable: {ex.Message}",
                Items: [],
                NeedsUpdate: false);
        }

        using (response)
        {
            if (IsRedirectStatusCode(response.StatusCode))
            {
                throw new ClientUpdateException(
                    $"Update server returned disallowed HTTP redirect ({(int)response.StatusCode}).");
            }

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return new ClientCheckResult(
                    Status: ClientCheckStatus.NoReleasePublished,
                    Version: string.Empty,
                    Notes: string.Empty,
                    Message: "No client release published on server yet.",
                    Items: [],
                    NeedsUpdate: false);
            }

            if (!response.IsSuccessStatusCode)
            {
                string serverError = await TryReadApiErrorAsync(response, timeoutCts.Token).ConfigureAwait(false);
                throw new ClientUpdateException(serverError);
            }

            string envelopeJson;
            try
            {
                envelopeJson = await ReadBoundedUtf8Async(response.Content, MaxManifestBytes, timeoutCts.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return new ClientCheckResult(
                    Status: ClientCheckStatus.ServerUnreachable,
                    Version: string.Empty,
                    Notes: string.Empty,
                    Message: "Update server timed out while reading manifest.",
                    Items: [],
                    NeedsUpdate: false);
            }
            catch (HttpRequestException ex)
            {
                return new ClientCheckResult(
                    Status: ClientCheckStatus.ServerUnreachable,
                    Version: string.Empty,
                    Notes: string.Empty,
                    Message: $"Update server connection lost: {ex.Message}",
                    Items: [],
                    NeedsUpdate: false);
            }

            (SignedReleaseEnvelope envelope, ClientReleaseManifest manifest) =
                ManifestVerifier.VerifyAndParseJson(envelopeJson, effectiveKey);

            bool isBeta = ReleaseVersion.Parse(manifest.Version).IsBeta;
            if (track != ReleaseTrack.Any && isBeta != (track == ReleaseTrack.Beta))
            {
                throw new ClientUpdateException(
                    $"The update server offers {manifest.Version}, which is {(isBeta ? "a beta" : "not a beta")} release. Nothing was changed.");
            }

            IReadOnlyList<FileInspectionItem> items = await InstallInspector
                .InspectAsync(liveRoot, manifest.Files, ct)
                .ConfigureAwait(false);

            int pendingCount = items.Count(static i => i.NeedsDownload);
            long pendingBytes = items.Where(static i => i.NeedsDownload).Sum(static i => i.Size);
            IReadOnlyList<string> leftovers = await BetaFileRecord
                .FindLeftoversAsync(liveRoot, manifest.Files, ct)
                .ConfigureAwait(false);
            bool needsUpdate = pendingCount > 0 || leftovers.Count > 0;

            string summaryMessage = needsUpdate
                ? $"{pendingCount} of {items.Count} file(s) require update ({FileSizeFormatter.FormatBytes(pendingBytes)})." +
                  (leftovers.Count > 0 ? $" {leftovers.Count} old beta file(s) will be removed." : string.Empty)
                : $"Up to date — all {items.Count} tracked file(s) match {manifest.Version}.";

            return new ClientCheckResult(
                Status: needsUpdate ? ClientCheckStatus.UpdateAvailable : ClientCheckStatus.UpToDate,
                Version: manifest.Version,
                Notes: manifest.Notes,
                Message: summaryMessage,
                Items: items,
                NeedsUpdate: needsUpdate,
                Envelope: envelope,
                Manifest: manifest)
            {
                LeftoverBetaFiles = leftovers
            };
        }
    }

    /// <summary>
    /// Re-verifies stock <c>BLR.exe</c>, performs a pre-flight <see cref="FileShare.None"/> lock check on existing
    /// target files, streams only <c>NeedsDownload</c> blobs to <c>.partial</c> files with strict byte-length and
    /// SHA-256 verification, atomically moves them into place, and re-inspects the <c>Live</c> tree.
    /// Files that an earlier beta release added and that this release does not have are removed, see <see cref="BetaFileRecord"/>.
    /// </summary>
    public async Task<ClientCheckResult> ApplyDeltaUpdateAsync(
        string updateUrl,
        string liveRoot,
        ClientCheckResult checkResult,
        string pinnedPublicKey,
        IProgress<UpdateProgressReport>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(checkResult);

        string trimmedUrl = (updateUrl ?? string.Empty).Trim().TrimEnd('/');
        if (trimmedUrl.Length == 0)
        {
            throw new ClientUpdateException("Update Server URL is not configured.");
        }

        // 1. Re-verify untouched stock v1.40 BLR.exe before touching any file on disk.
        string verifiedLiveRoot = await StockExeVerifier
            .VerifyStockExeAsync(
                liveRoot,
                expectedSize: _stockExePin.Size,
                expectedSha256: _stockExePin.Sha256,
                cancellationToken: ct)
            .ConfigureAwait(false);

        string effectiveKey = ResolvePinnedKey(pinnedPublicKey);
        List<FileInspectionItem> toDownload = checkResult.Items
            .Where(static i => i.NeedsDownload)
            .ToList();

        ClientReleaseManifest? verifiedManifest = null;
        if (checkResult.Envelope is not null)
        {
            verifiedManifest = ManifestVerifier.VerifyAndParse(checkResult.Envelope, effectiveKey);
        }
        else if (toDownload.Count > 0)
        {
            throw new ManifestVerificationException(
                "Cannot apply delta update without a signed release manifest envelope.");
        }

        Dictionary<string, ManifestFileEntry>? verifiedFilesByPath = verifiedManifest is not null
            ? verifiedManifest.Files.ToDictionary(static f => f.Path, StringComparer.Ordinal)
            : null;

        // Validate allowlist, hash metadata, and membership in the verified manifest for every item up front.
        var destinationByPath = new Dictionary<string, string>(toDownload.Count, StringComparer.Ordinal);
        foreach (FileInspectionItem item in toDownload)
        {
            if (item.Size < 0)
            {
                throw new ManifestVerificationException($"File '{item.Path}' has invalid negative size {item.Size}.");
            }

            if (!Sha256Helper.IsValidHexSha256(item.Sha256, allowUppercase: false))
            {
                throw new ManifestVerificationException($"File '{item.Path}' has invalid SHA-256 '{item.Sha256}'.");
            }

            if (!AllowlistRules.IsValidInstallMode(item.InstallMode))
            {
                throw new ManifestVerificationException($"File '{item.Path}' has invalid install_mode '{item.InstallMode}'.");
            }

            if (verifiedFilesByPath is null ||
                !verifiedFilesByPath.TryGetValue(item.Path, out ManifestFileEntry? manifestEntry))
            {
                throw new ManifestVerificationException(
                    $"File '{item.Path}' is not listed in the verified signed release manifest.");
            }

            if (item.Size != manifestEntry.Size ||
                !string.Equals(item.Sha256, manifestEntry.Sha256, StringComparison.Ordinal) ||
                !string.Equals(item.InstallMode, manifestEntry.InstallMode, StringComparison.Ordinal))
            {
                throw new ManifestVerificationException(
                    $"File '{item.Path}' metadata does not match the verified signed release manifest.");
            }

            destinationByPath[item.Path] = AllowlistRules.ResolveSafeDestination(verifiedLiveRoot, item.Path);
        }

        // 2. Pre-flight lock check before downloading or creating any .partial files.
        // Check Binaries/Win32/dinput8.dll first if present so running BLR.exe reports dinput8.dll immediately.
        IEnumerable<FileInspectionItem> lockCheckOrder = toDownload
            .OrderByDescending(static i => string.Equals(i.Path, BlrConstants.Dinput8RelativePath, StringComparison.OrdinalIgnoreCase));

        foreach (FileInspectionItem item in lockCheckOrder)
        {
            ct.ThrowIfCancellationRequested();
            string destPath = destinationByPath[item.Path];
            EnsureFileNotLockedIfPresent(destPath, item.Path);
        }

        IReadOnlyList<string> leftovers = verifiedManifest is null
            ? []
            : await BetaFileRecord.FindLeftoversAsync(verifiedLiveRoot, verifiedManifest.Files, ct).ConfigureAwait(false);
        foreach (string path in leftovers)
        {
            EnsureFileNotLockedIfPresent(AllowlistRules.ResolveSafeDestination(verifiedLiveRoot, path), path);
        }

        // Record what a beta release adds before the first file is written, so an interrupted update is covered too.
        Dictionary<string, List<string>> betaFiles = BetaFileRecord.Load(verifiedLiveRoot);
        bool isBetaRelease = verifiedManifest is not null && ReleaseVersion.Parse(verifiedManifest.Version).IsBeta;
        if (isBetaRelease)
        {
            foreach (FileInspectionItem item in toDownload)
            {
                if (betaFiles.TryGetValue(item.Path, out List<string>? hashes))
                {
                    if (!hashes.Contains(item.Sha256))
                    {
                        hashes.Add(item.Sha256);
                    }
                }
                else if (!File.Exists(destinationByPath[item.Path]))
                {
                    betaFiles[item.Path] = [item.Sha256];
                }
            }

            SaveBetaRecord(verifiedLiveRoot, betaFiles);
        }

        long totalBytes = toDownload.Sum(static i => i.Size);
        long completedBytes = 0;

        // 3. Stream each required blob into <dest>.partial, verify exact byte count and SHA-256, and move atomically.
        for (int i = 0; i < toDownload.Count; i++)
        {
            ct.ThrowIfCancellationRequested();

            FileInspectionItem item = toDownload[i];
            int fileNumber = i + 1;
            string destPath = destinationByPath[item.Path];
            string partialPath = destPath + ".partial";

            string? parentDir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            ReportDownloadProgress(progress, completedBytes, totalBytes, fileNumber, toDownload.Count, item.Path);

            try
            {
                if (string.Equals(item.InstallMode, BlrConstants.InstallModeIfMissing, StringComparison.Ordinal) &&
                    File.Exists(destPath))
                {
                    // Preserve user file created after initial check for if_missing entries.
                    completedBytes += item.Size;
                    ReportDownloadProgress(progress, completedBytes, totalBytes, fileNumber, toDownload.Count, item.Path);
                    continue;
                }

                await DownloadAndVerifyBlobToPartialAsync(
                        trimmedUrl,
                        item,
                        partialPath,
                        completedBytes,
                        totalBytes,
                        fileNumber,
                        toDownload.Count,
                        progress,
                        ct)
                    .ConfigureAwait(false);

                try
                {
                    File.Move(partialPath, destPath, overwrite: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw CreateLockedOrIoException(item.Path, ex);
                }

                completedBytes += item.Size;
                ReportDownloadProgress(progress, completedBytes, totalBytes, fileNumber, toDownload.Count, item.Path);
            }
            finally
            {
                TryDeletePartial(partialPath);
            }
        }

        // 4. Re-inspect all manifest files on disk to confirm 0 files still require download.
        IReadOnlyList<ManifestFileEntry> manifestFiles = verifiedManifest?.Files
            ?? checkResult.Manifest?.Files
            ?? checkResult.Items
                .Select(static i => new ManifestFileEntry(i.Path, i.Size, i.Sha256, i.InstallMode))
                .ToArray();

        IReadOnlyList<FileInspectionItem> verifiedItems = await InstallInspector
            .InspectAsync(verifiedLiveRoot, manifestFiles, ct)
            .ConfigureAwait(false);

        int remaining = verifiedItems.Count(static i => i.NeedsDownload);
        if (remaining > 0)
        {
            throw new ClientUpdateException(
                $"Post-update verification failed: {remaining} file(s) still do not match release '{checkResult.Version}'.");
        }

        // 5. Remove what an earlier beta added, and forget it. Any release except a beta ends the record.
        foreach (string path in leftovers)
        {
            try
            {
                BetaFileRecord.Delete(verifiedLiveRoot, path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw CreateLockedOrIoException(path, ex);
            }

            betaFiles.Remove(path);
        }

        if (betaFiles.Count > 0 && !isBetaRelease && verifiedManifest is not null)
        {
            betaFiles.Clear();
        }

        if (verifiedManifest is not null)
        {
            SaveBetaRecord(verifiedLiveRoot, betaFiles);
        }

        string doneText = string.IsNullOrEmpty(checkResult.Version)
            ? $"Update complete ({toDownload.Count} file(s) updated)."
            : $"Updated to {checkResult.Version} ({toDownload.Count} file(s), {FileSizeFormatter.FormatBytes(totalBytes)}).";

        progress?.Report(new UpdateProgressReport(
            DownloadedBytes: totalBytes,
            TotalBytesToDownload: totalBytes,
            CurrentFileIndex: toDownload.Count,
            TotalFilesToDownload: toDownload.Count,
            CurrentRelativePath: string.Empty,
            StatusText: doneText));

        return new ClientCheckResult(
            Status: ClientCheckStatus.UpToDate,
            Version: checkResult.Version,
            Notes: checkResult.Notes,
            Message: doneText,
            Items: verifiedItems,
            NeedsUpdate: false,
            Envelope: checkResult.Envelope,
            Manifest: checkResult.Manifest);
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    private async Task DownloadAndVerifyBlobToPartialAsync(
        string baseUrl,
        FileInspectionItem item,
        string partialPath,
        long completedBytesBeforeFile,
        long totalBytesToDownload,
        int fileNumber,
        int totalFiles,
        IProgress<UpdateProgressReport>? progress,
        CancellationToken ct)
    {
        Uri blobUri = BuildEndpointUri(baseUrl, $"/v1/blobs/{item.Sha256.ToLowerInvariant()}");
        using var request = new HttpRequestMessage(HttpMethod.Get, blobUri);
        ApplyStandardHeaders(request, acceptJson: false);

        HttpResponseMessage response;
        try
        {
            response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new ClientUpdateException(
                $"Failed to download '{item.Path}' from update server: {ex.Message}",
                ex);
        }

        using (response)
        {
            if (IsRedirectStatusCode(response.StatusCode))
            {
                throw new ClientUpdateException(
                    $"Update server returned disallowed HTTP redirect ({(int)response.StatusCode}) for '{item.Path}'.");
            }

            if (!response.IsSuccessStatusCode)
            {
                string serverError = await TryReadApiErrorAsync(response, ct).ConfigureAwait(false);
                throw new ClientUpdateException($"Failed to download '{item.Path}': {serverError}");
            }

            if (response.Content.Headers.ContentLength is long contentLength && contentLength != item.Size)
            {
                throw new ClientUpdateException(
                    $"Blob Content-Length mismatch for '{item.Path}': expected {item.Size} bytes, server reported {contentLength} bytes.");
            }

            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long fileBytesWritten = 0;
            byte[] buffer = new byte[DownloadBufferBytes];

            await using (Stream networkStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var fileStream = new FileStream(
                partialPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                DownloadBufferBytes,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                while (true)
                {
                    int read;
                    try
                    {
                        read = await networkStream.ReadAsync(buffer, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is HttpRequestException or IOException && !ct.IsCancellationRequested)
                    {
                        throw new ClientUpdateException(
                            $"Network stream interrupted while downloading '{item.Path}': {ex.Message}",
                            ex);
                    }

                    if (read == 0)
                    {
                        break;
                    }

                    if (fileBytesWritten + read > item.Size)
                    {
                        throw new ClientUpdateException(
                            $"Downloaded stream for '{item.Path}' exceeded expected size of {item.Size} bytes.");
                    }

                    ReadOnlyMemory<byte> chunk = buffer.AsMemory(0, read);
                    hasher.AppendData(chunk.Span);
                    await fileStream.WriteAsync(chunk, ct).ConfigureAwait(false);
                    fileBytesWritten += read;

                    ReportDownloadProgress(
                        progress,
                        completedBytesBeforeFile + fileBytesWritten,
                        totalBytesToDownload,
                        fileNumber,
                        totalFiles,
                        item.Path);
                }

                await fileStream.FlushAsync(ct).ConfigureAwait(false);
            }

            if (fileBytesWritten != item.Size)
            {
                throw new ClientUpdateException(
                    $"Downloaded blob for '{item.Path}' was truncated: expected {item.Size} bytes, received {fileBytesWritten} bytes.");
            }

            string actualSha256 = Convert.ToHexStringLower(hasher.GetHashAndReset());
            if (!Sha256Helper.FixedTimeEqualsHex(actualSha256, item.Sha256))
            {
                throw new ClientUpdateException(
                    $"SHA-256 verification failed for '{item.Path}': expected {item.Sha256}, got {actualSha256}.");
            }
        }
    }

    private static void SaveBetaRecord(string liveRoot, Dictionary<string, List<string>> betaFiles)
    {
        try
        {
            BetaFileRecord.Save(liveRoot, betaFiles);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ClientUpdateException($"Could not write '{BetaFileRecord.FileName}' in the game folder: {ex.Message}", ex);
        }
    }

    private static void EnsureFileNotLockedIfPresent(string destPath, string relativePath)
    {
        if (!File.Exists(destPath))
        {
            return;
        }

        try
        {
            using var probe = new FileStream(destPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex)
        {
            throw new LockedFileException(
                relativePath,
                $"{relativePath} is in use. Close Blacklight: Retribution and try again.",
                ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            var attrs = File.GetAttributes(destPath);
            if ((attrs & FileAttributes.ReadOnly) != 0)
            {
                throw new ClientUpdateException(
                    $"'{relativePath}' is marked read-only on disk and cannot be updated.",
                    ex);
            }

            throw new LockedFileException(
                relativePath,
                $"{relativePath} is in use. Close Blacklight: Retribution and try again.",
                ex);
        }
    }

    private static Exception CreateLockedOrIoException(string relativePath, Exception ex)
    {
        if (ex is IOException)
        {
            return new LockedFileException(
                relativePath,
                $"{relativePath} is in use. Close Blacklight: Retribution and try again.",
                ex);
        }

        return new ClientUpdateException($"Could not write '{relativePath}': {ex.Message}", ex);
    }

    private static void ReportDownloadProgress(
        IProgress<UpdateProgressReport>? progress,
        long downloadedBytes,
        long totalBytes,
        int fileIndex,
        int totalFiles,
        string relativePath)
    {
        if (progress is null)
        {
            return;
        }

        string bytePair = FileSizeFormatter.FormatProgressPair(downloadedBytes, totalBytes);
        string status = $"Downloading {fileIndex}/{totalFiles}: {relativePath} ({bytePair})";
        progress.Report(new UpdateProgressReport(
            DownloadedBytes: downloadedBytes,
            TotalBytesToDownload: totalBytes,
            CurrentFileIndex: fileIndex,
            TotalFilesToDownload: totalFiles,
            CurrentRelativePath: relativePath,
            StatusText: status));
    }

    private static Uri BuildEndpointUri(string baseUrl, string relativeEndpoint)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out Uri? baseUri) ||
            (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ClientUpdateException(
                $"Invalid Update Server URL '{baseUrl}'. Expected an http:// or https:// URL.");
        }

        string combined = baseUrl.TrimEnd('/') + relativeEndpoint;
        if (!Uri.TryCreate(combined, UriKind.Absolute, out Uri? endpointUri))
        {
            throw new ClientUpdateException($"Invalid endpoint URL '{combined}'.");
        }

        return endpointUri;
    }

    private static string ResolvePinnedKey(string? pinnedPublicKey) =>
        string.IsNullOrWhiteSpace(pinnedPublicKey)
            ? LauncherSettingsService.DefaultPublisherPublicKey
            : pinnedPublicKey.Trim();

    private static void ApplyStandardHeaders(HttpRequestMessage request, bool acceptJson)
    {
        if (!request.Headers.UserAgent.Any())
        {
            request.Headers.UserAgent.ParseAdd(BlrConstants.UserAgent);
        }

        if (acceptJson)
        {
            request.Headers.Accept.ParseAdd("application/json");
        }
    }

    private static bool IsRedirectStatusCode(HttpStatusCode statusCode)
        => (int)statusCode is >= 300 and < 400;

    private static async Task<string> ReadBoundedUtf8Async(
        HttpContent content,
        int maxBytes,
        CancellationToken ct)
    {
        await using Stream stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        byte[] buffer = new byte[16 * 1024];

        while (true)
        {
            int read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            if (ms.Length + read > maxBytes)
            {
                throw new ClientUpdateException(
                    $"Manifest response exceeded maximum allowed size of {maxBytes:N0} bytes.");
            }

            ms.Write(buffer, 0, read);
        }

        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static async Task<string> TryReadApiErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        int code = (int)response.StatusCode;
        try
        {
            string body = await ReadBoundedUtf8Async(response.Content, 32 * 1024, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(body))
            {
                ApiErrorResponse? parsed = JsonSerializer.Deserialize<ApiErrorResponse>(body, ProtocolJson.Options);
                if (!string.IsNullOrWhiteSpace(parsed?.Error))
                {
                    return $"Update server error (HTTP {code}): {parsed.Error}";
                }
            }
        }
        catch
        {
            // Fall through to generic HTTP status message.
        }

        return $"Update server returned HTTP {code} ({response.ReasonPhrase}).";
    }

    private static void TryDeletePartial(string partialPath)
    {
        if (!File.Exists(partialPath))
        {
            return;
        }

        try
        {
            File.Delete(partialPath);
        }
        catch
        {
            // Best-effort cleanup of temp .partial file.
        }
    }
}
