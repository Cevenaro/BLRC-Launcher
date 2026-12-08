using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace BlrClientUpdate.P2P;

public enum JuiceState
{
    Disconnected = 0,
    Gathering = 1,
    Connecting = 2,
    Connected = 3,
    Completed = 4,
    Failed = 5
}

[StructLayout(LayoutKind.Sequential)]
public struct JuiceTurn
{
    public IntPtr Host;
    public IntPtr Username;
    public IntPtr Password;
    public ushort Port;
    private ushort _pad;
    private uint _pad2;
}

/// <summary>
/// Layout verified against the MSVC x64 build of libjuice 1.7.6 (<c>sizeof == 96</c>).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct JuiceConfig
{
    public int ConcurrencyMode;
    private int _pad0;
    public IntPtr StunServerHost;
    public ushort StunServerPort;
    private ushort _pad1;
    private uint _pad1b;
    public IntPtr TurnServers;
    public int TurnServersCount;
    private int _pad2;
    public IntPtr BindAddress;
    public ushort LocalPortRangeBegin;
    public ushort LocalPortRangeEnd;
    private uint _pad3;
    public IntPtr CbStateChanged;
    public IntPtr CbCandidate;
    public IntPtr CbGatheringDone;
    public IntPtr CbRecv;
    public IntPtr UserPtr;
}

/// <summary>
/// Loads side-by-side x64 <c>juice.dll</c> (SHA-256 verified against the pinned libjuice 1.7.6 build)
/// and provides P/Invoke bindings to libjuice 1.7.6.
/// </summary>
public static class JuiceInterop
{
    public const string LibraryFileName = "juice.dll";
    public const string ExpectedJuiceDllSha256 = "480ebe75f67f2458a10cd90b28ed0c198b79356e6d6f6ac474a871462e211c54";
    public const int ExpectedJuiceConfigSize = 96;
    public const int ExpectedJuiceTurnSize = 32;

    private static readonly object LoadLock = new();
    private static IntPtr s_nativeHandle;
    private static bool s_resolverRegistered;
    private static string? s_resolvedPath;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void StateChangedCallback(IntPtr agent, int state, IntPtr userPtr);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void CandidateCallback(IntPtr agent, IntPtr sdpPtr, IntPtr userPtr);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void GatheringDoneCallback(IntPtr agent, IntPtr userPtr);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void RecvCallback(IntPtr agent, IntPtr data, nuint size, IntPtr userPtr);

