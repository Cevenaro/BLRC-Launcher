using System.IO;
using System.Text.Json;
using BlrClientUpdate.Protocol;

namespace BlrClientUpdate.Launcher;

/// <summary>
/// Remembers which game files exist only because a beta release added them. Launcher v1.0.7 shares the game folder, puts
/// changed files back by itself, but never deletes a file, and the game loads every DLC folder that it finds. So the
/// beta launcher has to remove what it added. The record is a small file in the <c>Live</c> folder of the game.
/// </summary>
public static class BetaFileRecord
{
    public const string FileName = "blrc-beta-files.json";

    private static string GetPath(string liveRoot) => Path.Combine(liveRoot, FileName);

    /// <summary>Path in the game folder, and the SHA-256 of every version that a beta release wrote there.</summary>
    public static Dictionary<string, List<string>> Load(string liveRoot)
    {
        try
        {
            string path = GetPath(liveRoot);
            return File.Exists(path)
                ? JsonSerializer.Deserialize<Dictionary<string, List<string>>>(File.ReadAllText(path)) ?? []
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    public static void Save(string liveRoot, Dictionary<string, List<string>> record)
    {
        string path = GetPath(liveRoot);
        if (record.Count == 0)
        {
            File.Delete(path);
            return;
        }

        string partial = path + ".partial";
        File.WriteAllText(partial, JsonSerializer.Serialize(record));
        File.Move(partial, path, overwrite: true);
    }

    /// <summary>
    /// Lists the recorded files that <paramref name="files"/> does not contain and that still have the content from the
    /// beta. A file that someone changed or replaced since then is not listed, so it is never deleted.
    /// </summary>
    public static async Task<IReadOnlyList<string>> FindLeftoversAsync(
        string liveRoot,
        IEnumerable<ManifestFileEntry> files,
        CancellationToken ct)
    {
        Dictionary<string, List<string>> record = Load(liveRoot);
        if (record.Count == 0)
        {
            return [];
        }

        var wanted = files.Select(static f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var leftovers = new List<string>();
        foreach ((string path, List<string> hashes) in record.OrderBy(static r => r.Key, StringComparer.Ordinal))
        {
            if (wanted.Contains(path) || hashes is null || !AllowlistRules.IsAllowedManifestPath(path))
            {
                continue;
            }

            string fullPath = AllowlistRules.ResolveSafeDestination(liveRoot, path);
            if (File.Exists(fullPath) &&
                hashes.Contains(await Sha256Helper.ComputeFileHexAsync(fullPath, ct).ConfigureAwait(false)))
            {
                leftovers.Add(path);
            }
        }

        return leftovers;
    }

    /// <summary>Deletes a leftover file, and the DLC folders that are empty afterwards.</summary>
    public static void Delete(string liveRoot, string relativePath)
    {
        string fullPath = AllowlistRules.ResolveSafeDestination(liveRoot, relativePath);
        File.Delete(fullPath);

        string dlcRoot = Path.GetFullPath(Path.Combine(liveRoot, BlrConstants.DlcDirectoryPrefix)).TrimEnd(Path.DirectorySeparatorChar);
        string? folder = Path.GetDirectoryName(fullPath);
        while (folder is not null &&
               folder.StartsWith(dlcRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
               !Directory.EnumerateFileSystemEntries(folder).Any())
        {
            Directory.Delete(folder);
            folder = Path.GetDirectoryName(folder);
        }
    }
}
