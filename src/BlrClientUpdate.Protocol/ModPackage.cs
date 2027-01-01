using System.IO.Compression;
using System.Text;

namespace BlrClientUpdate.Protocol;

/// <summary>One file of a map mod. <c>FoxMapInfo.ini</c> is written again and has <paramref name="Content"/>, the others are read from the folder.</summary>
public sealed record ModPackageFile(ModFile File, string? SourcePath, byte[]? Content)
{
    public Stream Open() => Content is not null
        ? new MemoryStream(Content, writable: false)
        : new FileStream(SourcePath!, FileMode.Open, FileAccess.Read, FileShare.Read);
}

/// <summary>The files and the descriptor of a map that the SDK baked for v1.40.</summary>
public sealed record ModPackage(ModDescriptor Mod, IReadOnlyList<ModPackageFile> Files)
{
    private const string MapSection = "FoxDataProvider_MapInfo";
    private const long MaxUnpackedBytes = 2L * 1024 * 1024 * 1024;

    private static readonly HashSet<string> MapKeys = new(StringComparer.Ordinal)
    {
        "FriendlyName", "MapName", "PreviewImageMarkup", "+SupportedGameModes"
    };

    /// <summary>
    /// Reads a baked map folder and checks that it holds only a map. The settings and the script package of the bake are
    /// left out: the game registers a mod map from <c>FoxMapInfo.ini</c> alone. Without a name, the mod gets the name of
    /// its first map. Without an id, it is a custom map. Throws <see cref="ManifestVerificationException"/>.
    /// </summary>
    public static async Task<ModPackage> ReadAsync(
        string folder, string? id, string? name, string version, string author, string description, CancellationToken ct)
    {
        string mapInfoPath = Path.Combine(folder, ModRules.MapInfoFile);
        if (!File.Exists(mapInfoPath))
        {
            throw new ManifestVerificationException($"{folder} has no {ModRules.MapInfoFile}. Select the folder of one baked map.");
        }

        (List<ModMap> maps, byte[] mapInfo) = ReadMapInfo(await File.ReadAllLinesAsync(mapInfoPath, ct).ConfigureAwait(false));
        var files = new List<ModPackageFile>
        {
            new(new ModFile(ModRules.MapInfoFile, mapInfo.Length, Sha256Helper.ComputeHex(mapInfo)), null, mapInfo)
        };
        foreach (string path in Directory.EnumerateFiles(folder).Order(StringComparer.OrdinalIgnoreCase))
        {
            string file = Path.GetFileName(path);
            if (file.EndsWith(".ini", StringComparison.OrdinalIgnoreCase) || file.EndsWith("Script_SF.upk", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (file.EndsWith(".upk", StringComparison.OrdinalIgnoreCase) && MapPackageCheck.FindProblem(path) is { } problem)
            {
                throw new ManifestVerificationException(problem);
            }

            string sha256 = await Sha256Helper.ComputeFileHexAsync(path, ct).ConfigureAwait(false);
            files.Add(new ModPackageFile(new ModFile(file, new FileInfo(path).Length, sha256), path, null));
        }

        var mod = new ModDescriptor(ModRules.Format, ModRules.MapKind, ModRules.Game, id ?? ModRules.CustomId(files.Select(static f => f.File)), name ?? maps.FirstOrDefault()?.Name ?? string.Empty, version, author, description, maps,
            [.. files.Select(static f => f.File)]);
        ModRules.Check(mod);
        return new ModPackage(mod, files);
    }

    /// <summary>Unpacks the .zip file of one map: only the map files that are in the folder of <c>FoxMapInfo.ini</c>.</summary>
    public static async Task UnpackAsync(string path, string folder, CancellationToken ct)
    {
        using ZipArchive zip = ZipFile.OpenRead(path);
        ZipArchiveEntry[] lists = [.. zip.Entries.Where(static e => e.Name.Equals(ModRules.MapInfoFile, StringComparison.OrdinalIgnoreCase))];
        if (lists.Length != 1)
        {
            throw new InvalidDataException(lists.Length == 0
                ? $"This .zip file has no {ModRules.MapInfoFile}. Select the file of a baked map."
                : $"This .zip file has more than one map. Unpack the file, then select the {ModRules.MapInfoFile} of one map.");
        }

        string parent = lists[0].FullName[..^lists[0].Name.Length];
        Directory.CreateDirectory(folder);
        byte[] buffer = new byte[1 << 20];
        long left = MaxUnpackedBytes;
        foreach (ZipArchiveEntry entry in zip.Entries.Where(e => e.FullName == parent + e.Name && Path.GetExtension(e.Name).ToLowerInvariant() is ".upk" or ".tfc" or ".ini"))
        {
            if (!ModRules.IsMapFile(entry.Name))
            {
                throw new InvalidDataException($"The file name '{entry.Name}' is not allowed.");
            }

            if (File.Exists(Path.Combine(folder, entry.Name)))
            {
                throw new InvalidDataException($"This .zip file has {entry.Name} two times.");
            }

            await using Stream source = entry.Open();
            await using var output = new FileStream(Path.Combine(folder, entry.Name), FileMode.CreateNew);
            int read;
            while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                if ((left -= read) < 0)
                {
                    throw new InvalidDataException("The map is larger than 2 GB.");
                }

                await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Returns the first reason why the files of an installed custom map are more than a map, or null. Hashes no file.</summary>
    public static string? FindProblem(string folder, ModDescriptor mod)
    {
        string mapInfo = Path.Combine(folder, ModRules.MapInfoFile);
        try
        {
            if (!File.ReadAllBytes(mapInfo).AsSpan().SequenceEqual(ReadMapInfo(File.ReadAllLines(mapInfo)).Content))
            {
                return $"{ModRules.MapInfoFile} contains more than a map list.";
            }
        }
        catch (ManifestVerificationException ex)
        {
            return ex.Message;
        }

        return mod.Files.Where(static f => f.Path.EndsWith(".upk", StringComparison.OrdinalIgnoreCase))
            .Select(f => MapPackageCheck.FindProblem(Path.Combine(folder, f.Path))).FirstOrDefault(static p => p is not null);
    }

    private static (List<ModMap> Maps, byte[] Content) ReadMapInfo(IEnumerable<string> lines)
    {
        var maps = new List<ModMap>();
        var text = new StringBuilder();
        List<string>? modes = null;
        foreach (string line in lines.Select(static l => l.Trim()).Where(static l => l.Length > 0 && l[0] != ';'))
        {
            if (line[0] == '[')
            {
                string[] section = line.Trim('[', ']').Split(' ', 2);
                modes = section.Length == 2 && section[1] == MapSection ? [] : null;
                if (modes is not null)
                {
                    maps.Add(new ModMap(string.Empty, section[0], section[0], modes));
                    text.Append(line).Append("\r\n");
                }

                continue;
            }

            if (modes is null)
            {
                continue;
            }

            string[] pair = line.Split('=', 2);
            if (pair.Length != 2 || !(MapKeys.Contains(pair[0]) || (pair[0].StartsWith('+') && pair[0].EndsWith("StreamNames", StringComparison.Ordinal))))
            {
                throw new ManifestVerificationException($"{ModRules.MapInfoFile}: the line '{line}' is not allowed.");
            }

            switch (pair[0])
            {
                case "MapName":
                    maps[^1] = maps[^1] with { Map = pair[1] };
                    break;
                case "FriendlyName":
                    maps[^1] = maps[^1] with { Name = pair[1] };
                    break;
                case "+SupportedGameModes":
                    modes.Add(pair[1] == "S+D" ? "SND" : pair[1]);
                    break;
            }

            text.Append(line).Append("\r\n");
        }

        return (maps, Encoding.UTF8.GetBytes(text.ToString()));
    }
}
