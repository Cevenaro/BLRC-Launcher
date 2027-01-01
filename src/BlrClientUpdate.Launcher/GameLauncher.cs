using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using BlrClientUpdate.Protocol;

namespace BlrClientUpdate.Launcher;

/// <summary>
/// Launches verified stock v1.40 <c>BLR.exe</c> using <c>dinput8.dll</c> command-line flags when present,
/// or falls back to in-memory suspended <c>.rdata</c> Region 0 UTF-16LE slot patching when <c>dinput8.dll</c> is absent.
/// Never modifies <c>BLR.exe</c> on disk.
/// </summary>
public static class GameLauncher
{
    /// <summary>Default BLR v1.40 PWAPI authentication TCP/UDP port.</summary>
    public const int DefaultAuthPort = 9000;

    /// <summary>Entry point virtual address in stock v1.40 <c>BLR.exe</c> (no ASLR).</summary>
    public const nint StockEntryPointAddress = 0x00401000;

    /// <summary>Expected <c>JMP rel32</c> opcode byte at <see cref="StockEntryPointAddress"/>.</summary>
    public const byte ExpectedEntryOpcode = 0xE9;

    /// <summary>
    /// Fixed UTF-16LE Region 0 (<c>USWest</c>) <c>.rdata</c> host slots in stock v1.40 <c>BLR.exe</c>.
    /// </summary>
    public static IReadOnlyList<(nint Address, int MaxChars)> Region0HostSlots { get; } =
    [
        (0x01239168, 29),
        (0x012391A4, 31),
        (0x012391E4, 25),
        (0x01239218, 31)
    ];

    /// <summary>Maximum hostname character length supported by the suspended <c>.rdata</c> fallback (`25`).</summary>
    public const int FallbackMaxHostChars = 25;

    /// <summary>
    /// Splits <c>host</c> or <c>host:port</c> into clean hostname and TCP/UDP auth port (default <c>9000</c>).
    /// </summary>
    public static (string Host, int Port) SplitHostPort(string target)
    {
        string trimmed = (target ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return (string.Empty, DefaultAuthPort);
        }

        int firstColon = trimmed.IndexOf(':');
        if (firstColon > 0 && firstColon == trimmed.LastIndexOf(':'))
        {
            ReadOnlySpan<char> portSpan = trimmed.AsSpan(firstColon + 1).Trim();
            if (int.TryParse(portSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int parsedPort) &&
                parsedPort is >= 1 and <= 65535)
            {
                return (trimmed[..firstColon].Trim(), parsedPort);
            }
        }

        return (trimmed, DefaultAuthPort);
    }

    /// <summary>
    /// Returns <see langword="true"/> when <c>Binaries\Win32\dinput8.dll</c> exists inside <paramref name="liveRoot"/>.
    /// </summary>
    public static bool HasProxyDll(string liveRoot)
    {
        if (string.IsNullOrWhiteSpace(liveRoot))
        {
            return false;
        }

        string dllPath = Path.Combine(Path.GetFullPath(liveRoot), "Binaries", "Win32", "dinput8.dll");
        return File.Exists(dllPath);
    }

