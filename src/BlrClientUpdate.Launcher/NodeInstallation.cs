using System.ComponentModel;
using System.IO;
using System.ServiceProcess;
using System.Text.Json;

namespace BlrClientUpdate.Launcher;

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

    /// <summary>The map packs in the game's DLC folder that the node does not have yet.</summary>
    public IReadOnlyList<string> FindNewMaps(string liveRoot)
    {
        string source = Path.Combine(liveRoot, "FoxGame", "DLC", "PCConsole");
        try
        {
            return liveRoot.Length == 0 || !Directory.Exists(source) || !Directory.Exists(MapFolder)
                ? []
                : Directory.EnumerateDirectories(source)
                    .Select(static d => Path.GetFileName(d))
                    .Where(name => !name.StartsWith('.') &&
                                   Directory.EnumerateFiles(Path.Combine(source, name), MapInfoFiles).Any() &&
                                   !Directory.Exists(Path.Combine(MapFolder, name)))
                    .Order(StringComparer.OrdinalIgnoreCase)
                    .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    public Task CopyMapsAsync(string liveRoot, IReadOnlyList<string> names, CancellationToken ct = default) => Task.Run(
        () =>
        {
            foreach (string name in names)
            {
                string source = Path.Combine(liveRoot, "FoxGame", "DLC", "PCConsole", name);
                string staging = Path.Combine(MapFolder, $".staging-{name}");
                if (Directory.Exists(staging))
                {
                    Directory.Delete(staging, recursive: true);
                }

                foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
                {
                    ct.ThrowIfCancellationRequested();
                    if (NotForServers.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string target = Path.Combine(staging, Path.GetRelativePath(source, file));
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Copy(file, target);
                }

                // The node never sees half a map pack.
                Directory.Move(staging, Path.Combine(MapFolder, name));
            }
        },
        ct);
}
