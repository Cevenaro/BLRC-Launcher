using System.Net.Http;
using System.Reflection;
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
    private readonly LauncherUpdateOptions _options;
    private readonly GitHubReleases _github;

    public LauncherUpdateService(LauncherUpdateOptions? options = null, HttpMessageHandler? handler = null)
    {
        _options = options ?? LauncherUpdateOptions.Current;
        _github = new GitHubReleases(handler);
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

        GitHubRelease[]? releases = await _github.ListAsync(_options.ReleasesUrl, ct).ConfigureAwait(false);
        return (releases ?? [])
            .Select(ReadRelease)
            .Where(r => r is not null && r.Version.CompareTo(_options.CurrentVersion) > 0)
            .MaxBy(static r => r!.Version);
    }

    /// <summary>Returns <see langword="null"/> for a release that this launcher can't use.</summary>
    private LauncherRelease? ReadRelease(GitHubRelease release)
    {
        if (release.Draft ||
            release.Tag?.StartsWith('v') != true ||
            !LauncherVersion.TryParse(release.Tag[1..], out LauncherVersion? version) ||
            (!_options.CurrentVersion.IsBeta && (version.IsBeta || release.Prerelease)))
        {
            return null;
        }

        // The release workflow gives the program this name.
        string name = version.IsBeta ? "BLRC-Launcher-BETA.exe" : "BLRC-Launcher.exe";
        return release.FindAsset(name) is { } asset
            ? new LauncherRelease(version, asset.DownloadUrl, asset.Size, asset.Sha256)
            : null;
    }

    /// <summary>
    /// Downloads the program to <paramref name="destination"/>. The file only stays there when its size and SHA-256
    /// match the release on GitHub.
    /// </summary>
    public Task DownloadAsync(
        LauncherRelease release,
        string destination,
        IProgress<double>? progress = null,
        CancellationToken ct = default) =>
        _github.DownloadAsync("launcher", new(release.DownloadUrl, release.Size, release.Sha256), destination, progress, ct);

    public void Dispose() => _github.Dispose();
}
