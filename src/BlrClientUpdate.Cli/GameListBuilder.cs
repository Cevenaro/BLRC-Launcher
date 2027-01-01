using System.IO.Compression;
using System.Security.Cryptography;
using BlrClientUpdate.Protocol;

namespace BlrClientUpdate.Cli;

/// <summary>A new game list and the files of the source that are not in it.</summary>
public sealed record GameListResult(GameInstallList List, IReadOnlyList<string> LeftOut);

/// <summary>
/// Lists and hashes the files of a clean stock v1.40 game for the launcher's installer, from the <c>Live</c> folder or
/// from a <c>.zip</c> of it. Nothing is uploaded.
/// </summary>
public static class GameListBuilder
{
    private static readonly string[] LeftOutExtensions = [".log", ".bak", ".partial", ".7z", ".zip", ".rar"];

    /// <summary>Lists a <c>Live</c> folder that will be hosted as single files, at the same relative paths.</summary>
    public static async Task<GameListResult> FromFolderAsync(string live, StockExePin? stockExe = null, CancellationToken ct = default)
    {
        string root = Path.GetFullPath(live);
        if (!Directory.Exists(root))
        {
            throw new CliUsageException($"Folder '{root}' does not exist.");
        }

        var files = new List<GameFileEntry>();
        var leftOut = new List<string>();
        foreach (string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            string path = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (IsLeftOut(path))
            {
                leftOut.Add(path);
                continue;
            }

            long size = new FileInfo(file).Length;
            string sha256 = await Sha256Helper.ComputeFileHexAsync(file, ct).ConfigureAwait(false);
            files.Add(new GameFileEntry(path, size, sha256, GameInstallRules.GetInstallMode(path), path, 0, size, GameInstallRules.PackingNone));
        }

        return Finish(files, leftOut, stockExe);
    }

    /// <summary>Lists a <c>.zip</c> that will be hosted as it is, under the same file name.</summary>
    public static async Task<GameListResult> FromZipAsync(string zipFile, StockExePin? stockExe = null, CancellationToken ct = default)
    {
        await using var zip = new FileStream(zipFile, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true);
        IReadOnlyList<ZipIndexEntry> entries = ZipIndex.Read(zip);

        // The archive can hold the game at any depth, such as "Blacklight Retribution/Live/Binaries/Win32/BLR.exe".
        string[] prefixes = entries
            .Where(static e => ("/" + e.Name).EndsWith("/" + BlrConstants.StockExeRelativePath, StringComparison.OrdinalIgnoreCase))
            .Select(static e => e.Name[..^BlrConstants.StockExeRelativePath.Length])
            .ToArray();
        if (prefixes.Length != 1)
        {
            throw new CliUsageException($"The .zip must contain {BlrConstants.StockExeRelativePath} exactly once. Found: {prefixes.Length}.");
        }

        var files = new List<GameFileEntry>();
        var leftOut = new List<string>();
        foreach (ZipIndexEntry entry in entries)
        {
            string path = entry.Name.StartsWith(prefixes[0], StringComparison.Ordinal) ? entry.Name[prefixes[0].Length..] : string.Empty;
            if (path.Length == 0 || IsLeftOut(path))
            {
                leftOut.Add(entry.Name);
                continue;
            }

            string sha256 = await HashAsync(zip, entry, ct).ConfigureAwait(false);
            files.Add(new GameFileEntry(
                path, entry.Size, sha256, GameInstallRules.GetInstallMode(path), Path.GetFileName(zipFile), entry.Offset, entry.PackedSize, entry.Packing));
        }

        return Finish(files, leftOut, stockExe);
    }

    private static bool IsLeftOut(string path)
        => path.Equals(BlrConstants.Dinput8RelativePath, StringComparison.OrdinalIgnoreCase) ||
           path.Equals(BlrConstants.BlrIniRelativePath, StringComparison.OrdinalIgnoreCase) ||
           path.StartsWith(GameInstallRules.StateFolder + "/", StringComparison.OrdinalIgnoreCase) ||
           path.Contains(".before-", StringComparison.OrdinalIgnoreCase) ||
           Path.GetFileName(path).Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase) ||
           LeftOutExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    private static GameListResult Finish(List<GameFileEntry> files, List<string> leftOut, StockExePin? stockExe)
    {
        var list = new GameInstallList(
            GameInstallRules.Kind,
            GameInstallRules.Format,
            ManifestSerializer.FormatTimestampUtc(DateTimeOffset.UtcNow),
            stockExe ?? StockExePin.Default,
            [.. files.OrderBy(static f => f.Path, StringComparer.Ordinal)]);
        GameInstallRules.Validate(list, stockExe);
        leftOut.Sort(StringComparer.Ordinal);
        return new GameListResult(list, leftOut);
    }

    /// <summary>Unpacks the file from the position that goes into the list, so a wrong position can't be signed.</summary>
    private static async Task<string> HashAsync(Stream zip, ZipIndexEntry entry, CancellationToken ct)
    {
        zip.Position = entry.Offset;
        await using Stream? inflated = entry.Packing == GameInstallRules.PackingDeflate
            ? new DeflateStream(zip, CompressionMode.Decompress, leaveOpen: true)
            : null;
        Stream content = inflated ?? zip;

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        uint crc = uint.MaxValue;
        long left = entry.Size;
        while (left > 0)
        {
            int read = await content.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)), ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            hash.AppendData(buffer, 0, read);
            for (int i = 0; i < read; i++)
            {
                crc = CrcTable[(crc ^ buffer[i]) & 0xFF] ^ (crc >> 8);
            }

            left -= read;
        }

        return left == 0 && ~crc == entry.Crc32
            ? Convert.ToHexStringLower(hash.GetHashAndReset())
            : throw new ManifestVerificationException($"This .zip can't be used: '{entry.Name}' is damaged.");
    }

    private static readonly uint[] CrcTable = [.. Enumerable.Range(0, 256).Select(static n =>
    {
        uint value = (uint)n;
        for (int bit = 0; bit < 8; bit++)
        {
            value = (value & 1) != 0 ? 0xEDB88320 ^ (value >> 1) : value >> 1;
        }

        return value;
    })];
}
