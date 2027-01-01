using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BlrClientUpdate.Protocol;

namespace BlrClientUpdate.P2P;

/// <summary>
/// Post-authentication helper session token delivered over the local hardened named pipe by <c>dinput8.dll</c>.
/// </summary>
public sealed record HelperTokenMessage(
    string Token,
    int UserId,
    int TtlSeconds,
    string Account);

public enum PipeMessageKind
{
    Invalid = 0,
    HelperToken = 1,
    Logout = 2,
    Mods = 3,
    MenuMods = 4
}

public readonly record struct PipeParseResult(
    PipeMessageKind Kind,
    HelperTokenMessage? TokenMessage,
    string ErrorReason,
    IReadOnlyList<string>? ModIds = null);

/// <summary>
/// Hardened per-launch Win32 named-pipe server (<c>\\.\pipe\blr-p2p-&lt;32hex&gt;</c>) created via
/// <c>CreateNamedPipeW</c> with <c>PIPE_ACCESS_DUPLEX | FILE_FLAG_FIRST_PIPE_INSTANCE | FILE_FLAG_OVERLAPPED</c>,
/// <c>PIPE_TYPE_MESSAGE | PIPE_READMODE_MESSAGE | PIPE_WAIT | PIPE_REJECT_REMOTE_CLIENTS</c>, <c>nMaxInstances = 1</c>,
/// and an explicit protected DACL (<c>D:P(A;;GA;;;&lt;currentUserSid&gt;)</c>).
/// Authenticates every connecting client via <c>GetNamedPipeClientProcessId</c>, exact PID match against the spawned
/// <c>BLR.exe</c> child, and <c>OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION)</c> + <c>QueryFullProcessImageNameW</c>
/// against the verified stock <c>BLR.exe</c> path before reading any payload.
/// </summary>
public sealed class LoginPipeServer : IAsyncDisposable
{
    public const int MaxPayloadBytes = 2048;
    public const int ReadTimeoutMs = 2000;

    private const int InBufferBytes = 4096;
    private const int OutBufferBytes = 4096;
    private const int MaxModReplyChars = 1200;
    public const int MaxMenuReplyBytes = 32 * 1024;
    private const int MaxServerMods = 16;
    private const int WriteTimeoutMs = 1000;

    private static readonly byte[] OkReplyBytes = "{\"ok\":true}\n"u8.ToArray();
    private static readonly byte[] FailReplyBytes = "{\"ok\":false}\n"u8.ToArray();

    private readonly object _expectedClientLock = new();
    private readonly Func<uint, string?> _processImagePathResolver;
    private readonly int _readTimeoutMs;

    private int _expectedClientPid;
    private string _expectedClientExePath = string.Empty;

    private IntPtr _pipeHandle = NativeMethods.INVALID_HANDLE_VALUE;
    private IntPtr _stopEvent = IntPtr.Zero;
    private IntPtr _workerThreadHandle = IntPtr.Zero;
    private Task? _listenTask;
    private bool _disposed;

    public LoginPipeServer(string? pipeName = null)
        : this(pipeName, processImagePathResolver: null, readTimeoutMs: ReadTimeoutMs)
    {
    }

    internal LoginPipeServer(
        string? pipeName,
        Func<uint, string?>? processImagePathResolver,
        int readTimeoutMs = ReadTimeoutMs)
    {
        PipeName = string.IsNullOrWhiteSpace(pipeName)
            ? GenerateRandomPipeName()
            : pipeName.Trim();
        _processImagePathResolver = processImagePathResolver ?? QueryProcessImagePath;
        _readTimeoutMs = readTimeoutMs > 0 ? readTimeoutMs : ReadTimeoutMs;
    }

    public string PipeName { get; }

    public event Action<HelperTokenMessage>? TokenReceived;

    public event Action? LogoutReceived;

    public event Action<string>? ConnectionRejected;

    /// <summary>
    /// The game asks before it loads the mods of a server. Returns one sentence for each problem. The game sends an empty
    /// list before the login token to say that it can load mods.
    /// </summary>
    public Func<IReadOnlyList<string>, IReadOnlyList<string>>? CheckMods { get; set; }

    /// <summary>The mods for the create menu of the game: N and F lines as in the server list, only with the map list file.</summary>
    public Func<string>? ListMenuMods { get; set; }

    /// <summary>
    /// Generates a cryptographically random 128-bit pipe name (<c>blr-p2p-&lt;32hex&gt;</c>).
    /// </summary>
    public static string GenerateRandomPipeName()
    {
        byte[] entropy = RandomNumberGenerator.GetBytes(16);
        try
        {
            return $"blr-p2p-{Convert.ToHexString(entropy).ToLowerInvariant()}";
        }
        finally
        {
            CryptographicOperations.ZeroMemory(entropy);
        }
    }