    /// <summary>
    /// Locates the side-by-side <c>juice.dll</c> shipped alongside the launcher and verifies its SHA-256.
    /// </summary>
    public static string ResolveLibraryPath(string? baseDirectoryOverride = null)
    {
        lock (LoadLock)
        {
            if (baseDirectoryOverride is null && s_resolvedPath is not null && File.Exists(s_resolvedPath))
            {
                return s_resolvedPath;
            }

            List<string> candidates = [];
            if (!string.IsNullOrWhiteSpace(baseDirectoryOverride))
            {
                candidates.Add(Path.Combine(baseDirectoryOverride, LibraryFileName));
                candidates.Add(Path.Combine(baseDirectoryOverride, "Native", LibraryFileName));
            }
            else
            {
                string baseDir = AppContext.BaseDirectory;
                if (!string.IsNullOrWhiteSpace(baseDir))
                {
                    candidates.Add(Path.Combine(baseDir, LibraryFileName));
                    candidates.Add(Path.Combine(baseDir, "Native", LibraryFileName));
                }

                if (AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES") is string nativeSearchDirs)
                {
                    foreach (string rawDir in nativeSearchDirs.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        candidates.Add(Path.Combine(rawDir, LibraryFileName));
                    }
                }

                string? procDir = Path.GetDirectoryName(Environment.ProcessPath);
                if (!string.IsNullOrWhiteSpace(procDir))
                {
                    candidates.Add(Path.Combine(procDir, LibraryFileName));
                    candidates.Add(Path.Combine(procDir, "Native", LibraryFileName));
                }

                string? asmDir = Path.GetDirectoryName(typeof(JuiceInterop).Assembly.Location);
                if (!string.IsNullOrWhiteSpace(asmDir) &&
                    !string.Equals(asmDir, baseDir, StringComparison.OrdinalIgnoreCase))
                {
                    candidates.Add(Path.Combine(asmDir, LibraryFileName));
                    candidates.Add(Path.Combine(asmDir, "Native", LibraryFileName));
                }
            }

            string? found = candidates.FirstOrDefault(File.Exists);
            if (found is null)
            {
                throw new FileNotFoundException(
                    $"Required native library '{LibraryFileName}' was not found next to the application. " +
                    $"Searched: {string.Join(", ", candidates)}");
            }

            using FileStream fs = File.OpenRead(found);
            string actualSha256 = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
            if (!string.Equals(actualSha256, ExpectedJuiceDllSha256, StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    $"Integrity check failed for '{found}': expected SHA-256 {ExpectedJuiceDllSha256}, got {actualSha256}.");
            }

            if (baseDirectoryOverride is null)
            {
                s_resolvedPath = found;
            }

            return found;
        }
    }

    public static void EnsureLoaded()
    {
        if (Marshal.SizeOf<JuiceConfig>() != ExpectedJuiceConfigSize ||
            Marshal.SizeOf<JuiceTurn>() != ExpectedJuiceTurnSize)
        {
            throw new InvalidOperationException(
                $"Juice struct size mismatch: JuiceConfig={Marshal.SizeOf<JuiceConfig>()} (expected {ExpectedJuiceConfigSize}), " +
                $"JuiceTurn={Marshal.SizeOf<JuiceTurn>()} (expected {ExpectedJuiceTurnSize}).");
        }

        lock (LoadLock)
        {
            if (s_nativeHandle != IntPtr.Zero)
            {
                return;
            }

            string path = ResolveLibraryPath();
            s_nativeHandle = NativeLibrary.Load(path);

            if (!s_resolverRegistered)
            {
                NativeLibrary.SetDllImportResolver(typeof(JuiceInterop).Assembly, static (name, _, _) =>
                    name.Equals("juice", StringComparison.OrdinalIgnoreCase) ? s_nativeHandle : IntPtr.Zero);
                s_resolverRegistered = true;
            }

            juice_set_log_level(6); // JUICE_LOG_LEVEL_NONE
        }
    }

    [DllImport("juice", CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr juice_create(ref JuiceConfig config);

    [DllImport("juice", CallingConvention = CallingConvention.Cdecl)]
    public static extern void juice_destroy(IntPtr agent);

    [DllImport("juice", CallingConvention = CallingConvention.Cdecl)]
    public static extern int juice_gather_candidates(IntPtr agent);

    [DllImport("juice", CallingConvention = CallingConvention.Cdecl)]
    public static extern int juice_get_local_description(IntPtr agent, byte[] buffer, nuint size);

    [DllImport("juice", CallingConvention = CallingConvention.Cdecl)]
    public static extern int juice_set_remote_description(IntPtr agent, [MarshalAs(UnmanagedType.LPUTF8Str)] string sdp);

    [DllImport("juice", CallingConvention = CallingConvention.Cdecl)]
    public static extern int juice_add_remote_candidate(IntPtr agent, [MarshalAs(UnmanagedType.LPUTF8Str)] string sdp);

    [DllImport("juice", CallingConvention = CallingConvention.Cdecl)]
    public static extern int juice_set_remote_gathering_done(IntPtr agent);

    [DllImport("juice", CallingConvention = CallingConvention.Cdecl)]
    public static extern int juice_add_turn_server(IntPtr agent, ref JuiceTurn turnServer);

    [DllImport("juice", CallingConvention = CallingConvention.Cdecl)]
    public static extern int juice_send(IntPtr agent, byte[] data, nuint size);

    [DllImport("juice", CallingConvention = CallingConvention.Cdecl)]
    public static extern int juice_get_state(IntPtr agent);

    [DllImport("juice", CallingConvention = CallingConvention.Cdecl)]
    public static extern int juice_get_selected_addresses(
        IntPtr agent,
        byte[] local,
        nuint localSize,
        byte[] remote,
        nuint remoteSize);

    [DllImport("juice", CallingConvention = CallingConvention.Cdecl)]
    public static extern void juice_set_log_level(int level);
}

/// <summary>
/// Managed event-driven wrapper over one <c>juice_agent_t*</c> session.
/// Callbacks execute directly on libjuice's thread without polling loops.
/// </summary>
public sealed class JuiceAgent : IDisposable
{
    private readonly object _gate = new();
    private IntPtr _agent;
    private bool _disposed;

    private readonly IntPtr _bindPtr;
    private readonly IntPtr _stunHostPtr;
    private readonly List<IntPtr> _nativeAllocations = [];

    // Kept alive as fields so GC cannot collect delegates while native code holds function pointers.
    private readonly JuiceInterop.StateChangedCallback _cbState;
    private readonly JuiceInterop.CandidateCallback _cbCandidate;
    private readonly JuiceInterop.GatheringDoneCallback _cbDone;
    private readonly JuiceInterop.RecvCallback _cbRecv;

    private volatile int _state;

    public JuiceAgent(
        string bindAddress = "0.0.0.0",
        string stunHost = "",
        int stunPort = 0,
        Action<JuiceState>? onStateChanged = null,
        Action<string>? onCandidate = null,
        Action? onGatheringDone = null,
        Action<byte[]>? onReceived = null)
    {
        JuiceInterop.EnsureLoaded();

        _cbState = (_, state, _) =>
        {
            _state = state;
            onStateChanged?.Invoke((JuiceState)state);
        };

        _cbCandidate = (_, sdpPtr, _) =>
        {
            if (sdpPtr != IntPtr.Zero)
            {
                string? sdp = Marshal.PtrToStringUTF8(sdpPtr);
                if (!string.IsNullOrEmpty(sdp))
                {
                    onCandidate?.Invoke(sdp);
                }
            }
        };

        _cbDone = (_, _) => onGatheringDone?.Invoke();

        _cbRecv = (_, dataPtr, size, _) =>
        {
            if (dataPtr != IntPtr.Zero && size > 0 && onReceived is not null)
            {
                int len = checked((int)size);
                byte[] copy = new byte[len];
                Marshal.Copy(dataPtr, copy, 0, len);
                onReceived(copy);
            }
        };

        _bindPtr = Marshal.StringToCoTaskMemUTF8(bindAddress);
        _stunHostPtr = !string.IsNullOrWhiteSpace(stunHost) ? Marshal.StringToCoTaskMemUTF8(stunHost) : IntPtr.Zero;

        var config = new JuiceConfig
        {
            ConcurrencyMode = 0, // JUICE_CONCURRENCY_MODE_POLL
            StunServerHost = _stunHostPtr,
            StunServerPort = (ushort)Math.Clamp(stunPort, 0, 65535),
            BindAddress = _bindPtr,
            CbStateChanged = Marshal.GetFunctionPointerForDelegate(_cbState),
            CbCandidate = Marshal.GetFunctionPointerForDelegate(_cbCandidate),
            CbGatheringDone = Marshal.GetFunctionPointerForDelegate(_cbDone),
            CbRecv = Marshal.GetFunctionPointerForDelegate(_cbRecv)
        };

        _agent = JuiceInterop.juice_create(ref config);
        if (_agent == IntPtr.Zero)
        {
            FreeNativeStrings();
            throw new InvalidOperationException("juice_create failed.");
        }
    }

    public JuiceState State => (JuiceState)_state;

    public bool IsUp => State is JuiceState.Connected or JuiceState.Completed;

    public void AddTurnServer(string host, int port, string username, string password)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            IntPtr hostPtr = Marshal.StringToCoTaskMemUTF8(host);
            IntPtr userPtr = Marshal.StringToCoTaskMemUTF8(username);
            IntPtr passPtr = Marshal.StringToCoTaskMemUTF8(password);
            _nativeAllocations.Add(hostPtr);
            _nativeAllocations.Add(userPtr);
            _nativeAllocations.Add(passPtr);

            var turn = new JuiceTurn
            {
                Host = hostPtr,
                Username = userPtr,
                Password = passPtr,
                Port = (ushort)Math.Clamp(port, 0, 65535)
            };

            if (JuiceInterop.juice_add_turn_server(_agent, ref turn) != 0)
            {
                throw new InvalidOperationException("juice_add_turn_server failed.");
            }
        }
    }

    public void Gather()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            if (JuiceInterop.juice_gather_candidates(_agent) != 0)
            {
                throw new InvalidOperationException("juice_gather_candidates failed.");
            }
        }
    }

    public string GetLocalDescription()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            byte[] buf = new byte[4096];
            if (JuiceInterop.juice_get_local_description(_agent, buf, (nuint)buf.Length) != 0)
            {
                throw new InvalidOperationException("juice_get_local_description failed.");
            }

            int nul = Array.IndexOf(buf, (byte)0);
            return Encoding.UTF8.GetString(buf, 0, nul >= 0 ? nul : buf.Length);
        }
    }

    public void SetRemoteDescription(string sdp)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            if (JuiceInterop.juice_set_remote_description(_agent, sdp) != 0)
            {
                throw new InvalidOperationException("juice_set_remote_description failed.");
            }
        }
    }

    public void AddRemoteCandidate(string sdp)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            JuiceInterop.juice_add_remote_candidate(_agent, sdp);
        }
    }

    public void SetRemoteGatheringDone()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            JuiceInterop.juice_set_remote_gathering_done(_agent);
        }
    }

    public bool Send(byte[] payload)
    {
        if (_disposed || payload.Length == 0)
        {
            return false;
        }

        IntPtr agent = _agent;
        return agent != IntPtr.Zero && JuiceInterop.juice_send(agent, payload, (nuint)payload.Length) == 0;
    }

    public (string Local, string Remote) GetSelectedAddresses()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return (string.Empty, string.Empty);
            }

            byte[] local = new byte[64];
            byte[] remote = new byte[64];
            if (JuiceInterop.juice_get_selected_addresses(_agent, local, 64, remote, 64) != 0)
            {
                return (string.Empty, string.Empty);
            }

            int lNul = Array.IndexOf(local, (byte)0);
            int rNul = Array.IndexOf(remote, (byte)0);
            return (
                Encoding.UTF8.GetString(local, 0, lNul >= 0 ? lNul : local.Length),
                Encoding.UTF8.GetString(remote, 0, rNul >= 0 ? rNul : remote.Length));
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    private void FreeNativeStrings()
    {
        if (_bindPtr != IntPtr.Zero)
        {
            Marshal.FreeCoTaskMem(_bindPtr);
        }

        if (_stunHostPtr != IntPtr.Zero)
        {
            Marshal.FreeCoTaskMem(_stunHostPtr);
        }

        foreach (IntPtr ptr in _nativeAllocations)
        {
            if (ptr != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(ptr);
            }
        }
        _nativeAllocations.Clear();
    }

    public void Dispose()
    {
        IntPtr agentToDestroy;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            agentToDestroy = _agent;
            _agent = IntPtr.Zero;
        }

        if (agentToDestroy != IntPtr.Zero)
        {
            JuiceInterop.juice_destroy(agentToDestroy);
        }

        FreeNativeStrings();
    }
}
