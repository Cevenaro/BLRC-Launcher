namespace BlrClientUpdate.Protocol;

/// <summary>
/// Optional supplemental file (e.g. <c>blr-client/proxy/Binaries/Win32/blr.ini</c>) included by <see cref="LiveTreeScanner"/>
/// when its relative path is absent from the primary <c>patches/live</c> folder.
/// </summary>
public sealed record FallbackScanFile(
    string RelativePath,
    string SourceFilePath,
    string? InstallModeOverride = null);

/// <summary>
/// Reports a file inside <c>patches/live</c> that was skipped because it is refused or outside the client allowlist
/// (for example <c>config.bin</c> or <c>*.before-*</c> backups).
/// </summary>
public sealed record SkippedRefusedFile(
    string RelativePath,
    string FullPath,
    string Reason);

/// <summary>
/// Configuration options for <see cref="LiveTreeScanner"/>.
/// </summary>
public sealed record LiveScanOptions
{
    /// <summary>
    /// Optional fallback files included only if their <c>RelativePath</c> is absent from <c>patches/live</c>.
    /// </summary>
    public IReadOnlyList<FallbackScanFile> FallbackFiles { get; init; } = [];

    /// <summary>
    /// Optional per-path <c>install_mode</c> overrides keyed by normalized forward-slash relative path
    /// (for example overriding <c>Binaries/Win32/blr.ini</c> to <c>"enforce"</c>).
    /// </summary>
    public IReadOnlyDictionary<string, string>? InstallModeOverrides { get; init; }

    /// <summary>
    /// When <see langword="true"/>, automatically checks <c>../../proxy/Binaries/Win32/blr.ini</c> relative to
    /// <c>patches/live</c> if <c>Binaries/Win32/blr.ini</c> was not present in <c>patches/live</c> or <see cref="FallbackFiles"/>.
    /// </summary>
    public bool AutoIncludeProxyBlrIni { get; init; }
}

/// <summary>
/// Output of scanning a <c>patches/live</c> directory for client release publishing.
/// </summary>
public sealed record LiveScanResult(
    IReadOnlyList<ManifestFileEntry> Files,
    IReadOnlyDictionary<string, FileInfo> BlobsBySha256,
    IReadOnlyList<SkippedRefusedFile> SkippedFiles)
{
    /// <summary>Sum of byte lengths across all allowlisted <see cref="Files"/>.</summary>
    public long TotalBytes => Files.Sum(static f => f.Size);

    /// <summary>Count of deduplicated content-addressed blobs across <see cref="Files"/>.</summary>
    public int UniqueBlobCount => BlobsBySha256.Count;
}

/// <summary>
/// Scans a local <c>patches/live</c> source tree (plus optional fallback files), fatally rejecting symlinks/reparse points,
/// skipping and reporting non-allowlisted files (<c>config.bin</c>, <c>*.before-*</c>, etc.), and producing
/// ordinally sorted <see cref="ManifestFileEntry"/> items plus a <c>sha256 -&gt; FileInfo</c> lookup map.
/// </summary>
public static class LiveTreeScanner
{
    /// <summary>
    /// Checks for <c>../../proxy/Binaries/Win32/blr.ini</c> relative to <paramref name="liveDirectory"/>
    /// (matching the standard <c>blr-client/patches/live</c> -&gt; <c>blr-client/proxy/Binaries/Win32/blr.ini</c> layout).
    /// </summary>
    public static FallbackScanFile? TryFindDefaultProxyBlrIni(string liveDirectory)
    {
        if (string.IsNullOrWhiteSpace(liveDirectory))
        {
            return null;
        }

        string candidate = Path.GetFullPath(
            Path.Combine(liveDirectory, "..", "..", "proxy", "Binaries", "Win32", "blr.ini"));

        var info = new FileInfo(candidate);
        if (!info.Exists || info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            return null;
        }

        return new FallbackScanFile(BlrConstants.BlrIniRelativePath, info.FullName);
    }

    /// <summary>
    /// Scans <paramref name="liveDirectory"/> with explicit fallback files and optional install-mode overrides.
    /// </summary>
    public static LiveScanResult Scan(
        string liveDirectory,
        IEnumerable<FallbackScanFile>? fallbackFiles,
        IReadOnlyDictionary<string, string>? installModeOverrides = null)
    {
        return Scan(
            liveDirectory,
            new LiveScanOptions
            {
                FallbackFiles = fallbackFiles?.ToArray() ?? [],
                InstallModeOverrides = installModeOverrides
            });
    }