    /// <summary>
    /// Binds this pipe server to the exact child process ID and verified stock <c>BLR.exe</c> executable path.
    /// Any client connecting before this method is called is rejected immediately.
    /// </summary>
    public void SetExpectedClient(int pid, string expectedExePath)
    {
        if (pid <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(pid), "Expected client PID must be positive.");
        }

        if (string.IsNullOrWhiteSpace(expectedExePath))
        {
            throw new ArgumentException("Expected executable path must not be empty.", nameof(expectedExePath));
        }

        string normalizedPath = Path.GetFullPath(expectedExePath.Trim());
        lock (_expectedClientLock)
        {
            _expectedClientPid = pid;
            _expectedClientExePath = normalizedPath;
        }
    }

    /// <summary>
    /// Creates the hardened Win32 named pipe synchronously (failing immediately with <see cref="Win32Exception"/>
    /// if the pipe name is already squatted) and starts the asynchronous listener loop.
    /// </summary>
    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_listenTask is not null)
        {
            return;
        }

        IntPtr stopEvent = NativeMethods.CreateEventW(IntPtr.Zero, bManualReset: true, bInitialState: false, null);
        if (stopEvent == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            throw new Win32Exception(err, $"CreateEventW failed ({err}).");
        }

        IntPtr pipeHandle = NativeMethods.INVALID_HANDLE_VALUE;
        try
        {
            pipeHandle = CreateHardenedNamedPipe(PipeName);
            _stopEvent = stopEvent;
            _pipeHandle = pipeHandle;
            _listenTask = Task.Factory.StartNew(
                ListenLoop,
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
        }
        catch
        {
            if (pipeHandle != NativeMethods.INVALID_HANDLE_VALUE)
            {
                NativeMethods.CloseHandle(pipeHandle);
            }

            NativeMethods.CloseHandle(stopEvent);
            _pipeHandle = NativeMethods.INVALID_HANDLE_VALUE;
            _stopEvent = IntPtr.Zero;
            throw;
        }
    }

    private static IntPtr CreateHardenedNamedPipe(string pipeName)
    {
        string fullPipePath = $@"\\.\pipe\{pipeName}";
        string currentUserSid = GetCurrentUserSidString();
        string sddl = $"D:P(A;;GA;;;{currentUserSid})";

        if (!NativeMethods.ConvertStringSecurityDescriptorToSecurityDescriptorW(
                sddl,
                NativeMethods.SDDL_REVISION_1,
                out IntPtr sdPtr,
                IntPtr.Zero))
        {
            int err = Marshal.GetLastWin32Error();
            throw new Win32Exception(err, $"ConvertStringSecurityDescriptorToSecurityDescriptorW failed ({err}).");
        }

        try
        {
            var sa = new NativeMethods.SECURITY_ATTRIBUTES
            {
                nLength = (uint)Marshal.SizeOf<NativeMethods.SECURITY_ATTRIBUTES>(),
                lpSecurityDescriptor = sdPtr,
                bInheritHandle = false
            };

            const uint openMode =
                NativeMethods.PIPE_ACCESS_DUPLEX |
                NativeMethods.FILE_FLAG_FIRST_PIPE_INSTANCE |
                NativeMethods.FILE_FLAG_OVERLAPPED;

            const uint pipeMode =
                NativeMethods.PIPE_TYPE_MESSAGE |
                NativeMethods.PIPE_READMODE_MESSAGE |
                NativeMethods.PIPE_WAIT |
                NativeMethods.PIPE_REJECT_REMOTE_CLIENTS;

            IntPtr handle = NativeMethods.CreateNamedPipeW(
                fullPipePath,
                openMode,
                pipeMode,
                nMaxInstances: 1,
                nOutBufferSize: OutBufferBytes,
                nInBufferSize: InBufferBytes,
                nDefaultTimeOut: ReadTimeoutMs,
                ref sa);

            if (handle == NativeMethods.INVALID_HANDLE_VALUE)
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, $"CreateNamedPipeW failed for '{pipeName}' (Win32 error {err}).");
            }

            return handle;
        }
        finally
        {
            if (sdPtr != IntPtr.Zero)
            {
                NativeMethods.LocalFree(sdPtr);
            }
        }
    }

    private void ListenLoop()
    {
        IntPtr ioEvent = NativeMethods.CreateEventW(IntPtr.Zero, bManualReset: true, bInitialState: false, null);
        if (ioEvent == IntPtr.Zero)
        {
            return;
        }

        IntPtr ovPtr = Marshal.AllocHGlobal(Marshal.SizeOf<NativeMethods.OVERLAPPED>());
        IntPtr threadHandle = NativeMethods.OpenThread(
            NativeMethods.THREAD_TERMINATE,
            bInheritHandle: false,
            NativeMethods.GetCurrentThreadId());
        Volatile.Write(ref _workerThreadHandle, threadHandle);

        try
        {
            while (!IsStopSignaled())
            {
                if (!WaitForClientConnection(_pipeHandle, ovPtr, ioEvent, _stopEvent))
                {
                    if (IsStopSignaled())
                    {
                        break;
                    }

                    continue;
                }

                try
                {
                    HandleConnectedClient(_pipeHandle, ovPtr, ioEvent, _stopEvent);
                }
                finally
                {
                    NativeMethods.DisconnectNamedPipe(_pipeHandle);
                }
            }
        }
        finally
        {
            Volatile.Write(ref _workerThreadHandle, IntPtr.Zero);
            if (threadHandle != IntPtr.Zero)
            {
                NativeMethods.CloseHandle(threadHandle);
            }

            Marshal.FreeHGlobal(ovPtr);
            NativeMethods.CloseHandle(ioEvent);
        }
    }

    private bool IsStopSignaled()
    {
        IntPtr stopEvent = _stopEvent;
        return stopEvent == IntPtr.Zero || NativeMethods.WaitForSingleObject(stopEvent, 0) == NativeMethods.WAIT_OBJECT_0;
    }

    private static bool WaitForClientConnection(IntPtr pipeHandle, IntPtr ovPtr, IntPtr ioEvent, IntPtr stopEvent)
    {
        PrepareOverlapped(ovPtr, ioEvent);

        if (NativeMethods.ConnectNamedPipe(pipeHandle, ovPtr))
        {
            return true;
        }

        int err = Marshal.GetLastWin32Error();
        if (err == NativeMethods.ERROR_PIPE_CONNECTED)
        {
            return true;
        }

        if (err != NativeMethods.ERROR_IO_PENDING)
        {
            return false;
        }

        return WaitForOverlapped(pipeHandle, ovPtr, ioEvent, stopEvent, NativeMethods.INFINITE, out _, out _);
    }

    private void HandleConnectedClient(IntPtr pipeHandle, IntPtr ovPtr, IntPtr ioEvent, IntPtr stopEvent)
    {
        if (!VerifyConnectedClient(pipeHandle, out string rejectReason))
        {
            NotifyRejected(rejectReason);
            return;
        }

        byte[] readBuf = new byte[MaxPayloadBytes];
        try
        {
            ReadOutcome outcome = ReadMessageOverlapped(
                pipeHandle,
                ovPtr,
                ioEvent,
                stopEvent,
                readBuf,
                (uint)_readTimeoutMs,
                out int bytesRead);

            if (outcome == ReadOutcome.Oversized)
            {
                NotifyRejected("payload_too_large");
                WriteReplyAndFlush(pipeHandle, ovPtr, ioEvent, stopEvent, FailReplyBytes);
                return;
            }

            if (outcome != ReadOutcome.Ok || bytesRead <= 0)
            {
                NotifyRejected(outcome == ReadOutcome.TimedOut ? "read_timeout" : "read_failed");
                return;
            }

            PipeParseResult parsed = TryParseMessage(readBuf.AsSpan(0, bytesRead));
            if (parsed.Kind == PipeMessageKind.HelperToken && parsed.TokenMessage is not null)
            {
                try
                {
                    TokenReceived?.Invoke(parsed.TokenMessage);
                }
                catch
                {
                    // Never allow subscriber failures to break pipe loop.
                }

                WriteReplyAndFlush(pipeHandle, ovPtr, ioEvent, stopEvent, OkReplyBytes);
            }
            else if (parsed.Kind == PipeMessageKind.Logout)
            {
                try
                {
                    LogoutReceived?.Invoke();
                }
                catch
                {
                    // Never allow subscriber failures to break pipe loop.
                }

                WriteReplyAndFlush(pipeHandle, ovPtr, ioEvent, stopEvent, OkReplyBytes);
            }
            else if (parsed.Kind == PipeMessageKind.Mods && parsed.ModIds is not null)
            {
                WriteReplyAndFlush(pipeHandle, ovPtr, ioEvent, stopEvent, BuildModReply(parsed.ModIds));
            }
            else if (parsed.Kind == PipeMessageKind.MenuMods)
            {
                WriteReplyAndFlush(pipeHandle, ovPtr, ioEvent, stopEvent, BuildMenuReply());
            }
            else
            {
                NotifyRejected(parsed.ErrorReason);
                WriteReplyAndFlush(pipeHandle, ovPtr, ioEvent, stopEvent, FailReplyBytes);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(readBuf);
        }
    }

    private byte[] BuildModReply(IReadOnlyList<string> ids)
    {
        IReadOnlyList<string> problems;
        try
        {
            problems = CheckMods is null ? ["This launcher cannot check mods."] : CheckMods(ids);
        }
        catch (Exception)
        {
            problems = ["The launcher cannot check the mods. Open the Mods screen of the launcher."];
        }

        string text = problems.Count == 0 ? "OK\n" : "NO\n" + string.Join('\n', problems);
        return Encoding.UTF8.GetBytes(text.Length <= MaxModReplyChars ? text : text[..MaxModReplyChars]);
    }

    private byte[] BuildMenuReply()
    {
        try
        {
            byte[] reply = Encoding.UTF8.GetBytes("OK\n" + ListMenuMods?.Invoke());
            return reply.Length <= MaxMenuReplyBytes ? reply : OkReplyBytes;
        }
        catch (Exception)
        {
            return OkReplyBytes;
        }
    }

    private bool VerifyConnectedClient(IntPtr pipeHandle, out string rejectReason)
    {
        int expectedPid;
        string expectedExePath;
        lock (_expectedClientLock)
        {
            expectedPid = _expectedClientPid;
            expectedExePath = _expectedClientExePath;
        }

        if (expectedPid <= 0 || expectedExePath.Length == 0)
        {
            rejectReason = "expected_client_not_set";
            return false;
        }

        if (!NativeMethods.GetNamedPipeClientProcessId(pipeHandle, out uint clientPid) || clientPid == 0)
        {
            rejectReason = "client_pid_unavailable";
            return false;
        }

        if (clientPid != (uint)expectedPid)
        {
            rejectReason = "client_pid_mismatch";
            return false;
        }

        string? actualImagePath = _processImagePathResolver(clientPid);
        if (string.IsNullOrWhiteSpace(actualImagePath))
        {
            rejectReason = "client_image_unavailable";
            return false;
        }

        string normalizedActual;
        try
        {
            normalizedActual = Path.GetFullPath(actualImagePath.Trim());
        }
        catch
        {
            rejectReason = "client_image_invalid";
            return false;
        }

        if (!string.Equals(normalizedActual, expectedExePath, StringComparison.OrdinalIgnoreCase))
        {
            rejectReason = "client_image_mismatch";
            return false;
        }

        rejectReason = string.Empty;
        return true;
    }

    private void NotifyRejected(string reason)
    {
        try
        {
            ConnectionRejected?.Invoke(reason);
        }
        catch
        {
            // Ignore diagnostic handler exceptions.
        }
    }

    private enum ReadOutcome
    {
        Ok,
        Oversized,
        TimedOut,
        Failed
    }

    private static ReadOutcome ReadMessageOverlapped(
        IntPtr pipeHandle,
        IntPtr ovPtr,
        IntPtr ioEvent,
        IntPtr stopEvent,
        byte[] buffer,
        uint timeoutMs,
        out int bytesRead)
    {
        bytesRead = 0;
        PrepareOverlapped(ovPtr, ioEvent);

        GCHandle pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        try
        {
            if (NativeMethods.ReadFile(pipeHandle, pin.AddrOfPinnedObject(), (uint)buffer.Length, out uint syncRead, ovPtr))
            {
                bytesRead = (int)syncRead;
                return ReadOutcome.Ok;
            }

            int err = Marshal.GetLastWin32Error();
            if (err == NativeMethods.ERROR_MORE_DATA)
            {
                return ReadOutcome.Oversized;
            }

            if (err != NativeMethods.ERROR_IO_PENDING)
            {
                return ReadOutcome.Failed;
            }

            bool ok = WaitForOverlapped(pipeHandle, ovPtr, ioEvent, stopEvent, timeoutMs, out uint asyncRead, out int ovErr);
            if (ok)
            {
                bytesRead = (int)asyncRead;
                return ReadOutcome.Ok;
            }

            if (ovErr == NativeMethods.ERROR_MORE_DATA)
            {
                return ReadOutcome.Oversized;
            }

            if (ovErr == NativeMethods.ERROR_TIMEOUT)
            {
                return ReadOutcome.TimedOut;
            }

            return ReadOutcome.Failed;
        }
        finally
        {
            pin.Free();
        }
    }

    private static void WriteReplyAndFlush(
        IntPtr pipeHandle,
        IntPtr ovPtr,
        IntPtr ioEvent,
        IntPtr stopEvent,
        byte[] replyBytes)
    {
        PrepareOverlapped(ovPtr, ioEvent);

        GCHandle pin = GCHandle.Alloc(replyBytes, GCHandleType.Pinned);
        bool wrote;
        try
        {
            if (NativeMethods.WriteFile(pipeHandle, pin.AddrOfPinnedObject(), (uint)replyBytes.Length, out _, ovPtr))
            {
                wrote = true;
            }
            else
            {
                int err = Marshal.GetLastWin32Error();
                wrote = err == NativeMethods.ERROR_IO_PENDING &&
                        WaitForOverlapped(pipeHandle, ovPtr, ioEvent, stopEvent, WriteTimeoutMs, out _, out _);
            }
        }
        finally
        {
            pin.Free();
        }

        if (wrote)
        {
            NativeMethods.FlushFileBuffers(pipeHandle);
        }
    }

    private static void PrepareOverlapped(IntPtr ovPtr, IntPtr ioEvent)
    {
        NativeMethods.ResetEvent(ioEvent);
        var ov = new NativeMethods.OVERLAPPED { hEvent = ioEvent };
        Marshal.StructureToPtr(ov, ovPtr, fDeleteOld: false);
    }

    private static bool WaitForOverlapped(
        IntPtr pipeHandle,
        IntPtr ovPtr,
        IntPtr ioEvent,
        IntPtr stopEvent,
        uint timeoutMs,
        out uint bytesTransferred,
        out int win32Error)
    {
        bytesTransferred = 0;
        win32Error = 0;

        IntPtr[] handles = [ioEvent, stopEvent];
        uint waitResult = NativeMethods.WaitForMultipleObjects(2, handles, bWaitAll: false, timeoutMs);
        if (waitResult == NativeMethods.WAIT_OBJECT_0)
        {
            bool ok = NativeMethods.GetOverlappedResult(pipeHandle, ovPtr, out bytesTransferred, bWait: true);
            if (!ok)
            {
                win32Error = Marshal.GetLastWin32Error();
            }

            return ok;
        }

        NativeMethods.CancelIoEx(pipeHandle, ovPtr);
        NativeMethods.GetOverlappedResult(pipeHandle, ovPtr, out bytesTransferred, bWait: true);
        win32Error = waitResult == NativeMethods.WAIT_TIMEOUT
            ? NativeMethods.ERROR_TIMEOUT
            : NativeMethods.ERROR_OPERATION_ABORTED;
        return false;
    }

    /// <summary>
    /// Strictly parses and validates a single UTF-8 JSON pipe message (<c>helper_token</c> or <c>logout</c>).
    /// Rejects any <c>password</c> field, unknown keys, malformed JSON, or out-of-range fields.
    /// </summary>
    public static PipeParseResult TryParseMessage(ReadOnlySpan<byte> utf8Payload)
    {
        if (utf8Payload.IsEmpty || utf8Payload.Length > MaxPayloadBytes)
        {
            return new PipeParseResult(PipeMessageKind.Invalid, null, "invalid_length");
        }

        // Strip a single optional trailing CRLF / LF terminator; reject embedded newlines.
        ReadOnlySpan<byte> span = utf8Payload;
        if (span.Length > 0 && span[^1] == (byte)'\n')
        {
            span = span[..^1];
            if (span.Length > 0 && span[^1] == (byte)'\r')
            {
                span = span[..^1];
            }
        }

        while (span.Length > 0 && (span[0] == (byte)' ' || span[0] == (byte)'\t'))
        {
            span = span[1..];
        }

        while (span.Length > 0 && (span[^1] == (byte)' ' || span[^1] == (byte)'\t'))
        {
            span = span[..^1];
        }

        if (span.IsEmpty || span.IndexOfAny((byte)'\r', (byte)'\n') >= 0)
        {
            return new PipeParseResult(PipeMessageKind.Invalid, null, "malformed_framing");
        }

        byte[] copy = span.ToArray();
        try
        {
            using JsonDocument doc = JsonDocument.Parse(
                copy,
                new JsonDocumentOptions
                {
                    MaxDepth = 4,
                    AllowTrailingCommas = false,
                    CommentHandling = JsonCommentHandling.Disallow
                });

            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new PipeParseResult(PipeMessageKind.Invalid, null, "not_json_object");
            }

            // Explicitly reject any password field and duplicate property names.
            var seenKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Name.Equals("password", StringComparison.OrdinalIgnoreCase))
                {
                    return new PipeParseResult(PipeMessageKind.Invalid, null, "password_forbidden");
                }

                if (!seenKeys.Add(prop.Name))
                {
                    return new PipeParseResult(PipeMessageKind.Invalid, null, "duplicate_key");
                }
            }

            if (!doc.RootElement.TryGetProperty("type", out JsonElement typeEl) ||
                typeEl.ValueKind != JsonValueKind.String)
            {
                return new PipeParseResult(PipeMessageKind.Invalid, null, "missing_type");
            }

            string msgType = typeEl.GetString() ?? string.Empty;
            if (string.Equals(msgType, "logout", StringComparison.Ordinal))
            {
                if (seenKeys.Count != 1)
                {
                    return new PipeParseResult(PipeMessageKind.Invalid, null, "unexpected_logout_fields");
                }

                return new PipeParseResult(PipeMessageKind.Logout, null, string.Empty);
            }

            if (string.Equals(msgType, "menu_mods", StringComparison.Ordinal))
            {
                return seenKeys.Count == 1
                    ? new PipeParseResult(PipeMessageKind.MenuMods, null, string.Empty)
                    : new PipeParseResult(PipeMessageKind.Invalid, null, "unexpected_menu_mods_fields");
            }

            if (string.Equals(msgType, "mods", StringComparison.Ordinal))
            {
                if (seenKeys.Count != 2 || !doc.RootElement.TryGetProperty("ids", out JsonElement idsEl) ||
                    idsEl.ValueKind != JsonValueKind.Array || idsEl.GetArrayLength() > MaxServerMods)
                {
                    return new PipeParseResult(PipeMessageKind.Invalid, null, "invalid_mods");
                }

                string[] ids = [.. idsEl.EnumerateArray().Select(static e => e.ValueKind == JsonValueKind.String ? e.GetString()! : string.Empty)];
                return ids.All(ModRules.IsValidId)
                    ? new PipeParseResult(PipeMessageKind.Mods, null, string.Empty, ids)
                    : new PipeParseResult(PipeMessageKind.Invalid, null, "invalid_mod_id");
            }

            if (!string.Equals(msgType, "helper_token", StringComparison.Ordinal))
            {
                return new PipeParseResult(PipeMessageKind.Invalid, null, "unknown_type");
            }

            // Strict schema: only type, token, user_id, ttl, account are allowed.
            foreach (string key in seenKeys)
            {
                if (key is not ("type" or "token" or "user_id" or "ttl" or "account"))
                {
                    return new PipeParseResult(PipeMessageKind.Invalid, null, "unexpected_field");
                }
            }

            if (!doc.RootElement.TryGetProperty("token", out JsonElement tokenEl) ||
                tokenEl.ValueKind != JsonValueKind.String)
            {
                return new PipeParseResult(PipeMessageKind.Invalid, null, "missing_token");
            }

            string token = tokenEl.GetString() ?? string.Empty;
            if (!IsValidUrlSafeToken(token))
            {
                return new PipeParseResult(PipeMessageKind.Invalid, null, "invalid_token");
            }

            if (!doc.RootElement.TryGetProperty("user_id", out JsonElement uidEl) ||
                uidEl.ValueKind != JsonValueKind.Number ||
                !uidEl.TryGetInt32(out int userId) ||
                userId <= 0)
            {
                return new PipeParseResult(PipeMessageKind.Invalid, null, "invalid_user_id");
            }

            if (!doc.RootElement.TryGetProperty("ttl", out JsonElement ttlEl) ||
                ttlEl.ValueKind != JsonValueKind.Number ||
                !ttlEl.TryGetInt32(out int ttl) ||
                ttl is < 1 or > 3600)
            {
                return new PipeParseResult(PipeMessageKind.Invalid, null, "invalid_ttl");
            }

            if (!doc.RootElement.TryGetProperty("account", out JsonElement accEl) ||
                accEl.ValueKind != JsonValueKind.String)
            {
                return new PipeParseResult(PipeMessageKind.Invalid, null, "missing_account");
            }

            string account = (accEl.GetString() ?? string.Empty).Trim();
            if (account.Length is < 1 or > 128 || HasControlChars(account))
            {
                return new PipeParseResult(PipeMessageKind.Invalid, null, "invalid_account");
            }

            return new PipeParseResult(
                PipeMessageKind.HelperToken,
                new HelperTokenMessage(token, userId, ttl, account),
                string.Empty);
        }
        catch (JsonException)
        {
            return new PipeParseResult(PipeMessageKind.Invalid, null, "malformed_json");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(copy);
        }
    }

    public static bool IsValidUrlSafeToken(string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length is < 16 or > 128)
        {
            return false;
        }

        foreach (char ch in token)
        {
            bool valid = (ch >= 'A' && ch <= 'Z') ||
                         (ch >= 'a' && ch <= 'z') ||
                         (ch >= '0' && ch <= '9') ||
                         ch is '-' or '_';
            if (!valid)
            {
                return false;
            }
        }

        return true;
    }

    private static bool HasControlChars(string value)
    {
        foreach (char ch in value)
        {
            if (char.IsControl(ch))
            {
                return true;
            }
        }

        return false;
    }

    internal static string? QueryProcessImagePath(uint pid)
    {
        IntPtr hProc = NativeMethods.OpenProcess(
            NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION,
            bInheritHandle: false,
            pid);
        if (hProc == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            char[] buf = new char[1024];
            uint len = (uint)buf.Length;
            if (!NativeMethods.QueryFullProcessImageNameW(hProc, 0, buf, ref len) || len == 0)
            {
                return null;
            }

            return new string(buf, 0, (int)len);
        }
        finally
        {
            NativeMethods.CloseHandle(hProc);
        }
    }

    private static string GetCurrentUserSidString()
    {
        if (!NativeMethods.OpenProcessToken(
                NativeMethods.GetCurrentProcess(),
                NativeMethods.TOKEN_QUERY,
                out IntPtr tokenHandle))
        {
            int err = Marshal.GetLastWin32Error();
            throw new Win32Exception(err, $"OpenProcessToken failed ({err}).");
        }

        IntPtr tokenInfoPtr = IntPtr.Zero;
        IntPtr sidStringPtr = IntPtr.Zero;
        try
        {
            NativeMethods.GetTokenInformation(tokenHandle, NativeMethods.TokenUser, IntPtr.Zero, 0, out uint needed);
            if (needed == 0)
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, $"GetTokenInformation(size) failed ({err}).");
            }

            tokenInfoPtr = Marshal.AllocHGlobal((int)needed);
            if (!NativeMethods.GetTokenInformation(tokenHandle, NativeMethods.TokenUser, tokenInfoPtr, needed, out _))
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, $"GetTokenInformation(TokenUser) failed ({err}).");
            }

            // TOKEN_USER starts with SID_AND_ATTRIBUTES { PSID Sid; DWORD Attributes; }.
            IntPtr sidPtr = Marshal.ReadIntPtr(tokenInfoPtr);
            if (!NativeMethods.ConvertSidToStringSidW(sidPtr, out sidStringPtr) || sidStringPtr == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, $"ConvertSidToStringSidW failed ({err}).");
            }

            string sid = Marshal.PtrToStringUni(sidStringPtr) ?? string.Empty;
            if (!sid.StartsWith("S-1-", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Unexpected current user SID format.");
            }

            return sid;
        }
        finally
        {
            if (sidStringPtr != IntPtr.Zero)
            {
                NativeMethods.LocalFree(sidStringPtr);
            }

            if (tokenInfoPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(tokenInfoPtr);
            }

            NativeMethods.CloseHandle(tokenHandle);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (_stopEvent != IntPtr.Zero)
        {
            NativeMethods.SetEvent(_stopEvent);
        }

        if (_pipeHandle != NativeMethods.INVALID_HANDLE_VALUE)
        {
            NativeMethods.CancelIoEx(_pipeHandle, IntPtr.Zero);
        }

        if (_listenTask is not null)
        {
            Task completed = await Task.WhenAny(_listenTask, Task.Delay(150)).ConfigureAwait(false);
            if (completed != _listenTask)
            {
                IntPtr workerThread = Volatile.Read(ref _workerThreadHandle);
                if (workerThread != IntPtr.Zero)
                {
                    NativeMethods.CancelSynchronousIo(workerThread);
                }

                try
                {
                    await _listenTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                }
                catch
                {
                    // Best-effort worker shutdown.
                }
            }
        }

        if (_pipeHandle != NativeMethods.INVALID_HANDLE_VALUE)
        {
            NativeMethods.CloseHandle(_pipeHandle);
            _pipeHandle = NativeMethods.INVALID_HANDLE_VALUE;
        }

        if (_stopEvent != IntPtr.Zero)
        {
            NativeMethods.CloseHandle(_stopEvent);
            _stopEvent = IntPtr.Zero;
        }
    }

    private static class NativeMethods
    {
        public static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);

        public const uint PIPE_ACCESS_DUPLEX = 0x00000003;
        public const uint FILE_FLAG_FIRST_PIPE_INSTANCE = 0x00080000;
        public const uint FILE_FLAG_OVERLAPPED = 0x40000000;

        public const uint PIPE_WAIT = 0x00000000;
        public const uint PIPE_READMODE_MESSAGE = 0x00000002;
        public const uint PIPE_TYPE_MESSAGE = 0x00000004;
        public const uint PIPE_REJECT_REMOTE_CLIENTS = 0x00000008;

        public const uint SDDL_REVISION_1 = 1;
        public const uint TOKEN_QUERY = 0x0008;
        public const int TokenUser = 1;
        public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        public const uint THREAD_TERMINATE = 0x0001;

        public const uint WAIT_OBJECT_0 = 0x00000000;
        public const uint WAIT_TIMEOUT = 0x00000102;
        public const uint INFINITE = 0xFFFFFFFF;

        public const int ERROR_MORE_DATA = 234;
        public const int ERROR_PIPE_CONNECTED = 535;
        public const int ERROR_OPERATION_ABORTED = 995;
        public const int ERROR_IO_PENDING = 997;
        public const int ERROR_TIMEOUT = 1460;

        [StructLayout(LayoutKind.Sequential)]
        public struct SECURITY_ATTRIBUTES
        {
            public uint nLength;
            public IntPtr lpSecurityDescriptor;
            [MarshalAs(UnmanagedType.Bool)]
            public bool bInheritHandle;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct OVERLAPPED
        {
            public nuint Internal;
            public nuint InternalHigh;
            public uint Offset;
            public uint OffsetHigh;
            public IntPtr hEvent;
        }

        [DllImport("kernel32.dll", EntryPoint = "CreateNamedPipeW", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateNamedPipeW(
            string lpName,
            uint dwOpenMode,
            uint dwPipeMode,
            uint nMaxInstances,
            uint nOutBufferSize,
            uint nInBufferSize,
            uint nDefaultTimeOut,
            ref SECURITY_ATTRIBUTES lpSecurityAttributes);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ConnectNamedPipe(IntPtr hNamedPipe, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DisconnectNamedPipe(IntPtr hNamedPipe);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetNamedPipeClientProcessId(IntPtr Pipe, out uint ClientProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ReadFile(
            IntPtr hFile,
            IntPtr lpBuffer,
            uint nNumberOfBytesToRead,
            out uint lpNumberOfBytesRead,
            IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool WriteFile(
            IntPtr hFile,
            IntPtr lpBuffer,
            uint nNumberOfBytesToWrite,
            out uint lpNumberOfBytesWritten,
            IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool FlushFileBuffers(IntPtr hFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetOverlappedResult(
            IntPtr hFile,
            IntPtr lpOverlapped,
            out uint lpNumberOfBytesTransferred,
            [MarshalAs(UnmanagedType.Bool)] bool bWait);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CancelIoEx(IntPtr hFile, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CancelSynchronousIo(IntPtr hThread);

        [DllImport("kernel32.dll", EntryPoint = "CreateEventW", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateEventW(
            IntPtr lpEventAttributes,
            [MarshalAs(UnmanagedType.Bool)] bool bManualReset,
            [MarshalAs(UnmanagedType.Bool)] bool bInitialState,
            string? lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetEvent(IntPtr hEvent);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ResetEvent(IntPtr hEvent);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern uint WaitForMultipleObjects(
            uint nCount,
            [In] IntPtr[] lpHandles,
            [MarshalAs(UnmanagedType.Bool)] bool bWaitAll,
            uint dwMilliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr OpenProcess(
            uint dwDesiredAccess,
            [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
            uint dwProcessId);

        [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool QueryFullProcessImageNameW(
            IntPtr hProcess,
            uint dwFlags,
            [Out] char[] lpExeName,
            ref uint lpdwSize);

        [DllImport("kernel32.dll")]
        public static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll")]
        public static extern uint GetCurrentThreadId();

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr OpenThread(
            uint dwDesiredAccess,
            [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
            uint dwThreadId);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr LocalFree(IntPtr hMem);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool OpenProcessToken(
            IntPtr ProcessHandle,
            uint DesiredAccess,
            out IntPtr TokenHandle);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetTokenInformation(
            IntPtr TokenHandle,
            int TokenInformationClass,
            IntPtr TokenInformation,
            uint TokenInformationLength,
            out uint ReturnLength);

        [DllImport("advapi32.dll", EntryPoint = "ConvertSidToStringSidW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ConvertSidToStringSidW(IntPtr Sid, out IntPtr StringSid);

        [DllImport("advapi32.dll", EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
            string StringSecurityDescriptor,
            uint StringSDRevision,
            out IntPtr SecurityDescriptor,
            IntPtr SecurityDescriptorSize);
    }
}
