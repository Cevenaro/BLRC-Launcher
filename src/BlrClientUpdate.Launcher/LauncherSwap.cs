using System.Diagnostics;
using System.IO;

namespace BlrClientUpdate.Launcher;

/// <summary>
/// Replaces the running launcher program. Windows can rename a running program but not overwrite it, so the old one is
/// kept as <c>*.old</c> until the new one has shown its window. If that does not happen, the old one is put back.
/// </summary>
public static class LauncherSwap
{
    private const string StartedOption = "--updated";
    private static readonly TimeSpan StartTimeout = TimeSpan.FromMinutes(2);

    /// <summary>Path of the launcher program, or <see langword="null"/> under <c>dotnet</c> and test hosts.</summary>
    public static string? GetProgramPath()
    {
        string? path = Environment.ProcessPath;
        string name = Path.GetFileName(path ?? string.Empty);
        return name.Length == 0 ||
               name.Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("dotnet", StringComparison.Ordinal) ||
               name.StartsWith("testhost", StringComparison.OrdinalIgnoreCase)
            ? null
            : path;
    }

    public static string GetDownloadPath(string program) => program + ".new";

    private static string GetOldPath(string program) => program + ".old";

    /// <summary>
    /// Puts <paramref name="newProgram"/> in the place of <paramref name="program"/> and starts it. Returns when the new
    /// launcher is up, and the caller must then exit. Throws when the old launcher is still, or again, in place.
    /// </summary>
    public static async Task InstallAndStartAsync(
        string program,
        string newProgram,
        Func<string, Task<string?>>? startAndWait = null)
    {
        string old = GetOldPath(program);
        File.Move(program, old, overwrite: true);
        try
        {
            File.Move(newProgram, program);
        }
        catch
        {
            File.Move(old, program);
            throw;
        }

        string? problem = await (startAndWait ?? StartAndWaitAsync)(program).ConfigureAwait(false);
        if (problem is null)
        {
            return;
        }

        File.Move(program, newProgram, overwrite: true);
        File.Move(old, program);
        TryDelete(newProgram);
        throw new ClientUpdateException($"{problem} Your current launcher was kept.");
    }

    /// <summary>Tells the launcher that installed this one that the window is up.</summary>
    public static void ReportStarted(IReadOnlyList<string> args)
    {
        int option = args.ToList().IndexOf(StartedOption);
        if (option >= 0 && option + 1 < args.Count &&
            OperatingSystem.IsWindows() &&
            EventWaitHandle.TryOpenExisting(args[option + 1], out EventWaitHandle? started))
        {
            using (started)
            {
                started.Set();
            }
        }
    }

    /// <summary>Deletes what an earlier update left behind. The old launcher can take a moment to exit.</summary>
    public static async Task CleanUpAsync(string program)
    {
        TryDelete(GetDownloadPath(program));
        for (int i = 0; i < 30 && !TryDelete(GetOldPath(program)); i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        }
    }

    public static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static async Task<string?> StartAndWaitAsync(string program)
    {
        string eventName = $@"Local\BLRC-Launcher-{Guid.NewGuid():N}";
        using var started = new EventWaitHandle(false, EventResetMode.ManualReset, eventName);
        try
        {
            using Process? process = Process.Start(new ProcessStartInfo(program)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(program)!,
                ArgumentList = { StartedOption, eventName }
            });
            if (process is null)
            {
                return "The new launcher did not start.";
            }

            long begin = Stopwatch.GetTimestamp();
            while (Stopwatch.GetElapsedTime(begin) < StartTimeout)
            {
                if (started.WaitOne(0))
                {
                    return null;
                }

                if (process.HasExited)
                {
                    return "The new launcher closed while it was starting.";
                }

                await Task.Delay(200).ConfigureAwait(false);
            }

            process.Kill();
            await process.WaitForExitAsync().ConfigureAwait(false);
            return "The new launcher did not open in time.";
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return $"Windows could not start the new launcher: {ex.Message}.";
        }
    }
}