    /// <summary>
    /// Synchronously scans <paramref name="liveDirectory"/> according to <paramref name="options"/>.
    /// </summary>
    public static LiveScanResult Scan(string liveDirectory, LiveScanOptions? options = null)
    {
        (string rootFull, DirectoryInfo rootDir, LiveScanOptions effectiveOptions) = PrepareScan(liveDirectory, options);

        var entries = new List<ManifestFileEntry>();
        var blobsBySha256 = new Dictionary<string, FileInfo>(StringComparer.Ordinal);
        var skipped = new List<SkippedRefusedFile>();
        var seenPathsCaseInsensitive = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var rawFiles = new List<(string NormalizedPath, FileInfo File)>();
        CollectDirectoryFiles(rootFull, rootDir, rawFiles, skipped);

        foreach ((string normalizedPath, FileInfo fileInfo) in rawFiles)
        {
            if (!seenPathsCaseInsensitive.Add(normalizedPath))
            {
                throw new AllowlistViolationException(
                    $"Case-colliding file path '{normalizedPath}' found while scanning '{rootFull}'.");
            }

            string installMode = ResolveInstallMode(normalizedPath, overrideMode: null, effectiveOptions.InstallModeOverrides);
            string sha256 = Sha256Helper.ComputeFileHex(fileInfo.FullName);
            entries.Add(new ManifestFileEntry(normalizedPath, fileInfo.Length, sha256, installMode));
            blobsBySha256.TryAdd(sha256, fileInfo);
        }

        foreach (FallbackScanFile fallback in BuildEffectiveFallbacks(rootFull, effectiveOptions))
        {
            string normalizedFallback = AllowlistRules.NormalizeRelativePath(fallback.RelativePath);
            AllowlistRules.EnsureAllowedManifestPath(normalizedFallback);

            if (seenPathsCaseInsensitive.Contains(normalizedFallback))
            {
                continue;
            }

            FileInfo fbInfo = ValidateFallbackSourceFile(fallback.SourceFilePath);
            seenPathsCaseInsensitive.Add(normalizedFallback);

            string installMode = ResolveInstallMode(
                normalizedFallback,
                fallback.InstallModeOverride,
                effectiveOptions.InstallModeOverrides);
            string sha256 = Sha256Helper.ComputeFileHex(fbInfo.FullName);
            entries.Add(new ManifestFileEntry(normalizedFallback, fbInfo.Length, sha256, installMode));
            blobsBySha256.TryAdd(sha256, fbInfo);
        }

        entries.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Path, b.Path));
        skipped.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.RelativePath, b.RelativePath));

        ManifestVerifier.ValidateFileEntries(entries);
        return new LiveScanResult(entries, blobsBySha256, skipped);
    }

    /// <summary>
    /// Asynchronously scans <paramref name="liveDirectory"/> according to <paramref name="options"/>.
    /// </summary>
    public static async Task<LiveScanResult> ScanAsync(
        string liveDirectory,
        LiveScanOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        (string rootFull, DirectoryInfo rootDir, LiveScanOptions effectiveOptions) = PrepareScan(liveDirectory, options);

        var entries = new List<ManifestFileEntry>();
        var blobsBySha256 = new Dictionary<string, FileInfo>(StringComparer.Ordinal);
        var skipped = new List<SkippedRefusedFile>();
        var seenPathsCaseInsensitive = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var rawFiles = new List<(string NormalizedPath, FileInfo File)>();
        CollectDirectoryFiles(rootFull, rootDir, rawFiles, skipped);

        foreach ((string normalizedPath, FileInfo fileInfo) in rawFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!seenPathsCaseInsensitive.Add(normalizedPath))
            {
                throw new AllowlistViolationException(
                    $"Case-colliding file path '{normalizedPath}' found while scanning '{rootFull}'.");
            }

            string installMode = ResolveInstallMode(normalizedPath, overrideMode: null, effectiveOptions.InstallModeOverrides);
            string sha256 = await Sha256Helper.ComputeFileHexAsync(fileInfo.FullName, cancellationToken).ConfigureAwait(false);
            entries.Add(new ManifestFileEntry(normalizedPath, fileInfo.Length, sha256, installMode));
            blobsBySha256.TryAdd(sha256, fileInfo);
        }

        foreach (FallbackScanFile fallback in BuildEffectiveFallbacks(rootFull, effectiveOptions))
        {
            cancellationToken.ThrowIfCancellationRequested();

            string normalizedFallback = AllowlistRules.NormalizeRelativePath(fallback.RelativePath);
            AllowlistRules.EnsureAllowedManifestPath(normalizedFallback);

            if (seenPathsCaseInsensitive.Contains(normalizedFallback))
            {
                continue;
            }

            FileInfo fbInfo = ValidateFallbackSourceFile(fallback.SourceFilePath);
            seenPathsCaseInsensitive.Add(normalizedFallback);

            string installMode = ResolveInstallMode(
                normalizedFallback,
                fallback.InstallModeOverride,
                effectiveOptions.InstallModeOverrides);
            string sha256 = await Sha256Helper.ComputeFileHexAsync(fbInfo.FullName, cancellationToken).ConfigureAwait(false);
            entries.Add(new ManifestFileEntry(normalizedFallback, fbInfo.Length, sha256, installMode));
            blobsBySha256.TryAdd(sha256, fbInfo);
        }

        entries.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Path, b.Path));
        skipped.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.RelativePath, b.RelativePath));

        ManifestVerifier.ValidateFileEntries(entries);
        return new LiveScanResult(entries, blobsBySha256, skipped);
    }

    private static (string RootFull, DirectoryInfo RootDir, LiveScanOptions Options) PrepareScan(
        string liveDirectory,
        LiveScanOptions? options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(liveDirectory);

        string rootFull = Path.GetFullPath(liveDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var rootDir = new DirectoryInfo(rootFull);
        if (!rootDir.Exists)
        {
            throw new DirectoryNotFoundException($"Live source directory not found: '{rootFull}'.");
        }

        if (rootDir.LinkTarget is not null || (rootDir.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new AllowlistViolationException(
                $"Refusing symlink or reparse point on live root directory: '{rootDir.FullName}'.");
        }

        LiveScanOptions effectiveOptions = options ?? new LiveScanOptions();
        ValidateOverrideMap(effectiveOptions.InstallModeOverrides);
        return (rootFull, rootDir, effectiveOptions);
    }

    private static void CollectDirectoryFiles(
        string rootFull,
        DirectoryInfo currentDir,
        List<(string NormalizedPath, FileInfo File)> allowlistedFiles,
        List<SkippedRefusedFile> skippedFiles)
    {
        foreach (FileSystemInfo entry in currentDir.EnumerateFileSystemInfos("*", SearchOption.TopDirectoryOnly))
        {
            if (entry.LinkTarget is not null || (entry.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new AllowlistViolationException(
                    $"Refusing symlink or reparse point in live tree: '{entry.FullName}'.");
            }

            if (entry is DirectoryInfo subDir)
            {
                CollectDirectoryFiles(rootFull, subDir, allowlistedFiles, skippedFiles);
                continue;
            }

            if (entry is FileInfo fileInfo)
            {
                string relativeRaw = Path.GetRelativePath(rootFull, fileInfo.FullName);
                string normalizedPath = AllowlistRules.NormalizeRelativePath(relativeRaw);

                if (AllowlistRules.ValidateManifestPath(normalizedPath) is { } problem)
                {
                    skippedFiles.Add(new SkippedRefusedFile(normalizedPath, fileInfo.FullName, problem));
                    continue;
                }

                allowlistedFiles.Add((normalizedPath, fileInfo));
            }
        }
    }

    private static List<FallbackScanFile> BuildEffectiveFallbacks(string rootFull, LiveScanOptions options)
    {
        var list = new List<FallbackScanFile>(options.FallbackFiles ?? []);

        if (options.AutoIncludeProxyBlrIni &&
            !list.Any(static f =>
                AllowlistRules.TryNormalizeRelativePath(f.RelativePath, out string? norm, out _) &&
                string.Equals(norm, BlrConstants.BlrIniRelativePath, StringComparison.OrdinalIgnoreCase)) &&
            TryFindDefaultProxyBlrIni(rootFull) is { } autoBlrIni)
        {
            list.Add(autoBlrIni);
        }

        return list;
    }

    private static FileInfo ValidateFallbackSourceFile(string sourceFilePath)
    {
        if (string.IsNullOrWhiteSpace(sourceFilePath))
        {
            throw new ArgumentException("Fallback source file path must not be empty.", nameof(sourceFilePath));
        }

        var info = new FileInfo(Path.GetFullPath(sourceFilePath));
        if (!info.Exists)
        {
            throw new FileNotFoundException($"Fallback source file not found at '{info.FullName}'.", info.FullName);
        }

        if (info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new AllowlistViolationException(
                $"Refusing symlink or reparse point on fallback file: '{info.FullName}'.");
        }

        return info;
    }

    private static void ValidateOverrideMap(IReadOnlyDictionary<string, string>? overrides)
    {
        if (overrides is null)
        {
            return;
        }

        foreach ((string key, string mode) in overrides)
        {
            AllowlistRules.EnsureAllowedManifestPath(key);
            if (!AllowlistRules.IsValidInstallMode(mode))
            {
                throw new ManifestVerificationException(
                    $"Invalid install_mode override '{mode}' for '{key}'. Expected 'enforce' or 'if_missing'.");
            }
        }
    }

    private static string ResolveInstallMode(
        string normalizedPath,
        string? overrideMode,
        IReadOnlyDictionary<string, string>? overrideMap)
    {
        if (!string.IsNullOrEmpty(overrideMode))
        {
            if (!AllowlistRules.IsValidInstallMode(overrideMode))
            {
                throw new ManifestVerificationException(
                    $"Invalid install_mode '{overrideMode}' for '{normalizedPath}'. Expected 'enforce' or 'if_missing'.");
            }

            return overrideMode;
        }

        if (overrideMap is not null && overrideMap.TryGetValue(normalizedPath, out string? mappedMode))
        {
            return mappedMode;
        }

        return AllowlistRules.GetDefaultInstallMode(normalizedPath);
    }
}
