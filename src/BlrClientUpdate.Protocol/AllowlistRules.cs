using System.Diagnostics.CodeAnalysis;

namespace BlrClientUpdate.Protocol;

/// <summary>
/// Enforces relative path normalization, client file allowlist rules, install modes,
/// and containment of resolved destination paths inside a local <c>Live</c> directory.
/// </summary>
public static class AllowlistRules
{
    /// <summary>
    /// Attempts to normalize a relative filesystem path (converting <c>\</c> to <c>/</c>) while rejecting
    /// empty segments, rooted/drive prefixes, <c>.</c> or <c>..</c> traversal, control characters, and trailing dots/spaces.
    /// </summary>
    public static bool TryNormalizeRelativePath(
        string? path,
        [NotNullWhen(true)] out string? normalizedPath,
        [NotNullWhen(false)] out string? error)
    {
        normalizedPath = null;

        if (string.IsNullOrWhiteSpace(path))
        {
            error = "Path must not be empty.";
            return false;
        }

        foreach (char ch in path)
        {
            if (ch < 0x20 || ch == '\0')
            {
                error = $"Unsafe control character in path '{path}'.";
                return false;
            }

            if (ch == ':')
            {
                error = $"Drive prefix or stream separator ':' is forbidden in path '{path}'.";
                return false;
            }
        }

        if (path[0] is '/' or '\\')
        {
            error = $"Rooted path '{path}' is forbidden.";
            return false;
        }

        string slashConverted = path.Replace('\\', '/');
        if (slashConverted[^1] == '/')
        {
            error = $"Directory path '{path}' (trailing slash) is forbidden.";
            return false;
        }

        string[] segments = slashConverted.Split('/');
        for (int i = 0; i < segments.Length; i++)
        {
            string segment = segments[i];
            if (segment.Length == 0)
            {
                error = $"Empty path segment in '{path}' is forbidden.";
                return false;
            }

            if (segment is "." or "..")
            {
                error = $"Traversal segment '{segment}' in path '{path}' is forbidden.";
                return false;
            }

            if (segment[^1] is ' ' or '.')
            {
                error = $"Segment '{segment}' in path '{path}' must not end with a space or period.";
                return false;
            }
        }

        normalizedPath = string.Join('/', segments);
        error = null;
        return true;
    }

    /// <summary>
    /// Normalizes a relative path to forward slashes or throws <see cref="AllowlistViolationException"/>.
    /// </summary>
    public static string NormalizeRelativePath(string path)
    {
        if (TryNormalizeRelativePath(path, out string? normalized, out string? error))
        {
            return normalized;
        }

        throw new AllowlistViolationException(error);
    }

    /// <summary>
    /// Validates a wire manifest path. Returns <see langword="null"/> when the path is already normalized
    /// (forward slashes only, no <c>..</c> or drive/root prefixes) and allowed on the client patch allowlist;
    /// otherwise returns a descriptive rejection reason.
    /// </summary>
    public static string? ValidateManifestPath(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return "Path must not be empty.";
        }

        if (path.Contains('\\'))
        {
            return $"Path '{path}' must use normalized forward slashes ('/'), not backslashes.";
        }

        if (!TryNormalizeRelativePath(path, out string? normalized, out string? normError))
        {
            return normError;
        }

        if (!string.Equals(normalized, path, StringComparison.Ordinal))
        {
            return $"Path '{path}' is not in canonical normalized form '{normalized}'.";
        }

        string[] segments = normalized.Split('/');
        foreach (string segment in segments)
        {
            if (string.Equals(segment, "BLR.exe", StringComparison.OrdinalIgnoreCase))
            {
                return $"'{path}': BLR.exe is never allowed in a client release.";
            }

            if (string.Equals(segment, "config.bin", StringComparison.OrdinalIgnoreCase))
            {
                return $"'{path}': config.bin is never allowed in a client release.";
            }

            if (segment.Contains(".before-", StringComparison.OrdinalIgnoreCase))
            {
                return $"'{path}': backup files (*.before-*) are never allowed in a client release.";
            }
        }

        if (string.Equals(normalized, BlrConstants.Dinput8RelativePath, StringComparison.Ordinal) ||
            string.Equals(normalized, BlrConstants.BlrIniRelativePath, StringComparison.Ordinal))
        {
            return null;
        }

        if (normalized.StartsWith(BlrConstants.DlcDirectoryPrefix, StringComparison.Ordinal) &&
            normalized.Length > BlrConstants.DlcDirectoryPrefix.Length)
        {
            return null;
        }

        if (MatchesDirectoryWildcard(
                normalized,
                BlrConstants.LocalizationDirectory,
                BlrConstants.LocalizationFilePrefix,
                BlrConstants.LocalizationFileSuffix))
        {
            return null;
        }

        if (MatchesDirectoryWildcard(
                normalized,
                BlrConstants.SoundBankDirectory,
                BlrConstants.SoundBankFilePrefix,
                BlrConstants.SoundBankFileSuffix))
        {
            return null;
        }

        return $"'{path}': path is not on the client allowlist.";
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="path"/> is normalized and allowed on the client allowlist.
    /// </summary>
    public static bool IsAllowedManifestPath([NotNullWhen(true)] string? path)
        => ValidateManifestPath(path) is null;

