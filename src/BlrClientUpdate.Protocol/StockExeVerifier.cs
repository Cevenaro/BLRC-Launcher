using System.Diagnostics.CodeAnalysis;

namespace BlrClientUpdate.Protocol;

/// <summary>
/// Read-only verification of untouched stock v1.40 <c>BLR.exe</c> (<c>Binaries/Win32/BLR.exe</c>).
/// Never creates, modifies, or deletes files on disk.
/// </summary>
public static class StockExeVerifier
{
    /// <summary>
    /// Returns the expected full filesystem path to <c>Binaries/Win32/BLR.exe</c> under <paramref name="liveRoot"/>.
    /// </summary>
    public static string GetExpectedExePath(string liveRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(liveRoot);
        return Path.Combine(Path.GetFullPath(liveRoot), "Binaries", "Win32", "BLR.exe");
    }

    /// <summary>
    /// Accepts either a <c>&lt;Live&gt;</c> directory path or <c>&lt;Live&gt;\Binaries\Win32\BLR.exe</c>,
    /// verifies that <c>BLR.exe</c> matches the expected stock byte size and SHA-256 without writing to disk,
    /// and returns the resolved <c>Live</c> directory path. Throws <see cref="StockExeException"/> otherwise.
    /// </summary>
    public static string VerifyStockExe(
        string exeOrLivePath,
        long expectedSize = BlrConstants.StockExeSize,
        string expectedSha256 = BlrConstants.StockExeSha256)
    {
        (string liveRoot, FileInfo exeInfo) = ResolveAndCheckMetadata(exeOrLivePath, expectedSize, expectedSha256);

        string actualHash;
        try
        {
            actualHash = Sha256Helper.ComputeFileHex(exeInfo.FullName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new StockExeException($"Could not read BLR.exe at '{exeInfo.FullName}': {ex.Message}", ex);
        }

        if (!Sha256Helper.FixedTimeEqualsHex(actualHash, expectedSha256))
        {
            throw new StockExeException(
                $"BLR.exe SHA-256 mismatch (not untouched stock v1.40). Expected {expectedSha256.ToLowerInvariant()}, got {actualHash}.");
        }

        return liveRoot;
    }

    /// <summary>
    /// Asynchronous counterpart to <see cref="VerifyStockExe"/>.
    /// </summary>
    public static async Task<string> VerifyStockExeAsync(
        string exeOrLivePath,
        long expectedSize = BlrConstants.StockExeSize,
        string expectedSha256 = BlrConstants.StockExeSha256,
        CancellationToken cancellationToken = default)
    {
        (string liveRoot, FileInfo exeInfo) = ResolveAndCheckMetadata(exeOrLivePath, expectedSize, expectedSha256);

        string actualHash;
        try
        {
            actualHash = await Sha256Helper.ComputeFileHexAsync(exeInfo.FullName, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new StockExeException($"Could not read BLR.exe at '{exeInfo.FullName}': {ex.Message}", ex);
        }

        if (!Sha256Helper.FixedTimeEqualsHex(actualHash, expectedSha256))
        {
            throw new StockExeException(
                $"BLR.exe SHA-256 mismatch (not untouched stock v1.40). Expected {expectedSha256.ToLowerInvariant()}, got {actualHash}.");
        }

        return liveRoot;
    }

    /// <summary>
    /// Non-throwing wrapper around <see cref="VerifyStockExe"/>.
    /// </summary>
    public static bool TryVerifyStockExe(
        string? exeOrLivePath,
        [NotNullWhen(true)] out string? resolvedLiveRoot,
        [NotNullWhen(false)] out string? errorMessage,
        long expectedSize = BlrConstants.StockExeSize,
        string expectedSha256 = BlrConstants.StockExeSha256)
    {
        try
        {
            resolvedLiveRoot = VerifyStockExe(exeOrLivePath ?? string.Empty, expectedSize, expectedSha256);
            errorMessage = null;
            return true;
        }
        catch (StockExeException ex)
        {
            resolvedLiveRoot = null;
            errorMessage = ex.Message;
            return false;
        }
    }

    private static (string LiveRoot, FileInfo ExeInfo) ResolveAndCheckMetadata(
        string exeOrLivePath,
        long expectedSize,
        string expectedSha256)
    {
        if (string.IsNullOrWhiteSpace(exeOrLivePath))
        {
            throw new StockExeException("Game path must not be empty.");
        }

        if (!Sha256Helper.IsValidHexSha256(expectedSha256, allowUppercase: true))
        {
            throw new StockExeException($"Invalid expected SHA-256 pin '{expectedSha256}'.");
        }

        string fullInput;
        try
        {
            fullInput = Path.GetFullPath(exeOrLivePath.Trim());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new StockExeException($"Invalid path '{exeOrLivePath}': {ex.Message}", ex);
        }

        string liveRoot;
        string exePath;

        if (Directory.Exists(fullInput))
        {
            liveRoot = fullInput.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            exePath = Path.Combine(liveRoot, "Binaries", "Win32", "BLR.exe");
            if (!File.Exists(exePath))
            {
                throw new StockExeException($"BLR.exe was not found at '{exePath}'.");
            }
        }
        else if (File.Exists(fullInput))
        {
            var selectedFile = new FileInfo(fullInput);
            if (!string.Equals(selectedFile.Name, "BLR.exe", StringComparison.OrdinalIgnoreCase))
            {
                throw new StockExeException($"Selected file '{selectedFile.Name}' is not BLR.exe.");
            }

            DirectoryInfo? win32Dir = selectedFile.Directory;
            DirectoryInfo? binariesDir = win32Dir?.Parent;
            DirectoryInfo? liveDir = binariesDir?.Parent;

            if (win32Dir is null ||
                binariesDir is null ||
                liveDir is null ||
                !string.Equals(win32Dir.Name, "Win32", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(binariesDir.Name, "Binaries", StringComparison.OrdinalIgnoreCase))
            {
                throw new StockExeException("BLR.exe must reside inside <Live>/Binaries/Win32/BLR.exe.");
            }

            exePath = selectedFile.FullName;
            liveRoot = liveDir.FullName.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        else
        {
            throw new StockExeException($"Path '{exeOrLivePath}' does not exist.");
        }

        var exeInfo = new FileInfo(exePath);
        if (!exeInfo.Exists)
        {
            throw new StockExeException($"BLR.exe was not found at '{exePath}'.");
        }

        if (exeInfo.Length != expectedSize)
        {
            throw new StockExeException(
                $"BLR.exe size mismatch (not untouched stock v1.40). Expected {expectedSize:N0} bytes, got {exeInfo.Length:N0} bytes.");
        }

        return (liveRoot, exeInfo);
    }
}
