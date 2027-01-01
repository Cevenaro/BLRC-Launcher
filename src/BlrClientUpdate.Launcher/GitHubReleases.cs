using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using BlrClientUpdate.Protocol;

namespace BlrClientUpdate.Launcher;

/// <summary>A file of a release. GitHub computed the SHA-256 when the release workflow uploaded it.</summary>
public sealed record ReleaseFile(string DownloadUrl, long Size, string Sha256);

/// <summary>One entry of GitHub's list of releases.</summary>
internal sealed record GitHubRelease(
    [property: JsonPropertyName("tag_name")] string? Tag,
    bool Draft,
    bool Prerelease,
    GitHubAsset[]? Assets)
{
    private const long MaxFileBytes = 1024L * 1024 * 1024;
    private const string DigestPrefix = "sha256:";

    /// <summary>Returns <see langword="null"/> when the release has no such file, or GitHub gives no SHA-256 for it.</summary>
    public ReleaseFile? FindAsset(string name)
    {
        GitHubAsset? asset = Assets?.FirstOrDefault(a => a.Name == name);
        return asset is { DownloadUrl: not null, Size: > 0 and <= MaxFileBytes } &&
               asset.Digest?.StartsWith(DigestPrefix, StringComparison.Ordinal) == true &&
               Sha256Helper.IsValidHexSha256(asset.Digest[DigestPrefix.Length..], allowUppercase: false)
            ? new ReleaseFile(asset.DownloadUrl, asset.Size, asset.Digest[DigestPrefix.Length..])
            : null;
    }
}

internal sealed record GitHubAsset(
    string? Name,
    long Size,
    string? Digest,
    [property: JsonPropertyName("browser_download_url")] string? DownloadUrl);

/// <summary>Reads the releases of a GitHub repository and downloads their files.</summary>
internal sealed class GitHubReleases : IDisposable
{
    private const int MaxListBytes = 8 * 1024 * 1024;
    private static readonly TimeSpan ListTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);

    private readonly HttpClient _http;

    public GitHubReleases(HttpMessageHandler? handler = null)
    {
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

    /// <summary>Returns <see langword="null"/> when GitHub can't be reached or its answer can't be read.</summary>
    public async Task<GitHubRelease[]?> ListAsync(string url, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ListTimeout);
        try
        {
            using HttpResponseMessage response = await _http
                .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                return null;
            }

            await response.Content.LoadIntoBufferAsync(MaxListBytes, timeout.Token).ConfigureAwait(false);
            return await response.Content.ReadFromJsonAsync<GitHubRelease[]>(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        {
            return null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>
    /// Downloads <paramref name="source"/> to <paramref name="destination"/>. The file only stays there when its size
    /// and SHA-256 match the release on GitHub. <paramref name="what"/> names it in error messages.
    /// </summary>
    public async Task DownloadAsync(
        string what,
        ReleaseFile source,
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
                .GetAsync(source.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, stall.Token)
                .ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                throw new ClientUpdateException($"The {what} download failed (HTTP {(int)response.StatusCode}).");
            }

            await using Stream content = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[128 * 1024];
            long written = 0;
            int read;
            while ((read = await content.ReadAsync(buffer, stall.Token).ConfigureAwait(false)) > 0)
            {
                written += read;
                if (written > source.Size)
                {
                    break;
                }

                hash.AppendData(buffer, 0, read);
                await file.WriteAsync(buffer.AsMemory(0, read), stall.Token).ConfigureAwait(false);
                stall.CancelAfter(StallTimeout);
                progress?.Report((double)written / source.Size);
            }

            if (written != source.Size || Convert.ToHexStringLower(hash.GetHashAndReset()) != source.Sha256)
            {
                throw new ClientUpdateException($"The downloaded {what} does not match the release on GitHub. It was not installed.");
            }

            file.Flush(flushToDisk: true);
            complete = true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ClientUpdateException($"The {what} download stopped responding. Try again later.");
        }
        catch (HttpRequestException ex)
        {
            throw new ClientUpdateException($"The {what} download failed: {ex.Message}", ex);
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
