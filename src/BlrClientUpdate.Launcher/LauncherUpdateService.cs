using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using BlrClientUpdate.Protocol;

namespace BlrClientUpdate.Launcher;

/// <summary>Where the launcher gets its own updates, and the key they must be signed with. Set in the project file.</summary>
public sealed record LauncherUpdateOptions(string Url, string PublicKey, string Channel, LauncherVersion CurrentVersion)
{
    public static LauncherUpdateOptions Current { get; } = new(
        ReadMetadata("LauncherUpdateUrl"),
        ReadMetadata("LauncherUpdateKey"),
        BlrConstants.Version.IsBeta ? LauncherRelease.BetaChannel : LauncherRelease.LiveChannel,
        BlrConstants.Version);

    public bool IsEnabled => Url.Length > 0 && PublicKey.Length > 0;

    private static string ReadMetadata(string key)
        => typeof(LauncherUpdateOptions).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == key)?.Value?.Trim().TrimEnd('/') ?? string.Empty;
}

/// <summary>
/// Finds and downloads a new version of the launcher program. Only a release that is signed with the launcher key, is
/// meant for this channel and is newer than the running program counts. <see cref="LauncherSwap"/> installs it.
/// </summary>
public sealed class LauncherUpdateService : IDisposable
{
    private const int MaxManifestBytes = 64 * 1024;
    private static readonly TimeSpan ManifestTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);

    private readonly LauncherUpdateOptions _options;
    private readonly HttpClient _http;

    public LauncherUpdateService(LauncherUpdateOptions? options = null, HttpMessageHandler? handler = null)
    {
        _options = options ?? LauncherUpdateOptions.Current;
        _http = new HttpClient(handler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(10)
        })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(BlrConstants.UserAgent);
    }

    /// <summary>
    /// Returns the newer version, or <see langword="null"/> when there is none or the server can't be reached.
    /// Throws <see cref="ManifestVerificationException"/> for a release that must not be trusted.
    /// </summary>
    public async Task<LauncherRelease?> CheckAsync(CancellationToken ct = default)
    {
        if (!_options.IsEnabled)
        {
            return null;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ManifestTimeout);
        string json;
        try
        {
            using HttpResponseMessage response = await _http
                .GetAsync(_options.Url + LauncherRelease.GetManifestPath(_options.Channel), HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                return null;
            }

            await response.Content.LoadIntoBufferAsync(MaxManifestBytes, timeout.Token).ConfigureAwait(false);
            json = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            return null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }

        LauncherRelease release = SignedLauncherRelease.Verify(json, _options.PublicKey, _options.Channel);
        return LauncherVersion.Parse(release.Version).CompareTo(_options.CurrentVersion) > 0 ? release : null;
    }

    /// <summary>
    /// Downloads the program to <paramref name="destination"/>. The file only stays there when its size and SHA-256
    /// match the signed release.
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
                .GetAsync(_options.Url + LauncherRelease.GetFilePath(release.Sha256), HttpCompletionOption.ResponseHeadersRead, stall.Token)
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
                throw new ClientUpdateException("The downloaded launcher does not match the signed release. It was not installed.");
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
}