    /// <summary>
    /// Throws <see cref="AllowlistViolationException"/> when <paramref name="path"/> is not a valid normalized allowlisted path.
    /// </summary>
    public static void EnsureAllowedManifestPath(string? path)
    {
        if (ValidateManifestPath(path) is { } problem)
        {
            throw new AllowlistViolationException(problem);
        }
    }

    /// <summary>
    /// Returns the default install mode for an allowlisted normalized path:
    /// <c>"if_missing"</c> for <c>Binaries/Win32/blr.ini</c> (preserves user edits) and
    /// <c>FoxGame/Localization/INT/FoxGameContent_DLC_*.int</c> (because <c>BLR.exe</c> rewrites
    /// merged localization files from UTF-16LE to ANSI/ASCII with an extra trailing CRLF on every
    /// launch while leaving the authoritative <c>FoxGame/DLC/**</c> copies untouched), and
    /// <c>"enforce"</c> for all other allowlisted files.
    /// </summary>
    public static string GetDefaultInstallMode(string normalizedPath)
    {
        EnsureAllowedManifestPath(normalizedPath);
        if (string.Equals(normalizedPath, BlrConstants.BlrIniRelativePath, StringComparison.Ordinal) ||
            MatchesDirectoryWildcard(
                normalizedPath,
                BlrConstants.LocalizationDirectory,
                BlrConstants.LocalizationFilePrefix,
                BlrConstants.LocalizationFileSuffix))
        {
            return BlrConstants.InstallModeIfMissing;
        }

        return BlrConstants.InstallModeEnforce;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="installMode"/> is <c>"enforce"</c> or <c>"if_missing"</c>.
    /// </summary>
    public static bool IsValidInstallMode([NotNullWhen(true)] string? installMode)
        => string.Equals(installMode, BlrConstants.InstallModeEnforce, StringComparison.Ordinal)
           || string.Equals(installMode, BlrConstants.InstallModeIfMissing, StringComparison.Ordinal);

    /// <summary>
    /// Validates <paramref name="relativePath"/> against the client allowlist, resolves its full destination path
    /// under <paramref name="liveRoot"/>, verifies strict containment inside <paramref name="liveRoot"/>,
    /// and rejects any existing symlink/reparse-point descendant along the path.
    /// </summary>
    public static string ResolveSafeDestination(string liveRoot, string relativePath)
    {
        EnsureAllowedManifestPath(relativePath);
        return ResolveInsideRoot(liveRoot, relativePath);
    }

    /// <summary>
    /// Resolves <paramref name="relativePath"/> under <paramref name="liveRoot"/> with the same containment and
    /// reparse-point checks as <see cref="ResolveSafeDestination"/>, but without the client update allowlist.
    /// Only the full-game installer uses it, after <see cref="GameInstallRules"/> accepted the path.
    /// </summary>
    public static string ResolveInsideRoot(string liveRoot, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(liveRoot))
        {
            throw new AllowlistViolationException("Live root directory path must not be empty.");
        }

        relativePath = NormalizeRelativePath(relativePath);

        string rootFull;
        try
        {
            rootFull = Path.GetFullPath(liveRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new AllowlistViolationException($"Invalid Live root path '{liveRoot}': {ex.Message}", ex);
        }

        if (string.IsNullOrEmpty(rootFull))
        {
            throw new AllowlistViolationException($"Invalid Live root path '{liveRoot}'.");
        }

        string[] segments = relativePath.Split('/');
        string combined = rootFull;
        foreach (string segment in segments)
        {
            combined = Path.Combine(combined, segment);
        }

        string destFull = Path.GetFullPath(combined);
        string requiredPrefix = rootFull + Path.DirectorySeparatorChar;
        StringComparison pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!destFull.StartsWith(requiredPrefix, pathComparison) || destFull.Length <= requiredPrefix.Length)
        {
            throw new AllowlistViolationException(
                $"Resolved destination '{destFull}' escapes Live root '{rootFull}'.");
        }

        // Reject existing symlink / reparse-point descendants inside liveRoot so writes cannot escape via junctions.
        string probe = rootFull;
        for (int i = 0; i < segments.Length; i++)
        {
            probe = Path.Combine(probe, segments[i]);
            bool isLeaf = i == segments.Length - 1;
            FileSystemInfo info = isLeaf ? new FileInfo(probe) : new DirectoryInfo(probe);
            if (info.Exists && (info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0))
            {
                throw new AllowlistViolationException(
                    $"Refusing symlink or reparse point inside Live directory: '{probe}'.");
            }
        }

        return destFull;
    }

    private static bool MatchesDirectoryWildcard(
        string normalizedPath,
        string expectedDirectory,
        string filePrefix,
        string fileSuffix)
    {
        int lastSlash = normalizedPath.LastIndexOf('/');
        if (lastSlash <= 0)
        {
            return false;
        }

        ReadOnlySpan<char> directory = normalizedPath.AsSpan(0, lastSlash);
        if (!directory.SequenceEqual(expectedDirectory.AsSpan()))
        {
            return false;
        }

        ReadOnlySpan<char> fileName = normalizedPath.AsSpan(lastSlash + 1);
        if (fileName.Length <= filePrefix.Length + fileSuffix.Length)
        {
            return false;
        }

        return fileName.StartsWith(filePrefix.AsSpan(), StringComparison.Ordinal)
               && fileName.EndsWith(fileSuffix.AsSpan(), StringComparison.Ordinal);
    }
}
