using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using BlrClientUpdate.P2P;

namespace BlrClientUpdate.Launcher;

/// <summary>
/// The Main Server behind "Localhost": login, menus, loadouts and the servers of a Community Node on this PC, without an
/// account. The launcher carries it inside itself (see <c>local-main</c>) and starts it with PLAY or Start Services.
/// Nothing outside this PC can reach it. It ends with the launcher.
/// </summary>
public sealed class LocalMain
{
    // GAME_ADDRESS in local_main.py. A Community Node uses the same ports of 127.0.0.1 for its own game servers.
    internal const string GameHost = "127.0.1.1";

    private const string Resource = "local-main.zip";
    private const string PackagePrefix = "package-";
    private const string NodeAddress = "127.0.0.1:9010";    // every Main Server on this PC answers here
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(40);
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(3);

    private readonly string _home;
    private readonly Func<Stream?> _openPackage;
    private readonly SemaphoreSlim _starting = new(1, 1);
    private Process? _process;      // it reads the other end of our pipe, and ends when that closes

    public LocalMain(string? home = null, Func<Stream?>? openPackage = null)
    {
        _home = home ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BLRC", "LocalMain");
        _openPackage = openPackage ?? (static () => typeof(LocalMain).Assembly.GetManifestResourceStream(Resource));
    }

    private string DataFolder => Path.Combine(_home, "data");

    public static bool IsLocal(string serverTarget)
    {
        (string host, int port) = GameLauncher.SplitHostPort(serverTarget);
        return port == GameLauncher.DefaultAuthPort && HelperSessionClient.IsLoopbackHost(host);
    }

    /// <summary>Whether this launcher started the server that runs now.</summary>
    public bool CanStop => _process is { HasExited: false };

    /// <summary>The address where the game finds the Main Server of this PC, or null when none runs.</summary>
    public async Task<string?> FindAsync(string serverTarget, CancellationToken ct = default) =>
        !await AnswersAsync(ct) ? null : IsOurs() ? GameHost : serverTarget;

    /// <summary>Like <see cref="FindAsync"/>, and starts a server when none runs.</summary>
    public async Task<string> StartAsync(string serverTarget, CancellationToken ct = default)
    {
        await _starting.WaitAsync(ct);
        try
        {
            if (await FindAsync(serverTarget, ct) is { } running)
            {
                return running;
            }

            string package = await Task.Run(Unpack, ct);
            Stop();
            Process process = _process = Start(package);
            var waited = Stopwatch.StartNew();
            while (!await AnswersAsync(ct))
            {
                if (process.HasExited || waited.Elapsed > StartTimeout)
                {
                    throw new InvalidOperationException(
                        $"The local server did not start. Its log is in {Path.Combine(DataFolder, "logs")}.");
                }

                await Task.Delay(200, ct);
            }

            return GameHost;
        }
        finally
        {
            _starting.Release();
        }
    }

    /// <summary>Ends the server that this launcher started. One that somebody else started keeps running.</summary>
    public void Stop()
    {
        if (_process is not { } process)
        {
            return;
        }

        _process = null;
        using (process)
        {
            try
            {
                process.StandardInput.Close();
                if (!process.WaitForExit(StopTimeout))
                {
                    process.Kill();
                    process.WaitForExit(StopTimeout);
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or Win32Exception)
            {
                // It has already ended.
            }
        }
    }

    private static Task<bool> AnswersAsync(CancellationToken ct) =>
        GameLauncher.CheckServerOnlineAsync(NodeAddress, TimeSpan.FromSeconds(1), ct);

    /// <summary>The server keeps this file open, also when another launcher started it.</summary>
    private bool IsOurs()
    {
        try
        {
            using var file = new FileStream(Path.Combine(DataFolder, "running.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private string Unpack()
    {
        using Stream package = _openPackage() ?? throw new InvalidOperationException("This launcher was built without the local server.");
        string folder = Path.Combine(_home, PackagePrefix + Convert.ToHexStringLower(SHA256.HashData(package))[..12]);
        if (Directory.Exists(folder))
        {
            return folder;
        }

        string staging = Path.Combine(_home, "unpacking");
        Directory.CreateDirectory(_home);
        foreach (string old in Directory.EnumerateDirectories(_home, PackagePrefix + "*").Append(staging).Where(Directory.Exists).ToList())
        {
            Directory.Delete(old, recursive: true);
        }

        package.Position = 0;
        using (var archive = new ZipArchive(package, ZipArchiveMode.Read))
        {
            archive.ExtractToDirectory(staging);
        }

        Directory.Move(staging, folder);
        return folder;
    }

    private Process Start(string package)
    {
        var start = new ProcessStartInfo(Path.Combine(package, "python", "python.exe"))
        {
            CreateNoWindow = true,
            RedirectStandardInput = true,
            WorkingDirectory = _home
        };
        start.ArgumentList.Add(Path.Combine(package, "app", "local_main.py"));
        start.ArgumentList.Add(DataFolder);
        return Process.Start(start)!;
    }
}
