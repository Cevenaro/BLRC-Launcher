using System.ComponentModel;
using System.IO;
using System.ServiceProcess;
using System.Text.Json;

namespace BlrClientUpdate.Launcher;

/// <summary>A map that can be copied to the node.</summary>
/// <param name="Name">Name for the player.</param>
/// <param name="Target">Name of its folder on the node.</param>
public sealed record NodeMap(string Name, string Source, string Target);

public enum NodeServiceState
{
    NotInstalled,
    Stopped,
    Changing,
    Running
}

/// <summary>The BLRC Community Node on this PC: its folder and its Windows service.</summary>
public sealed class NodeInstallation
{
    /// <summary>The names in <c>blr_node/service.py</c> of the Community Node.</summary>
    public const string ServiceName = "BLRCCommunityNode";

    private const string MapInfoFiles = "*FoxMapInfo.ini";
    private static readonly TimeSpan ChangeTimeout = TimeSpan.FromSeconds(60);
    // The server copy of the game leaves these out too (clientpack.py).
    private static readonly string[] NotForServers = [".tfc", ".wem", ".bnk", ".pck"];

    private readonly HashSet<NodeMap> _failedMaps = [];

    public NodeInstallation(string? home = null)
    {
        Home = home ?? DefaultHome;
    }

    /// <summary>Only administrators can change the program there, which the service needs.</summary>
    public static string DefaultHome => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "BLRC", "Community Node");

    public string Home { get; }

    public string PackageFolder => Path.Combine(Home, "package");

    private string MapFolder => Path.Combine(Home, "client", "FoxGame", "DLC", "PCConsole");

    public NodeServiceState State
    {
        get
        {
            try
            {
                using var service = new ServiceController(ServiceName);
                return service.Status switch
                {
                    ServiceControllerStatus.Running => NodeServiceState.Running,
                    ServiceControllerStatus.Stopped => NodeServiceState.Stopped,
                    _ => NodeServiceState.Changing
                };
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                return NodeServiceState.NotInstalled;
            }
        }
    }

    public Version? InstalledVersion
    {
        get
        {
            try
            {
                return NodePackageService.ParseVersion(File.ReadAllText(Path.Combine(PackageFolder, "VERSION")).Trim());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    /// <summary>The address of the node's own page on this PC, or <see langword="null"/> when it is not installed.</summary>
    public Uri? Page
    {
        get
        {
            try
            {
                using JsonDocument file = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Home, "service.json")));
                return new Uri($"http://127.0.0.1:{file.RootElement.GetProperty("port").GetUInt16()}/");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
                                           KeyNotFoundException or InvalidOperationException or FormatException)
            {
                return null;
            }
        }
    }

    /// <summary>Needs administrator rights and a stopped service. The names are the ones in <c>blr_node</c>.</summary>
    internal void DeleteSettings(NodeReset reset)
    {
        string data = Path.Combine(Home, "data");
        if (reset == NodeReset.Login)
        {
            if (Directory.Exists(data))
            {
                File.Delete(Path.Combine(data, "panel.json"));
            }
        }
        else if (reset == NodeReset.Everything)
        {
            if (Directory.Exists(data))
            {
                Directory.Delete(data, recursive: true);
            }

            File.Delete(Path.Combine(Home, "config.toml"));
        }
    }

    /// <summary>The installer lets the person who installed the node do this without administrator rights.</summary>
    public static Task StartAsync() => Task.Run(static () =>
    {
        using var service = new ServiceController(ServiceName);
        Start(service);
    });

    public static Task StopAsync() => Task.Run(static () =>
    {
        using var service = new ServiceController(ServiceName);
        Stop(service);
    });

    public static Task RestartAsync() => Task.Run(static () =>
    {
        using var service = new ServiceController(ServiceName);
        Stop(service);
        Start(service);
    });

    private static void Start(ServiceController service)
    {
        service.Refresh();
        if (service.Status is not (ServiceControllerStatus.Running or ServiceControllerStatus.StartPending))
        {
            service.Start();
        }

        service.WaitForStatus(ServiceControllerStatus.Running, ChangeTimeout);
    }

    private static void Stop(ServiceController service)
    {
        service.Refresh();
        if (service.Status is not (ServiceControllerStatus.Stopped or ServiceControllerStatus.StopPending))
        {
            service.Stop();
        }

        service.WaitForStatus(ServiceControllerStatus.Stopped, ChangeTimeout);
    }

    /// <summary>
    /// The maps of the player's game that the node does not have: folders that were copied into the game's DLC, and the
    /// downloads of the Mods tab, which also count when the node has another version of them.
    /// </summary>
    public IReadOnlyList<NodeMap> FindNewMaps(string liveRoot)
    {
        string dlc = Path.Combine(liveRoot, "FoxGame", "DLC", "PCConsole");
        string mods = Path.Combine(liveRoot, "Mods");
        try
        {
            if (liveRoot.Length == 0 || !Directory.Exists(MapFolder))
            {
                return [];
            }

            IEnumerable<NodeMap> copied = Folders(dlc)
                .Select(static d => new NodeMap(Path.GetFileName(d), d, Path.GetFileName(d)))
                .Where(map => HasMapInfo(map.Source) && !Directory.Exists(Path.Combine(MapFolder, map.Target)));
            IEnumerable<NodeMap> downloaded = Folders(mods)
                .Select(d => (Name: Path.GetFileName(d), Source: Path.Combine(d, "files")))
                .Where(static mod => Directory.Exists(mod.Source) && HasMapInfo(mod.Source))
                .Select(mod => new NodeMap(mod.Name, mod.Source, FindOnNode(mod.Source) ?? mod.Name))
                .Where(map => !IsSame(map.Source, Path.Combine(MapFolder, map.Target)));
            return [.. copied.Concat(downloaded).OrderBy(static m => m.Name, StringComparer.OrdinalIgnoreCase)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static IEnumerable<string> Folders(string root) => Directory.Exists(root)
        ? Directory.EnumerateDirectories(root).Where(static d => !Path.GetFileName(d).StartsWith('.'))
        : [];

    private static bool HasMapInfo(string folder) => Directory.EnumerateFiles(folder, MapInfoFiles).Any();

    private static IEnumerable<string> ServerFiles(string folder) => Directory
        .EnumerateFiles(folder, "*", SearchOption.AllDirectories)
        .Where(static f => !NotForServers.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase));

    /// <summary>The folder of the node that already has a package of this mod, such as an older copy made by hand.</summary>
    private string? FindOnNode(string source)
    {
        string[] packages = [.. Directory.EnumerateFiles(source, "*.upk").Select(static f => Path.GetFileName(f))];
        return Folders(MapFolder)
            .FirstOrDefault(d => packages.Any(p => File.Exists(Path.Combine(d, p)))) is { } folder ? Path.GetFileName(folder) : null;
    }

    /// <summary>A copy keeps the size and the time of each file.</summary>
    private static bool IsSame(string source, string target)
    {
        string[] files = [.. ServerFiles(source)];
        return Directory.Exists(target) &&
               files.Length == ServerFiles(target).Count() &&
               files.All(f => new FileInfo(Path.Combine(target, Path.GetRelativePath(source, f))) is { Exists: true } copy &&
                              new FileInfo(f) is var original &&
                              copy.Length == original.Length && copy.LastWriteTimeUtc == original.LastWriteTimeUtc);
    }

    /// <summary>The new maps that no copy has failed for yet.</summary>
    public IReadOnlyList<NodeMap> FindUntriedMaps(string liveRoot) => [.. FindNewMaps(liveRoot).Where(m => !_failedMaps.Contains(m))];

    /// <summary>Copies each map, also when another one fails. Returns what went wrong, or an empty text.</summary>
    public async Task<string> TryCopyMapsAsync(IReadOnlyList<NodeMap> maps, CancellationToken ct = default)
    {
        string problem = string.Empty;
        foreach (NodeMap map in maps)
        {
            try
            {
                await CopyMapsAsync([map], ct);
                _failedMaps.Remove(map);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _failedMaps.Add(map);
                problem = ex.Message;
            }
        }

        return problem;
    }

    public Task CopyMapsAsync(IReadOnlyList<NodeMap> maps, CancellationToken ct = default) => Task.Run(
        () =>
        {
            foreach (NodeMap map in maps)
            {
                string staging = Path.Combine(MapFolder, $".staging-{map.Target}");
                string old = Path.Combine(MapFolder, $".old-{map.Target}");
                string target = Path.Combine(MapFolder, map.Target);
                DeleteFolder(staging);
                DeleteFolder(old);
                foreach (string file in ServerFiles(map.Source))
                {
                    ct.ThrowIfCancellationRequested();
                    string copy = Path.Combine(staging, Path.GetRelativePath(map.Source, file));
                    Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                    File.Copy(file, copy);
                }

                if (!IsSame(map.Source, staging))
                {
                    throw new IOException($"{map.Name} changed while it was copied.");
                }

                // The node never sees half a map pack. A server that uses the old one keeps it: this move then fails.
                bool replaces = Directory.Exists(target);
                if (replaces)
                {
                    Directory.Move(target, old);
                }

                try
                {
                    Directory.Move(staging, target);
                }
                catch when (replaces)
                {
                    Directory.Move(old, target);
                    throw;
                }

                DeleteFolder(old);
            }
        },
        ct);

    private static void DeleteFolder(string folder)
    {
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
