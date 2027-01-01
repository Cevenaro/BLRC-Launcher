using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using BlrClientUpdate.Protocol;

namespace BlrClientUpdate.Launcher;

/// <summary>
/// Where the launcher gets its own updates: GitHub's list of the releases of its repository. Set in the project file,
/// and empty to switch self-updating off.
/// </summary>
public sealed record LauncherUpdateOptions(string ReleasesUrl, LauncherVersion CurrentVersion)
{
    public static LauncherUpdateOptions Current { get; } = new(
        typeof(LauncherUpdateOptions).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(static a => a.Key == "LauncherReleasesUrl")?.Value?.Trim() ?? string.Empty,
        BlrConstants.Version);
}

/// <summary>A newer launcher on GitHub. GitHub computed the SHA-256 when the release workflow uploaded the file.</summary>
public sealed record LauncherRelease(LauncherVersion Version, string DownloadUrl, long Size, string Sha256);

/// <summary>
/// Finds and downloads a new version of the launcher program from the GitHub releases. <see cref="LauncherSwap"/>
/// installs it.
/// </summary>
public sealed class LauncherUpdateService : IDisposable
{
    private const int MaxListBytes = 8 * 1024 * 1024;
    private const long MaxProgramBytes = 1024L * 1024 * 1024;
    private static readonly TimeSpan ListTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);

    private readonly LauncherUpdateOptions _options;
    private readonly HttpClient _http;

    public LauncherUpdateService(LauncherUpdateOptions? options = null, HttpMessageHandler? handler = null)
    {
        _options = options ?? LauncherUpdateOptions.Current;
        _http = new HttpClient(handler ?? new SocketsHttpHandler
        {
            // GitHub redirects downloads to its file server. A redirect from HTTPS to HTTP is never followed.
            MaxAutomaticRedirections = 5,
            ConnectTimeout = TimeSpan.FromSeconds(10)
        })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(BlrConstants.UserAgent);
    }

    /// <summary>
    /// Returns the newest version that is newer than this one, or <see langword="null"/> when there is none or GitHub
    /// can't be reached. The live launcher ignores betas. The beta launcher also takes a live version, which is how
    /// testers leave the beta.
    /// </summary>
    public async Task<LauncherRelease?> CheckAsync(CancellationToken ct = default)
    {
        if (_options.ReleasesUrl.Length == 0)
        {
            return null;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ListTimeout);
        GitHubRelease[]? releases;
        try
        {
            using HttpResponseMessage response = await _http
                .GetAsync(_options.ReleasesUrl, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                return null;
            }

            await response.Content.LoadIntoBufferAsync(MaxListBytes, timeout.Token).ConfigureAwait(false);
            releases = await response.Content.ReadFromJsonAsync<GitHubRelease[]>(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        {
            return null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }

        return (releases ?? [])
            .Select(ReadRelease)
            .Where(r => r is not null && r.Version.CompareTo(_options.CurrentVersion) > 0)
            .MaxBy(static r => r!.Version);
    }

    /// <summary>Returns <see langword="null"/> for a release that this launcher can't use.</summary>
    private LauncherRelease? ReadRelease(GitHubRelease release)
    {
        const string DigestPrefix = "sha256:";
        if (release.Draft ||
            release.Tag?.StartsWith('v') != true ||
            !LauncherVersion.TryParse(release.Tag[1..], out LauncherVersion? version) ||
            (!_options.CurrentVersion.IsBeta && (version.IsBeta || release.Prerelease)))
        {
            return null;
        }

        // The release workflow gives the program this name.
        string name = version.IsBeta ? "BLRC-Launcher-BETA.exe" : "BLRC-Launcher.exe";
        GitHubAsset? asset = release.Assets?.FirstOrDefault(a => a.Name == name);
        return asset is { DownloadUrl: not null, Size: > 0 and <= MaxProgramBytes } &&
               asset.Digest?.StartsWith(DigestPrefix, StringComparison.Ordinal) == true &&
               Sha256Helper.IsValidHexSha256(asset.Digest[DigestPrefix.Length..], allowUppercase: false)
            ? new LauncherRelease(version, asset.DownloadUrl, asset.Size, asset.Digest[DigestPrefix.Length..])
            : null;
    }

    /// <summary>
    /// Downloads the program to <paramref name="destination"/>. The file only stays there when its size and SHA-256
    /// match the release on GitHub.
    /// </summary>
    public async Task DownloadAsync(
        LauncherRelease release,
        string destination,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bool complete = false;
        try
        {
            await using var file = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None);
            stall.CancelAfter(StallTimeout);
            using HttpResponseMessage response = await _http
                .GetAsync(release.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, stall.Token)
                .ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                throw new ClientUpdateException($"The launcher download failed (HTTP {(int)response.StatusCode}).");
            }

            await using Stream content = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[128 * 1024];
            long written = 0;
            int read;
            while ((read = await content.ReadAsync(buffer, stall.Token).ConfigureAwait(false)) > 0)
            {
                written += read;
                if (written > release.Size)
                {
                    break;
                }

                hash.AppendData(buffer, 0, read);
                await file.WriteAsync(buffer.AsMemory(0, read), stall.Token).ConfigureAwait(false);
                stall.CancelAfter(StallTimeout);
                progress?.Report((double)written / release.Size);
            }

            if (written != release.Size || Convert.ToHexStringLower(hash.GetHashAndReset()) != release.Sha256)
            {
                throw new ClientUpdateException("The downloaded launcher does not match the release on GitHub. It was not installed.");
            }

            file.Flush(flushToDisk: true);
            complete = true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ClientUpdateException("The launcher download stopped responding. Try again later.");
        }
        catch (HttpRequestException ex)
        {
            throw new ClientUpdateException($"The launcher download failed: {ex.Message}", ex);
        }
        finally
        {
            if (!complete)
            {
                LauncherSwap.TryDelete(destination);
            }
        }
    }

    public void Dispose() => _http.Dispose();

    private sealed record GitHubRelease(
        [property: JsonPropertyName("tag_name")] string? Tag,
        bool Draft,
        bool Prerelease,
        GitHubAsset[]? Assets);

    private sealed record GitHubAsset(
        string? Name,
        long Size,
        string? Digest,
        [property: JsonPropertyName("browser_download_url")] string? DownloadUrl);
}
