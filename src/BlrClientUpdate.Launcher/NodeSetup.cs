using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BlrClientUpdate.Launcher;

/// <summary>What a player can clear without installing the node again.</summary>
public enum NodeReset
{
    None,

    /// <summary>The owner login only.</summary>
    Login,

    /// <summary>The login, the settings, the game servers, and the key that Main Server approved.</summary>
    Everything
}

/// <summary>What the window asks the administrator part to do.</summary>
public sealed record NodeSetupRequest(
    bool Uninstall,
    string PackagePath = "",
    string PackageSha256 = "",
    string LiveRoot = "",
    string MainServer = "",
    string SetupCode = "",
    string UserSid = "",
    bool DeleteData = false,
    NodeReset Reset = NodeReset.None);

/// <summary>One line from the administrator part, or from <c>python -m blr_node service</c>, which it passes on.</summary>
public sealed record NodeSetupEvent(
    [property: JsonPropertyName("step")] string? Step = null,
    [property: JsonPropertyName("done")] long Done = 0,
    [property: JsonPropertyName("total")] long Total = 0,
    [property: JsonPropertyName("ok")] bool Ok = false,
    [property: JsonPropertyName("error")] string? Error = null);

public sealed class NodeSetupException(string message) : Exception(message);

/// <summary>
/// Installs, updates and removes the Community Node. Windows asks for permission once: this program starts itself again
/// as administrator without a window, and the two talk over a pipe.
/// </summary>
public static class NodeSetup
{
    private const string Option = "--node-setup";
    private const int ErrorCancelled = 1223;
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(60);
    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault };

    /// <summary>Returns the pipe name when this process is the administrator part.</summary>
    public static string? GetPipeName(IReadOnlyList<string> args) =>
        args is [Option, { Length: > 0 } pipe] ? pipe : null;

    public static string CurrentUserSid
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return identity.User?.Value ?? string.Empty;
        }
    }

    // --- The window's side -------------------------------------------------------------------------------------------

    public static async Task RunAsync(NodeSetupRequest request, IProgress<NodeSetupEvent>? progress, CancellationToken ct = default)
    {
        string program = LauncherSwap.GetProgramPath() ?? throw new NodeSetupException("This program can't ask for administrator rights.");
        string pipeName = $"blrc-node-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16))}";
        await using var pipe = new NamedPipeServerStream(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

        Process? helper;
        try
        {
            helper = Process.Start(new ProcessStartInfo(program)
            {
                UseShellExecute = true,
                Verb = "runas",
                ArgumentList = { Option, pipeName }
            });
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            throw new NodeSetupException("Windows did not get permission, so nothing was changed.");
        }
        catch (Win32Exception ex)
        {
            throw new NodeSetupException(ex.Message);
        }

        using (helper)
        {
            using var connect = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connect.CancelAfter(ConnectTimeout);
            try
            {
                await pipe.WaitForConnectionAsync(connect.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new NodeSetupException("The installer did not start.");
            }

            await ExchangeAsync(pipe, request, progress, ct);
        }
    }

    internal static async Task ExchangeAsync(
        Stream pipe, NodeSetupRequest request, IProgress<NodeSetupEvent>? progress, CancellationToken ct)
    {
        await pipe.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request, Json) + "\n"), ct);
        await pipe.FlushAsync(ct);

        using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
        try
        {
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                NodeSetupEvent? item = JsonSerializer.Deserialize<NodeSetupEvent>(line, Json);
                if (item?.Error is { } error)
                {
                    throw new NodeSetupException(error);
                }

                if (item?.Ok == true)
                {
                    return;
                }

                if (item is not null)
                {
                    progress?.Report(item);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            // Handled below: the other side is gone.
        }

        throw new NodeSetupException("The installer stopped before it was done.");
    }

    // --- The administrator's side -----------------------------------------------------------------------------------

    /// <summary>Returns the exit code of the process.</summary>
    public static async Task<int> ServeAsync(string pipeName)
    {
        await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync((int)ConnectTimeout.TotalMilliseconds);
        using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
        await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

        // A window that closes in the middle does not stop the work halfway.
        void Report(NodeSetupEvent item)
        {
            try
            {
                writer.WriteLine(JsonSerializer.Serialize(item, Json));
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
            }
        }

        try
        {
            NodeSetupRequest request = JsonSerializer.Deserialize<NodeSetupRequest>(await reader.ReadLineAsync() ?? "null", Json)
                ?? throw new NodeSetupException("The installer got no task.");
            var node = new NodeInstallation();
            if (request.Uninstall)
            {
                await UninstallAsync(node, request.DeleteData, Report);
            }
            else if (request.Reset != NodeReset.None)
            {
                await ResetAsync(node, request, Report);
            }
            else
            {
                await InstallAsync(node, request, Report);
            }

            Report(new NodeSetupEvent(Ok: true));
            return 0;
        }
        catch (Exception ex)
        {
            Report(new NodeSetupEvent(Error: ex.Message));
            return 1;
        }
    }

    private static async Task InstallAsync(NodeInstallation node, NodeSetupRequest request, Action<NodeSetupEvent> report)
    {
        string next = node.PackageFolder + ".new", previous = node.PackageFolder + ".old";
        report(new NodeSetupEvent("unpack"));
        DeleteFolder(next);
        Directory.CreateDirectory(node.Home);
        ExtractVerified(request.PackagePath, request.PackageSha256, next);

        bool update = Directory.Exists(node.PackageFolder);
        if (node.State is not (NodeServiceState.NotInstalled or NodeServiceState.Stopped))
        {
            await NodeInstallation.StopAsync();
        }

        DeleteFolder(previous);
        if (update)
        {
            await MoveFolderAsync(node.PackageFolder, previous);
        }

        await MoveFolderAsync(next, node.PackageFolder);
        try
        {
            await RunNodeAsync(
                node,
                ["install", "--source", request.LiveRoot, "--main", request.MainServer, "--user-sid", request.UserSid, "--setup-code-stdin"],
                request.SetupCode,
                report);
        }
        catch (Exception) when (update)
        {
            // The version that worked goes back.
            await TryAsync(NodeInstallation.StopAsync);
            await TryAsync(async () =>
            {
                DeleteFolder(node.PackageFolder);
                await MoveFolderAsync(previous, node.PackageFolder);
                await NodeInstallation.StartAsync();
            });
            throw;
        }
        catch (Exception)
        {
            await TryAsync(() => UninstallAsync(node, deleteData: false, static _ => { }));
            throw;
        }

        await TryAsync(() => Task.Run(() => DeleteFolder(previous)));
    }

    /// <summary>
    /// Deletes the files, then lets the node's own installer put the rest right. Without <c>--source</c> that keeps the
    /// server copy of the game. Works with every version of the node that runs as a service.
    /// </summary>
    private static async Task ResetAsync(NodeInstallation node, NodeSetupRequest request, Action<NodeSetupEvent> report)
    {
        report(new NodeSetupEvent("service"));
        if (node.State is not (NodeServiceState.NotInstalled or NodeServiceState.Stopped))
        {
            await NodeInstallation.StopAsync();
        }

        node.DeleteSettings(request.Reset);
        await RunNodeAsync(
            node,
            ["install", "--main", request.MainServer, "--user-sid", request.UserSid, "--setup-code-stdin"],
            request.SetupCode,
            report);
    }

    private static async Task UninstallAsync(NodeInstallation node, bool deleteData, Action<NodeSetupEvent> report)
    {
        List<string> arguments = ["uninstall"];
        if (deleteData)
        {
            arguments.Add("--delete-data");
        }

        await RunNodeAsync(node, arguments, null, report);
        foreach (string folder in new[] { node.PackageFolder, node.PackageFolder + ".old", node.PackageFolder + ".new" })
        {
            DeleteFolder(folder);
        }

        foreach (string folder in new[] { node.Home, Path.GetDirectoryName(node.Home)! })
        {
            if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
            {
                Directory.Delete(folder);
            }
        }
    }

    /// <summary>
    /// The download lies in a folder that other programs of this user can change, so it is checked and unpacked through
    /// one handle that keeps writers out.
    /// </summary>
    internal static void ExtractVerified(string package, string sha256, string destination)
    {
        using var file = new FileStream(package, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (!Convert.ToHexStringLower(SHA256.HashData(file)).Equals(sha256, StringComparison.Ordinal))
        {
            throw new NodeSetupException("The downloaded Community Node was changed on this PC. It was not installed.");
        }

        file.Position = 0;
        using var archive = new ZipArchive(file, ZipArchiveMode.Read);
        archive.ExtractToDirectory(destination);
    }

    private static async Task RunNodeAsync(
        NodeInstallation node, IReadOnlyList<string> arguments, string? input, Action<NodeSetupEvent> report)
    {
        string python = Path.Combine(node.PackageFolder, "python", "python.exe");
        if (!File.Exists(python))
        {
            throw new NodeSetupException($"{python} is missing. Install the node again.");
        }

        var start = new ProcessStartInfo(python)
        {
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            WorkingDirectory = node.Home
        };
        foreach (string argument in (string[])["-m", "blr_node", "service", arguments[0], "--home", node.Home, .. arguments.Skip(1)])
        {
            start.ArgumentList.Add(argument);
        }

        using Process process = Process.Start(start)!;
        Task<string> errors = process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteLineAsync(input);
        process.StandardInput.Close();

        NodeSetupEvent? last = null;
        while (await process.StandardOutput.ReadLineAsync() is { } line)
        {
            try
            {
                last = JsonSerializer.Deserialize<NodeSetupEvent>(line, Json);
            }
            catch (JsonException)
            {
                continue;
            }

            if (last is { Step: not null })
            {
                report(last);
            }
        }

        await process.WaitForExitAsync();
        if (process.ExitCode != 0 || last?.Ok != true)
        {
            string detail = (await errors).Trim();
            throw new NodeSetupException(last?.Error ?? (detail.Length > 0 ? detail[^Math.Min(400, detail.Length)..] : "The node could not be set up."));
        }
    }

    private static async Task MoveFolderAsync(string from, string to)
    {
        // A virus scanner can hold files that were just written or just closed.
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                Directory.Move(from, to);
                return;
            }
            catch (Exception ex) when (attempt < 20 && ex is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(500);
            }
        }
    }

    private static void DeleteFolder(string folder)
    {
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static async Task TryAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception)
        {
            // Cleaning up must not hide the error that matters.
        }
    }
}
