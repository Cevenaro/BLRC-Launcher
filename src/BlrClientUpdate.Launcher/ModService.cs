using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using BlrClientUpdate.P2P;
using BlrClientUpdate.Protocol;
using Microsoft.VisualBasic.FileIO;

namespace BlrClientUpdate.Launcher;

/// <summary>A mod on the whitelist of the main server. Its signature is checked.</summary>
public sealed record ListedMod(ModDescriptor Mod, SignedMod Signed, bool Approved);

public enum ModState
{
    Ready,
    Problem,
    Unverified,
    Refused
}

/// <summary>One row of the Mods screen. A map that was copied by hand has no mod id: <paramref name="Id"/> is empty and <paramref name="Folder"/> is its folder.</summary>
public sealed record InstalledMod(string Id, ModDescriptor? Mod, ModState State, string Text, string? Folder = null);

/// <summary>
/// The map mods of one installation: the whitelist of the main server and the folder <c>Mods</c> beside the game
/// (<c>Mods\&lt;id&gt;\mod.json</c> and <c>Mods\&lt;id&gt;\files</c>). Every file list must have a signature of the pinned key.
/// </summary>
public sealed class ModService
{
    private const string DescriptorFile = "mod.json";
    private const string OfficialMapFolder = "Maps302";
    private const int MaxListBytes = 8 * 1024 * 1024;

