using System.Globalization;
using System.Net.Http;
using System.Reflection;
using System.Text.RegularExpressions;
using BlrClientUpdate.Protocol;

namespace BlrClientUpdate.Launcher;

/// <summary>A release of the BLRC Community Node for Windows.</summary>
public sealed record NodePackage(Version Version, ReleaseFile File);

/// <summary>Finds and downloads the BLRC Community Node from the GitHub releases of its repository.</summary>
public sealed partial class NodePackageService : IDisposable
{
    // The release workflow of the Community Node gives the package this name.
    private const string FileName = "blrc-community-node-windows.zip";

    private static readonly string ReleasesUrl = typeof(NodePackageService).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(static a => a.Key == "NodeReleasesUrl")?.Value?.Trim() ?? string.Empty;

    private readonly string _releasesUrl;
    private readonly GitHubReleases _github;

    public NodePackageService(string? releasesUrl = null, HttpMessageHandler? handler = null)
    {
        _releasesUrl = releasesUrl ?? ReleasesUrl;
        _github = new GitHubReleases(handler);
    }

    /// <summary>
    /// Returns the newest version, or <see langword="null"/> when there is none or GitHub can't be reached. Only the
    /// beta launcher takes a pre-release.
    /// </summary>
    public async Task<NodePackage?> FindNewestAsync(CancellationToken ct = default)
    {
        if (_releasesUrl.Length == 0)
        {
            return null;
        }

        GitHubRelease[]? releases = await _github.ListAsync(_releasesUrl, ct).ConfigureAwait(false);
        return (releases ?? [])
            .Where(static r => !r.Draft && (!r.Prerelease || BlrConstants.Version.IsBeta))
            .Select(static r => ParseVersion(r.Tag) is { } version && r.FindAsset(FileName) is { } file
                ? new NodePackage(version, file)
                : null)
            .Where(static p => p is not null)
            .MaxBy(static p => p!.Version);
    }

    public Task DownloadAsync(NodePackage package, string destination, IProgress<double>? progress, CancellationToken ct) =>
        _github.DownloadAsync("Community Node", package.File, destination, progress, ct);

    /// <summary>Reads the <c>v1.10</c> of a tag, or of the text in the package's VERSION file.</summary>
    public static Version? ParseVersion(string? text)
    {
        Match match = VersionRegex().Match(text ?? string.Empty);
        return match.Success
            ? new Version(Number(1), Number(2), match.Groups[3].Success ? Number(3) : 0)
            : null;

        int Number(int group) => int.Parse(match.Groups[group].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture);
    }

    public void Dispose() => _github.Dispose();

    [GeneratedRegex(@"(?:^|\s)v([0-9]{1,6})\.([0-9]{1,6})(?:\.([0-9]{1,6}))?\s*\z", RegexOptions.CultureInvariant)]
    private static partial Regex VersionRegex();
}