    /// <summary>
    /// Returns whether the installed <c>dinput8.dll</c> knows <c>-autologin</c>. Older ones only fill in the login boxes.
    /// </summary>
    public static bool CanSkipLoginScreen(string liveRoot)
    {
        try
        {
            return HasProxyDll(liveRoot) &&
                File.ReadAllBytes(Path.Combine(liveRoot, "Binaries", "Win32", "dinput8.dll")).AsSpan()
                    .IndexOf(Encoding.Unicode.GetBytes("autologin")) >= 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Probes TCP reachability of <paramref name="target"/> (<c>host</c> or <c>host:port</c>, default port <c>9000</c>).
    /// </summary>
    public static async Task<bool> CheckServerOnlineAsync(
        string target,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        (string host, int port) = SplitHostPort(target);
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        using var tcp = new TcpClient();
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linkedCts.CancelAfter(timeout ?? TimeSpan.FromSeconds(2));

        try
        {
            await tcp.ConnectAsync(host, port, linkedCts.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Sanitizes a named-pipe name token to strictly URL-safe / pipe-safe ASCII characters (<c>[A-Za-z0-9_-]</c>).
    /// </summary>
    private static string SanitizePipeToken(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(value.Length);
        foreach (char ch in value)
        {
            if ((ch >= 'A' && ch <= 'Z') ||
                (ch >= 'a' && ch <= 'z') ||
                (ch >= '0' && ch <= '9') ||
                ch is '-' or '_')
            {
                sb.Append(ch);
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Builds the command-line argument string passed to <c>BLR.exe</c>.
    /// Never injects <c>?user=</c> or <c>?password=</c> credentials onto the process command line.
    /// When <paramref name="hasProxyDll"/> is <see langword="true"/> and <paramref name="helperPipeName"/>
    /// is non-empty, appends <c>-helperpipe=&lt;helperPipeName&gt;</c>. With the proxy and
    /// <paramref name="scopeFix302"/>, appends <c>-scopefix</c> and <c>-scopefix=&lt;scopeFixScale&gt;</c>.
    /// The bare flag keeps the fix on for a proxy that does not yet read the scale. With the proxy and
    /// <paramref name="autoLogin"/>, appends <c>-autologin</c>: the game logs in by itself with its saved login.
    /// <paramref name="localMaps"/> appends <c>-localmaps</c>: a proxy that only loads approved maps then also loads the
    /// ones that were copied into the game by hand.
    /// </summary>
    public static string BuildLaunchArguments(
        bool hasProxyDll,
        string serverTarget,
        string serverName,
        string? userArgs,
        string? helperPipeName = null,
        bool scopeFix302 = false,
        double scopeFixScale = LauncherSettingsService.DefaultScopeFixScale,
        bool autoLogin = false,
        bool localMaps = false)
    {
        (string cleanHost, int port) = SplitHostPort(serverTarget);
        string cleanedUserArgs = LauncherSettingsService.StripCredentialTokens(userArgs);

        return hasProxyDll
            ? BuildProxyCliTail(cleanedUserArgs, cleanHost, port, serverName, helperPipeName, scopeFix302, scopeFixScale, autoLogin, localMaps)
            : cleanedUserArgs;
    }

    /// <summary>
    /// Re-verifies untouched stock v1.40 <c>BLR.exe</c> and launches the game in <c>Binaries\Win32</c>,
    /// returning the started process ID.
    /// </summary>
    public static int LaunchGame(
        string liveRoot,
        string serverTarget,
        string serverName,
        string? userArgs,
        string? helperPipeName = null,
        bool scopeFix302 = false,
        double scopeFixScale = LauncherSettingsService.DefaultScopeFixScale,
        bool autoLogin = false,
        bool localMaps = false)
    {
        string verifiedLiveRoot = StockExeVerifier.VerifyStockExe(liveRoot);
        string exePath = StockExeVerifier.GetExpectedExePath(verifiedLiveRoot);
        string win32Dir = Path.GetDirectoryName(exePath)
            ?? throw new InvalidOperationException("Could not resolve Binaries\\Win32 directory.");

        (string cleanHost, int port) = SplitHostPort(serverTarget);
        if (cleanHost.Length == 0)
        {
            throw new InvalidOperationException("Selected game server host must not be empty.");
        }

        bool hasProxy = HasProxyDll(verifiedLiveRoot);
        string arguments = BuildLaunchArguments(hasProxy, serverTarget, serverName, userArgs, helperPipeName, scopeFix302, scopeFixScale, autoLogin, localMaps);

        if (hasProxy)
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = arguments,
                WorkingDirectory = win32Dir,
                UseShellExecute = false
            };

            using Process process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Windows failed to start BLR.exe.");
            return process.Id;
        }

        return LaunchSuspendedWithRdataFallback(exePath, win32Dir, cleanHost, port, arguments);
    }

    private static string BuildProxyCliTail(
        string cleanedArgs,
        string cleanHost,
        int port,
        string serverName,
        string? helperPipeName,
        bool scopeFix302,
        double scopeFixScale,
        bool autoLogin,
        bool localMaps)
    {
        var parts = new List<string>(8);
        if (cleanedArgs.Length > 0)
        {
            parts.Add(cleanedArgs);
        }

        if (!cleanedArgs.Contains("region=", StringComparison.OrdinalIgnoreCase))
        {
            parts.Add("-Region=0");
        }

        if (!cleanedArgs.Contains("-serverurl=", StringComparison.OrdinalIgnoreCase) &&
            !cleanedArgs.Contains("-zcureurl=", StringComparison.OrdinalIgnoreCase) &&
            !cleanedArgs.Contains("-host=", StringComparison.OrdinalIgnoreCase) &&
            !cleanedArgs.Contains("-authurl=", StringComparison.OrdinalIgnoreCase))
        {
            parts.Add($"-serverurl={cleanHost}");
        }

        if (port != DefaultAuthPort && !cleanedArgs.Contains("-authport=", StringComparison.OrdinalIgnoreCase))
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"-authport={port}"));
        }

        string safeName = (serverName ?? string.Empty)
            .Replace("\"", string.Empty, StringComparison.Ordinal)
            .Trim();
        while (safeName.EndsWith('\\'))
        {
            safeName = safeName.TrimEnd('\\').TrimEnd();
        }

        if (safeName.Length > 0 && !cleanedArgs.Contains("-servername=", StringComparison.OrdinalIgnoreCase))
        {
            parts.Add($"-servername=\"{safeName}\"");
        }

        string cleanPipe = SanitizePipeToken(helperPipeName);
        if (cleanPipe.Length > 0 && !cleanedArgs.Contains("-helperpipe=", StringComparison.OrdinalIgnoreCase))
        {
            parts.Add($"-helperpipe={cleanPipe}");
        }

        if (scopeFix302 && !cleanedArgs.Contains("-scopefix", StringComparison.OrdinalIgnoreCase))
        {
            double scale = LauncherSettingsService.NormalizeScopeFixScale(scopeFixScale);
            parts.Add("-scopefix");
            parts.Add("-scopefix=" + scale.ToString("0.0#", CultureInfo.InvariantCulture));
        }

        if (autoLogin && !cleanedArgs.Contains("-autologin", StringComparison.OrdinalIgnoreCase))
        {
            parts.Add("-autologin");
        }

        if (localMaps && !cleanedArgs.Contains("-localmaps", StringComparison.OrdinalIgnoreCase))
        {
            parts.Add("-localmaps");
        }

        return string.Join(' ', parts);
    }

    private static int LaunchSuspendedWithRdataFallback(
        string exePath,
        string win32Dir,
        string cleanHost,
        int port,
        string arguments)
    {
        if (port != DefaultAuthPort)
        {
            throw new InvalidOperationException(
                $"Custom AuthPort ({port}) requires Binaries\\Win32\\dinput8.dll next to BLR.exe.");
        }

        if (cleanHost.Length > FallbackMaxHostChars)
        {
            throw new InvalidOperationException(
                $"Host '{cleanHost}' is longer than {FallbackMaxHostChars} characters; install dinput8.dll via Update to use arbitrary-length hostnames.");
        }

        string commandLine = arguments.Length > 0
            ? $"\"{exePath}\" {arguments}"
            : $"\"{exePath}\"";

        char[] cmdBuffer = new char[commandLine.Length + 1];
        commandLine.CopyTo(cmdBuffer);
        cmdBuffer[commandLine.Length] = '\0';

        try
        {
            var si = new NativeMethods.STARTUPINFOW
            {
                cb = (uint)Marshal.SizeOf<NativeMethods.STARTUPINFOW>()
            };

            if (!NativeMethods.CreateProcessW(
                    exePath,
                    cmdBuffer,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    bInheritHandles: false,
                    NativeMethods.CREATE_SUSPENDED,
                    IntPtr.Zero,
                    win32Dir,
                    ref si,
                    out NativeMethods.PROCESS_INFORMATION pi))
            {
                int win32Err = Marshal.GetLastWin32Error();
                throw new Win32Exception(win32Err, $"Could not start BLR.exe (Win32 error {win32Err}).");
            }

            try
            {
                byte[] entryByte = new byte[1];
                if (!NativeMethods.ReadProcessMemory(
                        pi.hProcess,
                        StockEntryPointAddress,
                        entryByte,
                        1,
                        out nuint bytesRead) ||
                    bytesRead != 1 ||
                    entryByte[0] != ExpectedEntryOpcode)
                {
                    throw new InvalidOperationException(
                        "Unexpected entry bytes at 0x00401000 in suspended process; not stock BLR.exe v1.40.");
                }

                byte[] hostUtf16 = Encoding.Unicode.GetBytes(cleanHost);
                foreach ((nint slotAddress, int maxChars) in Region0HostSlots)
                {
                    int slotByteLength = (maxChars + 1) * 2;
                    byte[] payload = new byte[slotByteLength];
                    Buffer.BlockCopy(hostUtf16, 0, payload, 0, hostUtf16.Length);
                    WriteSuspendedMemory(pi.hProcess, slotAddress, payload);
                }

                uint prevSuspendCount = NativeMethods.ResumeThread(pi.hThread);
                if (prevSuspendCount == unchecked((uint)-1))
                {
                    int resumeErr = Marshal.GetLastWin32Error();
                    throw new Win32Exception(resumeErr, $"Failed to resume BLR.exe main thread (Win32 error {resumeErr}).");
                }

                return (int)pi.dwProcessId;
            }
            catch
            {
                NativeMethods.TerminateProcess(pi.hProcess, 1);
                throw;
            }
            finally
            {
                NativeMethods.CloseHandle(pi.hThread);
                NativeMethods.CloseHandle(pi.hProcess);
            }
        }
        finally
        {
            Array.Clear(cmdBuffer);
        }
    }

    private static void WriteSuspendedMemory(IntPtr processHandle, nint address, byte[] data)
    {
        nuint size = (nuint)data.Length;
        if (!NativeMethods.VirtualProtectEx(
                processHandle,
                address,
                size,
                NativeMethods.PAGE_READWRITE,
                out uint oldProtect))
        {
            int err = Marshal.GetLastWin32Error();
            throw new Win32Exception(err, $"VirtualProtectEx failed at 0x{address:X} (Win32 error {err}).");
        }

        bool wroteOk;
        nuint bytesWritten;
        try
        {
            wroteOk = NativeMethods.WriteProcessMemory(
                processHandle,
                address,
                data,
                size,
                out bytesWritten);
        }
        finally
        {
            NativeMethods.VirtualProtectEx(processHandle, address, size, oldProtect, out _);
        }

        if (!wroteOk || bytesWritten != size)
        {
            int err = Marshal.GetLastWin32Error();
            throw new Win32Exception(err, $"Could not patch Region 0 host slot in memory at 0x{address:X} (Win32 error {err}).");
        }
    }

    private static class NativeMethods
    {
        public const uint CREATE_SUSPENDED = 0x00000004;
        public const uint PAGE_READWRITE = 0x00000004;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct STARTUPINFOW
        {
            public uint cb;
            public IntPtr lpReserved;
            public IntPtr lpDesktop;
            public IntPtr lpTitle;
            public uint dwX;
            public uint dwY;
            public uint dwXSize;
            public uint dwYSize;
            public uint dwXCountChars;
            public uint dwYCountChars;
            public uint dwFillAttribute;
            public uint dwFlags;
            public ushort wShowWindow;
            public ushort cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput;
            public IntPtr hStdOutput;
            public IntPtr hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct PROCESS_INFORMATION
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public uint dwProcessId;
            public uint dwThreadId;
        }

        [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CreateProcessW(
            string? lpApplicationName,
            [In, Out] char[] lpCommandLine,
            IntPtr lpProcessAttributes,
            IntPtr lpThreadAttributes,
            [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
            uint dwCreationFlags,
            IntPtr lpEnvironment,
            string? lpCurrentDirectory,
            ref STARTUPINFOW lpStartupInfo,
            out PROCESS_INFORMATION lpProcessInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ReadProcessMemory(
            IntPtr hProcess,
            nint lpBaseAddress,
            [Out] byte[] lpBuffer,
            nuint nSize,
            out nuint lpNumberOfBytesRead);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool WriteProcessMemory(
            IntPtr hProcess,
            nint lpBaseAddress,
            [In] byte[] lpBuffer,
            nuint nSize,
            out nuint lpNumberOfBytesWritten);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool VirtualProtectEx(
            IntPtr hProcess,
            nint lpAddress,
            nuint dwSize,
            uint flNewProtect,
            out uint lpflOldProtect);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern uint ResumeThread(IntPtr hThread);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CloseHandle(IntPtr hObject);
    }
}