    private static readonly HttpClient Http = new(new SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(8) })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    private readonly Uri _listUri;
    private readonly string _publicKey;
    private readonly string _root;
    private readonly string _mapFolders;
    private readonly string _gamePackages;
    private Uri? _filesUri;

    public ModService(string installRoot, string serverHost, string publicKey)
    {
        Uri helper = HelperSessionClient.BuildHelperWebSocketUri(serverHost);
        _listUri = new UriBuilder(helper) { Scheme = helper.Scheme == "wss" ? "https" : "http", Path = "/mods" }.Uri;
        _publicKey = publicKey;
        _root = Path.Combine(installRoot, "Mods");
        _mapFolders = Path.Combine(installRoot, "FoxGame", "DLC", "PCConsole");
        _gamePackages = Path.Combine(installRoot, "FoxGame", "CookedPCConsole");
    }

    public IReadOnlyList<ListedMod> Listed { get; private set; } = [];

    /// <summary>Reads the whitelist. A mod without a valid signature of the pinned key is left out.</summary>
    public async Task RefreshAsync(CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        using HttpResponseMessage response = await SendAsync(_listUri, timeout.Token).ConfigureAwait(false);
        await response.Content.LoadIntoBufferAsync(MaxListBytes, timeout.Token).ConfigureAwait(false);
        ModList list = JsonSerializer.Deserialize<ModList>(await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false), ProtocolJson.Options)
                       ?? throw new InvalidDataException("The mod list of the server is empty.");
        var listed = new List<ListedMod>();
        foreach (ModListRow row in list.Mods)
        {
            var signed = new SignedMod(row.SignedMod, row.Signature);
            if (TryVerify(signed) is { } mod)
            {
                listed.Add(new ListedMod(mod, signed, row.Status == "approved"));
            }
        }

        _filesUri = Uri.TryCreate(list.FilesUrl, UriKind.Absolute, out Uri? files) && (files.Scheme == Uri.UriSchemeHttps || files.IsLoopback) ? files : null;
        Listed = listed;
    }

    /// <summary>All installed mods with their state, then the maps that were copied by hand. Hashes every file.</summary>
    public async Task<IReadOnlyList<InstalledMod>> InspectAsync(CancellationToken ct = default)
    {
        var rows = new List<InstalledMod>();
        foreach (string id in InstalledIds())
        {
            ListedMod? listed = Listed.FirstOrDefault(m => m.Mod.Id == id);
            ModDescriptor? mod = ReadInstalled(id) is { } signed ? TryVerify(signed) : null;
            string? problem = FindProblem(id) ?? (await FindChangedFileAsync(id, mod!, ct).ConfigureAwait(false) is { } file
                ? $"{file} was changed. Download the mod again."
                : null);
            rows.Add(new InstalledMod(id, mod ?? listed?.Mod, problem is null ? ModState.Ready : ModState.Problem, problem ?? "Ready"));
        }

        foreach (string folder in HandCopiedFolders())
        {
            string[] files = [.. Directory.EnumerateFiles(folder).Select(static f => Path.GetFileName(f)!)];
            InstalledMod? twin = rows.FirstOrDefault(r => r.Mod is not null && r.Mod.Files.Any(
                f => f.Path != ModRules.MapInfoFile && files.Contains(f.Path, StringComparer.OrdinalIgnoreCase)));
            rows.Add(twin is null
                ? await InspectCustomMapAsync(folder, ct).ConfigureAwait(false)
                : new InstalledMod(string.Empty, null, ModState.Problem, $"Conflict with {twin.Mod!.Name}. The game ignores this copy.", folder));
        }

        return rows;
    }

    private async Task<InstalledMod> InspectCustomMapAsync(string folder, CancellationToken ct)
    {
        try
        {
            ModPackage package = await ModPackage.ReadAsync(folder, "custom", null, "0", "unknown", string.Empty, ct).ConfigureAwait(false);
            HashSet<string> game = GameFiles();
            ModFile? replaced = package.Mod.Files.FirstOrDefault(f => f.Path != ModRules.MapInfoFile && game.Contains(f.Path));
            return replaced is null
                ? new InstalledMod(string.Empty, package.Mod, ModState.Unverified, "Unverified. This map is not on the whitelist. The game does not load it.", folder)
                : new InstalledMod(string.Empty, null, ModState.Refused, $"Refused. {replaced.Path} has the name of a game file.", folder);
        }
        catch (Exception ex) when (ex is ManifestVerificationException or IOException or UnauthorizedAccessException)
        {
            return new InstalledMod(string.Empty, null, ModState.Refused, $"Refused. {ex.Message}", folder);
        }
    }

    /// <summary>What stops the player from using these mods, one sentence for each mod. The game itself checks the content of the files.</summary>
    public async Task<IReadOnlyList<string>> FindProblemsAsync(IReadOnlyList<string> ids, CancellationToken ct = default)
    {
        if (!await HasListAsync(ct).ConfigureAwait(false))
        {
            return ["The mod list of the server is not available. Try again."];
        }

        return [.. ids.Select(id => FindProblem(id) is { } problem ? $"{Listed.FirstOrDefault(m => m.Mod.Id == id)?.Mod.Name ?? id}: {problem}" : null)
            .OfType<string>()];
    }

    /// <summary>The mods that the player can host. The game can load only one of two mods with the same map or file name.</summary>
    public async Task<IReadOnlyList<ModDescriptor>> ListForMenuAsync(CancellationToken ct = default)
    {
        if (!await HasListAsync(ct).ConfigureAwait(false))
        {
            return [];
        }

        var mods = new List<ModDescriptor>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string id in InstalledIds().Where(id => FindProblem(id) is null))
        {
            ModDescriptor mod = Listed.First(m => m.Mod.Id == id).Mod;
            string[] names = [.. mod.Maps.SelectMany(static m => (string[])[m.Map, m.Entry]).Concat(mod.Files.Select(static f => f.Path)).Except([ModRules.MapInfoFile], StringComparer.OrdinalIgnoreCase)];
            if (!names.Any(used.Contains) &&
                await MatchesAsync(Path.Combine(FilesFolder(id), ModRules.MapInfoFile), MapInfoOf(mod), ct).ConfigureAwait(false))
            {
                used.UnionWith(names);
                mods.Add(mod);
            }
        }

        return mods;
    }

    /// <summary>The lines that the game reads, as in the server list of the main server. The create menu needs only the map list of a mod.</summary>
    public static string MenuLines(IEnumerable<ModDescriptor> mods)
        => string.Concat(mods.Select(static m => $"N|{m.Id}|{m.Name.Replace('|', ' ')}\nF|{m.Id}|{MapInfoOf(m).Path}|{MapInfoOf(m).Size}|{MapInfoOf(m).Sha256}\n"));

    /// <summary>Checks every file of these mods and keeps the files open for a hosted match. Throws <see cref="InvalidDataException"/>.</summary>
    public async Task<HostedMods> OpenAsync(IReadOnlyList<string> ids, CancellationToken ct)
    {
        if (await FindProblemsAsync(ids, ct).ConfigureAwait(false) is { Count: > 0 } problems)
        {
            throw new InvalidDataException(string.Join(' ', problems));
        }

        var files = new List<Stream>();
        try
        {
            ModDescriptor[] mods = [.. ids.Select(id => Listed.First(m => m.Mod.Id == id).Mod)];
            foreach ((ModDescriptor mod, ModFile file) in mods.SelectMany(static m => m.Files.Select(f => (m, f))))
            {
                var stream = new FileStream(Path.Combine(FilesFolder(mod.Id), file.Path), FileMode.Open, FileAccess.Read, FileShare.Read);
                files.Add(stream);
                if (stream.Length != file.Size || Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false)) != file.Sha256)
                {
                    throw new InvalidDataException($"{mod.Name}: {file.Path} was changed. Download the mod again.");
                }
            }

            return new HostedMods([.. mods.Select(m => new HostedMod(m, FilesFolder(m.Id)))], files);
        }
        catch
        {
            files.ForEach(static f => f.Dispose());
            throw;
        }
    }

    /// <summary>Downloads a mod, or replaces the installed one. Files that are here already are not downloaded again.</summary>
    public async Task InstallAsync(string id, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        ListedMod listed = Listed.FirstOrDefault(m => m.Mod.Id == id && m.Approved) ?? throw new InvalidDataException("This mod is not on the whitelist.");
        string staging = Path.Combine(_root, ".download", id);
        DeleteFolder(staging);
        Directory.CreateDirectory(Path.Combine(staging, "files"));
        long done = 0;
        foreach (ModFile file in listed.Mod.Files)
        {
            string target = Path.Combine(staging, "files", file.Path);
            string present = Path.Combine(FilesFolder(id), file.Path);
            if (await MatchesAsync(present, file, ct).ConfigureAwait(false))
            {
                File.Copy(present, target);
            }
            else
            {
                await DownloadAsync(file, target, bytes => progress?.Report((double)(done + bytes) / listed.Mod.Size), ct).ConfigureAwait(false);
            }

            done += file.Size;
            progress?.Report((double)done / listed.Mod.Size);
        }

        await WriteDescriptorAsync(staging, listed.Signed, ct).ConfigureAwait(false);
        Remove(id);
        Directory.Move(staging, Path.Combine(_root, id));
    }

    /// <summary>Removes a mod. Fails before it deletes a file when the game uses the mod.</summary>
    public void Remove(string id)
    {
        string folder = Path.Combine(_root, id);
        if (!ModRules.IsValidId(id) || !Directory.Exists(folder))
        {
            return;
        }

        string removed = Path.Combine(_root, ".download", $"{id}.removed");
        DeleteFolder(removed);
        Directory.CreateDirectory(Path.GetDirectoryName(removed)!);
        Directory.Move(folder, removed);
        DeleteFolder(removed);
    }

    /// <summary>Moves a map that was copied by hand to the Recycle Bin.</summary>
    public void RemoveCustomMap(string folder)
    {
        if (HandCopiedFolders().Contains(folder, StringComparer.OrdinalIgnoreCase))
        {
            FileSystem.DeleteDirectory(folder, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
        }
    }

    /// <summary>
    /// Moves maps that were copied by hand into <c>Mods</c> when each package is the same as in a mod on the whitelist.
    /// Returns the names of these mods.
    /// </summary>
    public async Task<IReadOnlyList<string>> MoveKnownMapsAsync(CancellationToken ct = default)
    {
        var moved = new List<string>();
        foreach (string folder in HandCopiedFolders().ToArray())
        {
            foreach (ListedMod listed in Listed.Where(m => m.Approved && !Directory.Exists(Path.Combine(_root, m.Mod.Id))))
            {
                ModFile mapInfo = MapInfoOf(listed.Mod);
                ModFile[] packages = [.. listed.Mod.Files.Where(f => f != mapInfo)];
                if (!packages.All(f => new FileInfo(Path.Combine(folder, f.Path)) is { Exists: true } info && info.Length == f.Size))
                {
                    continue;
                }

                bool same = true;
                foreach (ModFile file in packages)
                {
                    same = same && await MatchesAsync(Path.Combine(folder, file.Path), file, ct).ConfigureAwait(false);
                }

                if (!same)
                {
                    continue;
                }

                string staging = Path.Combine(_root, ".download", listed.Mod.Id);
                DeleteFolder(staging);
                Directory.CreateDirectory(staging);
                string newMapInfo = Path.Combine(staging, "map-info");
                await DownloadAsync(mapInfo, newMapInfo, null, ct).ConfigureAwait(false);
                await WriteDescriptorAsync(staging, listed.Signed, ct).ConfigureAwait(false);
                Directory.Move(folder, Path.Combine(staging, "files"));
                File.Move(newMapInfo, Path.Combine(staging, "files", mapInfo.Path), overwrite: true);
                Directory.Move(staging, Path.Combine(_root, listed.Mod.Id));
                moved.Add(listed.Mod.Name);
                break;
            }
        }

        return moved;
    }

    private IEnumerable<string> InstalledIds()
        => Directory.Exists(_root)
            ? Directory.EnumerateDirectories(_root).Select(static d => Path.GetFileName(d)!).Where(ModRules.IsValidId).Order(StringComparer.Ordinal)
            : [];

    private IEnumerable<string> HandCopiedFolders()
        => Directory.Exists(_mapFolders)
            ? Directory.EnumerateDirectories(_mapFolders).Where(static d =>
                !Path.GetFileName(d).Equals(OfficialMapFolder, StringComparison.OrdinalIgnoreCase) &&
                Directory.EnumerateFiles(d, "*" + ModRules.MapInfoFile).Any())
            : [];

    private HashSet<string> GameFiles()
        => new[] { _gamePackages }.Concat(Directory.EnumerateDirectories(_mapFolders).Except(HandCopiedFolders()))
            .Where(Directory.Exists)
            .SelectMany(static d => Directory.EnumerateFiles(d).Select(static f => Path.GetFileName(f)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private async Task<bool> HasListAsync(CancellationToken ct)
    {
        try
        {
            await RefreshAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or InvalidDataException)
        {
            return Listed.Count > 0;
        }
    }

    private static ModFile MapInfoOf(ModDescriptor mod) => mod.Files.First(static f => f.Path.Equals(ModRules.MapInfoFile, StringComparison.OrdinalIgnoreCase));

    private string FilesFolder(string id) => Path.Combine(_root, id, "files");

    private string? FindProblem(string id)
    {
        ListedMod? listed = Listed.FirstOrDefault(m => m.Mod.Id == id);
        if (listed is not { Approved: true })
        {
            return listed is null ? "Not on the whitelist. The game does not load it." : "Blocked by the server. The game does not load it.";
        }

        if (ReadInstalled(id) is not { } installed)
        {
            return "Not installed. Open Mods in the launcher to download it.";
        }

        if (TryVerify(installed) is not { } mod)
        {
            return "The signature is not valid. Download the mod again.";
        }

        if (installed.Text != listed.Signed.Text)
        {
            return $"Version {mod.Version} is installed, the server uses {listed.Mod.Version}. Download the mod again.";
        }

        ModFile? wrong = mod.Files.FirstOrDefault(f => new FileInfo(Path.Combine(FilesFolder(id), f.Path)) is not { Exists: true } info || info.Length != f.Size);
        return wrong is null ? null : $"{wrong.Path} is missing or was changed. Download the mod again.";
    }

    private async Task<string?> FindChangedFileAsync(string id, ModDescriptor mod, CancellationToken ct)
    {
        foreach (ModFile file in mod.Files)
        {
            if (!await MatchesAsync(Path.Combine(FilesFolder(id), file.Path), file, ct).ConfigureAwait(false))
            {
                return file.Path;
            }
        }

        return null;
    }

    private SignedMod? ReadInstalled(string id)
    {
        try
        {
            return JsonSerializer.Deserialize<SignedMod>(File.ReadAllText(Path.Combine(_root, id, DescriptorFile)), ProtocolJson.Options);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private ModDescriptor? TryVerify(SignedMod signed)
    {
        try
        {
            return signed.Verify([_publicKey]);
        }
        catch (ManifestVerificationException)
        {
            return null;
        }
    }

    private static Task WriteDescriptorAsync(string folder, SignedMod signed, CancellationToken ct)
        => File.WriteAllTextAsync(Path.Combine(folder, DescriptorFile), JsonSerializer.Serialize(signed, ProtocolJson.IndentedOptions), ct);

    private static async Task<bool> MatchesAsync(string path, ModFile file, CancellationToken ct)
        => new FileInfo(path) is { Exists: true } info && info.Length == file.Size &&
           await Sha256Helper.ComputeFileHexAsync(path, ct).ConfigureAwait(false) == file.Sha256;

    private async Task DownloadAsync(ModFile file, string target, Action<long>? progress, CancellationToken ct)
    {
        Uri uri = new(_filesUri ?? throw new InvalidDataException("The server has no download address for mods."), $"files/{file.Sha256}");
        using HttpResponseMessage response = await SendAsync(uri, ct).ConfigureAwait(false);
        await using Stream source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using FileStream output = File.Create(target);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[1 << 20];
        long size = 0;
        while (true)
        {
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
            stall.CancelAfter(TimeSpan.FromSeconds(30));
            int read = await source.ReadAsync(buffer, stall.Token).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            size += read;
            if (size > file.Size)
            {
                break;
            }

            hash.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            progress?.Invoke(size);
        }

        if (size != file.Size || Convert.ToHexStringLower(hash.GetHashAndReset()) != file.Sha256)
        {
            throw new InvalidDataException($"{file.Path}: the download is not the approved file.");
        }
    }

    private static async Task<HttpResponseMessage> SendAsync(Uri uri, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.UserAgent.ParseAdd(BlrConstants.UserAgent);
        HttpResponseMessage response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            response.Dispose();
            throw new HttpRequestException($"{uri.Host} answered with the error {(int)response.StatusCode}.");
        }

        return response;
    }

    private static void DeleteFolder(string folder)
    {
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private sealed record ModList(
        [property: JsonPropertyName("files_url")] string FilesUrl,
        [property: JsonPropertyName("mods")] IReadOnlyList<ModListRow> Mods);

    private sealed record ModListRow(
        [property: JsonPropertyName("status")] string Status,
        [property: JsonPropertyName("signed_mod")] string SignedMod,
        [property: JsonPropertyName("signature")] SignatureBlock Signature);
}
