using System.Text.Json.Serialization;

namespace BlrClientUpdate.Protocol;

/// <summary>
/// Comparison state of a single manifest file entry against a local <c>Live</c> directory.
/// </summary>
public enum FileInstallStatus
{
    Match,
    Missing,
    Outdated
}

/// <summary>
/// Per-file inspection result produced by <see cref="InstallInspector"/>.
/// </summary>
public sealed record FileInspectionItem(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("install_mode")] string InstallMode,
    [property: JsonPropertyName("status")] FileInstallStatus Status,
    [property: JsonPropertyName("needs_download")] bool NeedsDownload);

/// <summary>
/// Compares a local <c>Live</c> directory against a verified list of <see cref="ManifestFileEntry"/> items
/// to determine which files match, are missing, or require delta download.
/// </summary>
public static class InstallInspector
{
    /// <summary>
    /// Synchronously inspects <paramref name="liveRoot"/> against <paramref name="manifestFiles"/>.
    /// For <c>if_missing</c> entries (such as <c>Binaries/Win32/blr.ini</c>), any existing file on disk counts as
    /// <see cref="FileInstallStatus.Match"/> with <c>NeedsDownload = false</c>.
    /// For <c>enforce</c> entries, missing files are <see cref="FileInstallStatus.Missing"/> and size/SHA-256 mismatches
    /// are <see cref="FileInstallStatus.Outdated"/>.
    /// </summary>
    public static IReadOnlyList<FileInspectionItem> Inspect(
        string liveRoot,
        IReadOnlyList<ManifestFileEntry> manifestFiles)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(liveRoot);
        ArgumentNullException.ThrowIfNull(manifestFiles);

        var results = new FileInspectionItem[manifestFiles.Count];
        for (int i = 0; i < manifestFiles.Count; i++)
        {
            ManifestFileEntry entry = manifestFiles[i]
                ?? throw new ManifestVerificationException($"Manifest file entry at index {i} is null.");
            results[i] = InspectSingle(liveRoot, entry);
        }

        return results;
    }

    /// <summary>
    /// Asynchronously inspects <paramref name="liveRoot"/> against <paramref name="manifestFiles"/>.
    /// </summary>
    public static async Task<IReadOnlyList<FileInspectionItem>> InspectAsync(
        string liveRoot,
        IReadOnlyList<ManifestFileEntry> manifestFiles,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(liveRoot);
        ArgumentNullException.ThrowIfNull(manifestFiles);

        var results = new FileInspectionItem[manifestFiles.Count];
        for (int i = 0; i < manifestFiles.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ManifestFileEntry entry = manifestFiles[i]
                ?? throw new ManifestVerificationException($"Manifest file entry at index {i} is null.");
            results[i] = await InspectSingleAsync(liveRoot, entry, cancellationToken).ConfigureAwait(false);
        }

        return results;
    }

    private static FileInspectionItem InspectSingle(string liveRoot, ManifestFileEntry entry)
    {
        ValidateEntryMetadata(entry);
        string fullPath = AllowlistRules.ResolveSafeDestination(liveRoot, entry.Path);
        var fileInfo = new FileInfo(fullPath);

        if (!fileInfo.Exists)
        {
            return new FileInspectionItem(
                entry.Path,
                entry.Size,
                entry.Sha256,
                entry.InstallMode,
                FileInstallStatus.Missing,
                NeedsDownload: true);
        }

        if (string.Equals(entry.InstallMode, BlrConstants.InstallModeIfMissing, StringComparison.Ordinal))
        {
            return new FileInspectionItem(
                entry.Path,
                entry.Size,
                entry.Sha256,
                entry.InstallMode,
                FileInstallStatus.Match,
                NeedsDownload: false);
        }

        if (fileInfo.Length != entry.Size)
        {
            return new FileInspectionItem(
                entry.Path,
                entry.Size,
                entry.Sha256,
                entry.InstallMode,
                FileInstallStatus.Outdated,
                NeedsDownload: true);
        }

        string actualHash = Sha256Helper.ComputeFileHex(fullPath);
        bool matches = Sha256Helper.FixedTimeEqualsHex(actualHash, entry.Sha256);

        return new FileInspectionItem(
            entry.Path,
            entry.Size,
            entry.Sha256,
            entry.InstallMode,
            matches ? FileInstallStatus.Match : FileInstallStatus.Outdated,
            NeedsDownload: !matches);
    }

    private static async Task<FileInspectionItem> InspectSingleAsync(
        string liveRoot,
        ManifestFileEntry entry,
        CancellationToken cancellationToken)
    {
        ValidateEntryMetadata(entry);
        string fullPath = AllowlistRules.ResolveSafeDestination(liveRoot, entry.Path);
        var fileInfo = new FileInfo(fullPath);

        if (!fileInfo.Exists)
        {
            return new FileInspectionItem(
                entry.Path,
                entry.Size,
                entry.Sha256,
                entry.InstallMode,
                FileInstallStatus.Missing,
                NeedsDownload: true);
        }

        if (string.Equals(entry.InstallMode, BlrConstants.InstallModeIfMissing, StringComparison.Ordinal))
        {
            return new FileInspectionItem(
                entry.Path,
                entry.Size,
                entry.Sha256,
                entry.InstallMode,
                FileInstallStatus.Match,
                NeedsDownload: false);
        }

        if (fileInfo.Length != entry.Size)
        {
            return new FileInspectionItem(
                entry.Path,
                entry.Size,
                entry.Sha256,
                entry.InstallMode,
                FileInstallStatus.Outdated,
                NeedsDownload: true);
        }

        string actualHash = await Sha256Helper.ComputeFileHexAsync(fullPath, cancellationToken).ConfigureAwait(false);
        bool matches = Sha256Helper.FixedTimeEqualsHex(actualHash, entry.Sha256);

        return new FileInspectionItem(
            entry.Path,
            entry.Size,
            entry.Sha256,
            entry.InstallMode,
            matches ? FileInstallStatus.Match : FileInstallStatus.Outdated,
            NeedsDownload: !matches);
    }

    private static void ValidateEntryMetadata(ManifestFileEntry entry)
    {
        if (entry.Size < 0)
        {
            throw new ManifestVerificationException($"Manifest file '{entry.Path}' has negative size {entry.Size}.");
        }

        if (!Sha256Helper.IsValidHexSha256(entry.Sha256, allowUppercase: false))
        {
            throw new ManifestVerificationException($"Manifest file '{entry.Path}' has invalid SHA-256 '{entry.Sha256}'.");
        }

        if (!AllowlistRules.IsValidInstallMode(entry.InstallMode))
        {
            throw new ManifestVerificationException($"Manifest file '{entry.Path}' has invalid install_mode '{entry.InstallMode}'.");
        }
    }
}
