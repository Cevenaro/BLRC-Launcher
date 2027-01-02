using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using BlrClientUpdate.Protocol;

namespace BlrClientUpdate.P2P;

public enum HelperConnectionState
{
    Idle,
    WaitingForLogin,
    Connecting,
    Connected,
    Hosting,
    Error
}

public sealed record HelperStatusSnapshot(
    HelperConnectionState State,
    int UserId,
    string Account,
    string RelayHost,
    double? RelayRttMs,
    int? HostedMatchId,
    string HostedMatchTitle,
    int HostedPlayerCount,
    int HostedMaxPlayers,
    string Message);

/// <summary>A mod in the create menu of the game. The main server knows only approved mods, so a custom map has its descriptor.</summary>
public sealed record MenuMod(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("custom"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Custom = null)
{
    public static MenuMod Of(ModDescriptor mod)
        => new(mod.Id, mod.Version, ModRules.IsCustom(mod.Id) ? JsonSerializer.Serialize(mod, ProtocolJson.CanonicalManifestOptions) : null);
}

/// <summary>
/// Abstraction over a running headless server instance so <see cref="HelperSessionClient"/> can be
/// unit-tested without launching a real <c>BLR.exe</c>.
/// </summary>
public interface IHostedMatch : IAsyncDisposable
{
    int Port { get; }
    HostMatchConfig Config { get; }
    Task<int> BootAsync(TimeSpan? timeout = null, int? preferredPort = null, CancellationToken cancellationToken = default);
    Task<RuleUpdateResult> ApplyRulesAsync(RuleUpdateRequest update, CancellationToken cancellationToken = default);
    void StartWatch(
        Func<int, int, string, Task> onPlayerEvent,
        Func<int, string, string, int, int, Task> onMatchStatus,
        Func<int, MatchSnapshot, Task>? onMatchReport = null);
    Task StopAsync();
}

internal sealed class HeadlessHostedMatchAdapter : IHostedMatch
{
    private readonly HeadlessServerHost _inner;

    public HeadlessHostedMatchAdapter(HeadlessServerHost inner) => _inner = inner;

    public int Port => _inner.Port;
    public HostMatchConfig Config => _inner.Config;

    public Task<int> BootAsync(TimeSpan? timeout = null, int? preferredPort = null, CancellationToken cancellationToken = default)
        => _inner.BootAsync(timeout, preferredPort, cancellationToken);

    public Task<RuleUpdateResult> ApplyRulesAsync(RuleUpdateRequest update, CancellationToken cancellationToken = default)
        => _inner.ApplyRulesAsync(update, cancellationToken);

    public void StartWatch(
        Func<int, int, string, Task> onPlayerEvent,
        Func<int, string, string, int, int, Task> onMatchStatus,
        Func<int, MatchSnapshot, Task>? onMatchReport = null)
        => _inner.StartWatch(onPlayerEvent, onMatchStatus, onMatchReport);

    public Task StopAsync() => _inner.StopAsync();

    public ValueTask DisposeAsync() => _inner.DisposeAsync();
}

/// <summary>
/// Native C# Main Server <c>/helper</c> WebSocket client: authenticates exclusively with MAIN-issued
/// post-auth single-use helper tokens (<c>hello</c>) and rotating RAM-only <c>resume_token</c> values
/// (<c>resume</c>) over TLS (<c>wss://</c> for all non-loopback hosts), selects lowest-RTT STUN/TURN relay,
/// hosts headless <c>BLR.exe</c> servers with live rule updates, serves join tickets to
/// <see cref="LocalShimServer"/>, and bridges remote peers via <see cref="IceUdpPipe"/>.
/// </summary>
public sealed class HelperSessionClient : IAsyncDisposable
{
    private readonly Uri _wsUri;
    private readonly string _gameExePath;
    private readonly Func<string, string, HostMatchConfig, IHostedMatch>? _hostFactory;
    private readonly Func<string, int, CancellationToken, Task<double?>> _stunProber;
    private readonly Action<string>? _log;

    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly object _authLock = new();
    private readonly object _statusLock = new();

    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pendingTickets = new();
    private readonly ConcurrentDictionary<int, IHostedMatch> _ownedMatches = new();
    private readonly ConcurrentDictionary<int, LocalUdpBridge> _bridges = new();
    private readonly ConcurrentDictionary<(int MatchId, int PeerId), IceUdpPipe> _pipes = new();
    private readonly ConcurrentDictionary<int, ListedMatch> _listedMatches = new();
    private readonly ConcurrentDictionary<int, double> _rttByMatch = new();
    private readonly NodePings _nodePings;
    private readonly ConcurrentDictionary<int, HashSet<int>> _hostedPlayers = new();
    private readonly ConcurrentDictionary<int, CancellationTokenSource> _autoStopTimers = new();

    private readonly PingResponder _pingResponder = new();
    private LocalShimServer? _shim;
    private JoinTicketCache? _ticketCache;

    private ClientWebSocket? _ws;
    private CancellationTokenSource? _runCts;
    private CancellationTokenSource? _sessionCts;
    private CancellationTokenSource? _turnRefreshCts;
    private Task? _runTask;

    private byte[]? _pendingHelloToken;
    private byte[]? _resumeToken;
    private string _account = string.Empty;
    private volatile int _userId;
    private volatile bool _autoStopOnLeave;
    private volatile IReadOnlyList<MenuMod> _menuMods = [];
    private volatile TurnRelayCredentials? _turn;
    private string _selectedRelayHost = string.Empty;
    private int _selectedRelayPort;
    private double? _selectedRelayRttMs;
    private int _nextTicketReq;
    private bool _isAuthenticated;
    private bool _authFailed;
    private bool _disposed;

    private HelperStatusSnapshot _status = new(
        HelperConnectionState.WaitingForLogin,
        0,
        string.Empty,
        string.Empty,
        null,
        null,
        string.Empty,
        0,
        0,
        "Waiting for in-game login...");

    public HelperSessionClient(
        string serverTarget,
        string gameExePath,
        Uri? explicitHelperUri = null,
        Func<string, string, HostMatchConfig, IHostedMatch>? hostFactory = null,
        Func<string, int, CancellationToken, Task<double?>>? stunProber = null,
        Action<string>? log = null)
    {
        _wsUri = ValidateHelperUri(explicitHelperUri ?? BuildHelperWebSocketUri(serverTarget));
        _gameExePath = gameExePath;
        _hostFactory = hostFactory;
        _stunProber = stunProber ?? ((h, p, ct) => StunClient.ProbeRttAsync(h, p, TimeSpan.FromSeconds(1), ct));
        _log = log;
        _nodePings = new NodePings(
            () => _turn,
            SendIceSignalAsync,
            id => _pipes.TryGetValue((id, 0), out IceUdpPipe? pipe) && pipe.InUse);
    }

    public event Action<HelperStatusSnapshot>? StatusChanged;

    public HelperStatusSnapshot CurrentStatus
    {
        get
        {
            lock (_statusLock)
            {
                return _status;
            }
        }
    }

    public int UserId => _userId;

    public bool HasActiveHostedMatch => !_ownedMatches.IsEmpty;

    /// <summary>
    /// When <c>true</c>, leaving your own hosted match triggers a brief grace period (default 3s, cancelled if
    /// you rejoin) followed by shutting down the hosted server. Defaults to <c>false</c> so hosted servers stay up.
    /// </summary>
    public bool AutoStopOnLeave
    {
        get => _autoStopOnLeave;
        set
        {
            _autoStopOnLeave = value;
            if (!value)
            {
                CancelAllAutoStopTimers();
            }
        }
    }

    /// <summary>The game can load the mods of a server. The main server shows servers with mods only then.</summary>
    public bool ModsSupported { get; set; }

    /// <summary>Checks and opens the files of these mods for a hosted match.</summary>
    public Func<IReadOnlyList<string>, CancellationToken, Task<HostedMods>>? OpenMods { get; set; }

    /// <summary>Tells the main server which mods are in the create menu of the game. The order gives the map numbers of that menu.</summary>
    public Task SetMenuModsAsync(IReadOnlyList<MenuMod> mods)
    {
        _menuMods = mods;
        lock (_authLock)
        {
            if (!_isAuthenticated)
            {
                return Task.CompletedTask;
            }
        }

        return SendMenuModsAsync();
    }

    private Task SendMenuModsAsync() => SendJsonAsync(new { type = "menu_mods", mods = _menuMods }, CancellationToken.None);

    /// <summary>
    /// Grace window before auto-stopping after the host leaves when <see cref="AutoStopOnLeave"/> is enabled.
    /// </summary>
    public TimeSpan AutoStopLeaveGrace { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Backoff delay before reconnecting with a rotating <c>resume_token</c> after a transient WebSocket drop.
    /// </summary>
    public TimeSpan ReconnectDelay { get; set; } = TimeSpan.FromSeconds(3);

    public TurnRelayCredentials? CurrentTurn => _turn;

    public Uri HelperUri => _wsUri;

    /// <summary>
    /// Returns <see langword="true"/> only when <paramref name="host"/> is a strict loopback host
    /// (<c>127.0.0.1</c>, <c>localhost</c>, or <c>::1</c>).
    /// </summary>
    public static bool IsLoopbackHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        string normalized = host.Trim();
        if (normalized.StartsWith('[') && normalized.EndsWith(']') && normalized.Length > 2)
        {
            normalized = normalized[1..^1];
        }

        return normalized.Equals("127.0.0.1", StringComparison.Ordinal) ||
               normalized.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals("::1", StringComparison.Ordinal);
    }

    /// <summary>
    /// Enforces TLS (<c>wss://</c>) for all non-loopback hosts. Cleartext <c>ws://</c> is strictly permitted
    /// only for <c>127.0.0.1</c>, <c>localhost</c>, or <c>::1</c>.
    /// </summary>
    public static Uri ValidateHelperUri(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!uri.IsAbsoluteUri)
        {
            throw new ArgumentException("Helper WebSocket URI must be absolute.", nameof(uri));
        }

        if (uri.Scheme.Equals("wss", StringComparison.OrdinalIgnoreCase))
        {
            return uri;
        }

        if (uri.Scheme.Equals("ws", StringComparison.OrdinalIgnoreCase))
        {
            if (IsLoopbackHost(uri.Host))
            {
                return uri;
            }

            throw new ArgumentException(
                $"Cleartext ws:// helper connection to non-loopback host '{uri.Host}' is forbidden. Use wss://.",
                nameof(uri));
        }

        throw new ArgumentException(
            $"Unsupported helper WebSocket scheme '{uri.Scheme}'. Only wss:// (or ws:// on loopback) is permitted.",
            nameof(uri));
    }

    /// <summary>
    /// Builds the Main Server <c>/helper</c> WebSocket URI:
    /// loopback (<c>127.0.0.1</c>, <c>localhost</c>, <c>::1</c>) -> <c>ws://&lt;host&gt;:9010/helper</c>;
    /// all non-loopback hosts (domains and remote IPs) -> <c>wss://&lt;host&gt;/helper</c>.
    /// Rejects explicit cleartext <c>ws://</c> URIs targeting non-loopback hosts.
    /// </summary>
    public static Uri BuildHelperWebSocketUri(string serverTarget)
    {
        string trimmed = (serverTarget ?? string.Empty).Trim();
        if (trimmed.Contains("://", StringComparison.Ordinal))
        {
            return ValidateHelperUri(new Uri(trimmed, UriKind.Absolute));
        }

        string host = ExtractHost(trimmed);
        if (string.IsNullOrEmpty(host))
        {
            host = "127.0.0.1";
        }

        string uriHost = host.Contains(':', StringComparison.Ordinal) && !host.StartsWith('[')
            ? $"[{host}]"
            : host;

        Uri built = IsLoopbackHost(host)
            ? new Uri($"ws://{uriHost}:9010/helper")
            : new Uri($"wss://{uriHost}/helper");

        return ValidateHelperUri(built);
    }

    private static string ExtractHost(string trimmed)
    {
        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        if (trimmed.StartsWith('['))
        {
            int closeBracket = trimmed.IndexOf(']');
            if (closeBracket > 1)
            {
                return trimmed[1..closeBracket].Trim();
            }
        }

        if (IPAddress.TryParse(trimmed, out _))
        {
            return trimmed;
        }

        int colon = trimmed.IndexOf(':');
        if (colon > 0 && colon == trimmed.LastIndexOf(':'))
        {
            return trimmed[..colon].Trim();
        }

        return trimmed;
    }

    public void Start()
    {
        if (_runTask is not null)
        {
            return;
        }

        _runCts = new CancellationTokenSource();
        _runTask = Task.Run(() => RunLoopAsync(_runCts.Token));
    }

    /// <summary>
    /// Accepts a MAIN-issued post-authentication single-use helper token delivered over <see cref="LoginPipeServer"/>.
    /// Token bytes are held strictly in RAM and zeroed immediately after the <c>hello</c> handshake.
    /// </summary>
    public void UpdateToken(string token, int userId, string account)
    {
        if (_disposed)
        {
            return;
        }

        string cleanToken = (token ?? string.Empty).Trim();
        string cleanAcc = (account ?? string.Empty).Trim();
        if (cleanToken.Length == 0 || userId <= 0)
        {
            return;
        }

        byte[] tokenBytes = Encoding.UTF8.GetBytes(cleanToken);
        bool shouldReconnect;

        lock (_authLock)
        {
            // If already connected & authenticated for the exact same user (e.g., player relaunched BLR.exe
            // while hosting a server), keep the active /helper WebSocket and hosted match undisturbed.
            if (_isAuthenticated &&
                !_authFailed &&
                _userId == userId &&
                _ws is { State: WebSocketState.Open })
            {
                if (cleanAcc.Length > 0)
                {
                    _account = cleanAcc;
                }

                CryptographicOperations.ZeroMemory(tokenBytes);
                shouldReconnect = false;
            }
            else
            {
                ZeroAndClear(ref _pendingHelloToken);
                ZeroAndClear(ref _resumeToken);
                _pendingHelloToken = tokenBytes;
                if (cleanAcc.Length > 0)
                {
                    _account = cleanAcc;
                }

                _authFailed = false;
                _isAuthenticated = false;
                shouldReconnect = true;
            }
        }

        if (shouldReconnect)
        {
            string label = cleanAcc.Length > 0 ? $"Connecting P2P helper as {cleanAcc}..." : "Connecting P2P helper...";
            UpdateStatus(HelperConnectionState.Connecting, label);
            try { _sessionCts?.Cancel(); } catch { /* ignore */ }
        }
    }

    /// <summary>
    /// Handles an explicit in-game logout (<c>{"type":"logout"}</c> over the hardened pipe):
    /// wipes all in-memory tokens, disconnects <c>/helper</c>, and tears down non-hosted idle state cleanly.
    /// </summary>
    public void OnExplicitLogout()
    {
        lock (_authLock)
        {
            ZeroAndClear(ref _pendingHelloToken);
            ZeroAndClear(ref _resumeToken);
            _account = string.Empty;
            _userId = 0;
            _authFailed = false;
            _isAuthenticated = false;
        }

        CancelTurnRefresh();
        _turn = null;
        _selectedRelayHost = string.Empty;
        _selectedRelayPort = 0;
        _selectedRelayRttMs = null;

        _listedMatches.Clear();
        foreach (var key in _pipes.Keys.ToArray())
        {
            if (!_ownedMatches.ContainsKey(key.MatchId) && _pipes.TryRemove(key, out IceUdpPipe? joinerPipe))
            {
                joinerPipe.Dispose();
            }
        }

        try { _sessionCts?.Cancel(); } catch { /* ignore */ }

        if (_ownedMatches.IsEmpty)
        {
            UpdateStatus(HelperConnectionState.WaitingForLogin, "Signed out — waiting for in-game login...");
        }
        else
        {
            RefreshCurrentStatus();
        }
    }

    public async Task StopHostedMatchAsync()
    {
        foreach (int matchId in _ownedMatches.Keys.ToArray())
        {
            await SendJsonAsync(new { type = "stop", match = matchId }, CancellationToken.None).ConfigureAwait(false);
            await StopMatchInternalAsync(matchId, "stopped by host").ConfigureAwait(false);
        }
    }

    private bool HasAuthMaterial(out bool authFailed)
    {
        lock (_authLock)
        {
            authFailed = _authFailed;
            return !authFailed && (_pendingHelloToken is not null || _resumeToken is not null);
        }
    }

    private (bool IsResume, byte[]? TokenBytes) AcquireHandshakeToken()
    {
        lock (_authLock)
        {
            if (_pendingHelloToken is not null)
            {
                byte[] helloToken = _pendingHelloToken;
                _pendingHelloToken = null; // Single-use: caller wipes immediately after send.
                return (false, helloToken);
            }

            if (_resumeToken is not null)
            {
                byte[] copy = new byte[_resumeToken.Length];
                Buffer.BlockCopy(_resumeToken, 0, copy, 0, _resumeToken.Length);
                return (true, copy);
            }

            return (false, null);
        }
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (!HasAuthMaterial(out bool authFailed))
            {
                if (!authFailed && CurrentStatus.State != HelperConnectionState.WaitingForLogin && _ownedMatches.IsEmpty)
                {
                    UpdateStatus(HelperConnectionState.WaitingForLogin, "Waiting for in-game login...");
                }

                try { await Task.Delay(150, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                continue;
            }

            using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _sessionCts = sessionCts;

            try
            {
                await RunSingleSessionAsync(sessionCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException)
            {
                // Token update or explicit logout triggered immediate state transition.
                continue;
            }
            catch (Exception ex)
            {
                string safeMsg = SanitizeStatusMessage(ex.Message);
                _log?.Invoke($"Helper disconnected: {safeMsg}");
                bool isAuthFailed;
                lock (_authLock)
                {
                    isAuthFailed = _authFailed;
                }

                if (!isAuthFailed)
                {
                    UpdateStatus(HelperConnectionState.Error, $"Helper reconnecting: {safeMsg}");
                }
            }
            finally
            {
                _sessionCts = null;
                CancelTurnRefresh();
                lock (_authLock)
                {
                    _isAuthenticated = false;
                }
            }

            if (!HasAuthMaterial(out _))
            {
                continue;
            }

            TimeSpan delay = ReconnectDelay > TimeSpan.Zero ? ReconnectDelay : TimeSpan.FromMilliseconds(50);
            try
            {
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task RunSingleSessionAsync(CancellationToken ct)
    {
        ValidateHelperUri(_wsUri);

        UpdateStatus(HelperConnectionState.Connecting, $"Connecting to {_wsUri.Host}...");
        using var ws = new ClientWebSocket();
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);

        using (var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            connectTimeout.CancelAfter(TimeSpan.FromSeconds(15));
            await ws.ConnectAsync(_wsUri, connectTimeout.Token).ConfigureAwait(false);
        }

        _ws = ws;
        CancellationTokenSource? pingCts = null;
        Task? pingTask = null;

        byte[] buffer = new byte[65536];
        using var msgStream = new MemoryStream();

        try
        {
            (bool isResume, byte[]? authTokenBytes) = AcquireHandshakeToken();
            if (authTokenBytes is null || authTokenBytes.Length == 0)
            {
                return;
            }

            await SendAuthFrameAndZeroAsync(ws, isResume, authTokenBytes, ct).ConfigureAwait(false);

            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                msgStream.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        return;
                    }

                    if (msgStream.Length + result.Count <= 262144)
                    {
                        msgStream.Write(buffer, 0, result.Count);
                    }
                }
                while (!result.EndOfMessage);

                if (result.MessageType != WebSocketMessageType.Text || msgStream.Length == 0)
                {
                    continue;
                }

                JsonElement clonedRoot;
                string kind;
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(
                        new ReadOnlyMemory<byte>(msgStream.GetBuffer(), 0, (int)msgStream.Length));
                    if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    kind = GetString(doc.RootElement, "type");
                    clonedRoot = doc.RootElement.Clone();
                }
                finally
                {
                    // Always wipe receive buffers immediately so rotating resume_token bytes never linger in RAM.
                    CryptographicOperations.ZeroMemory(msgStream.GetBuffer().AsSpan(0, (int)msgStream.Length));
                    CryptographicOperations.ZeroMemory(buffer);
                }

                if (kind == "welcome" && pingTask is null)
                {
                    pingCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    pingTask = Task.Run(() => HeartbeatLoopAsync(pingCts.Token), pingCts.Token);
                }

                await HandleMessageAsync(clonedRoot, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
            CryptographicOperations.ZeroMemory(msgStream.GetBuffer());

            if (pingCts is not null)
            {
                await pingCts.CancelAsync().ConfigureAwait(false);
                if (pingTask is not null)
                {
                    try { await pingTask.ConfigureAwait(false); } catch { /* ignore */ }
                }
                pingCts.Dispose();
            }

            _ws = null;
            FailPendingTickets();
        }
    }

    private async Task SendAuthFrameAndZeroAsync(
        ClientWebSocket ws,
        bool isResume,
        byte[] authTokenBytes,
        CancellationToken ct)
    {
        using var frameStream = new MemoryStream(256);
        try
        {
            using (var writer = new Utf8JsonWriter(frameStream))
            {
                writer.WriteStartObject();
                writer.WriteString("type"u8, isResume ? "resume"u8 : "hello"u8);
                writer.WriteString("token"u8, authTokenBytes);
                writer.WriteBoolean("mods_v1"u8, ModsSupported);
                writer.WriteEndObject();
            }

            int frameLen = (int)frameStream.Length;
            byte[] frameBuf = frameStream.GetBuffer();

            await _sendLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (ws.State == WebSocketState.Open)
                {
                    await ws.SendAsync(
                            new ArraySegment<byte>(frameBuf, 0, frameLen),
                            WebSocketMessageType.Text,
                            endOfMessage: true,
                            ct)
                        .ConfigureAwait(false);
                }
            }
            finally
            {
                _sendLock.Release();
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(authTokenBytes);
            CryptographicOperations.ZeroMemory(frameStream.GetBuffer());
        }
    }

    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                await SendJsonAsync(new { type = "ping" }, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Session ended.
        }
    }

    private async Task HandleMessageAsync(JsonElement msg, CancellationToken ct)
    {
        string kind = GetString(msg, "type");
        switch (kind)
        {
            case "welcome":
            {
                _userId = GetInt(msg, "user_id");
                string welcomeAccount = GetString(msg, "account").Trim();
                string resumeTok = GetString(msg, "resume_token").Trim();
                byte[]? newResumeBytes = resumeTok.Length > 0 ? Encoding.UTF8.GetBytes(resumeTok) : null;

                string displayAccount;
                lock (_authLock)
                {
                    if (welcomeAccount.Length > 0)
                    {
                        _account = welcomeAccount;
                    }

                    if (newResumeBytes is not null)
                    {
                        ZeroAndClear(ref _resumeToken);
                        _resumeToken = newResumeBytes;
                    }

                    _isAuthenticated = true;
                    _authFailed = false;
                    displayAccount = _account;
                }

                UpdateStatus(
                    _ownedMatches.IsEmpty ? HelperConnectionState.Connected : HelperConnectionState.Hosting,
                    displayAccount.Length > 0 ? $"P2P helper connected ({displayAccount})" : "P2P helper connected");

                if (_menuMods.Count > 0)
                {
                    await SendMenuModsAsync().ConfigureAwait(false);
                }

                if (msg.TryGetProperty("relays", out JsonElement relaysEl) && relaysEl.ValueKind == JsonValueKind.Array)
                {
                    _ = Task.Run(() => PickBestRelayAsync(relaysEl.Clone(), ct), ct);
                }
                break;
            }
            case "error":
            {
                string err = SanitizeStatusMessage(GetString(msg, "error"));
                if (string.IsNullOrEmpty(err))
                {
                    err = "rejected";
                }

                bool wasAuthed;
                lock (_authLock)
                {
                    wasAuthed = _isAuthenticated;
                }

                if (!wasAuthed ||
                    err.Contains("login", StringComparison.OrdinalIgnoreCase) ||
                    err.Contains("token", StringComparison.OrdinalIgnoreCase) ||
                    err.Contains("auth", StringComparison.OrdinalIgnoreCase) ||
                    err.Contains("resume", StringComparison.OrdinalIgnoreCase) ||
                    err.Contains("expired", StringComparison.OrdinalIgnoreCase) ||
                    err.Contains("revoked", StringComparison.OrdinalIgnoreCase) ||
                    err.Contains("unauthorized", StringComparison.OrdinalIgnoreCase))
                {
                    lock (_authLock)
                    {
                        ZeroAndClear(ref _pendingHelloToken);
                        ZeroAndClear(ref _resumeToken);
                        _authFailed = true;
                        _isAuthenticated = false;
                    }

                    UpdateStatus(HelperConnectionState.Error, $"Helper authentication failed: {err}");
                }

                throw new InvalidOperationException(err);
            }
            case "relay":
            {
                if (GetBool(msg, "ok"))
                {
                    string host = GetString(msg, "host");
                    int port = GetInt(msg, "port");
                    string username = GetString(msg, "username");
                    string password = GetString(msg, "password");
                    int lifetime = GetInt(msg, "lifetime", 180);
                    _turn = new TurnRelayCredentials(host, port, username, password, lifetime);
                    _selectedRelayHost = host;
                    _selectedRelayPort = port;
                    ScheduleTurnRefresh(host, port, lifetime, ct);
                    RefreshCurrentStatus();
                }
                break;
            }
            case "matches":
            {
                if (msg.TryGetProperty("matches", out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    HandleMatches(arr);
                }
                break;
            }
            case "host":
            {
                HostMatchConfig cfg = ParseHostConfig(msg);
                _ = Task.Run(() => HandleHostAsync(cfg, ct), ct);
                break;
            }
            case "update_rules":
            {
                RuleUpdateRequest req = ParseRuleUpdate(msg);
                _ = Task.Run(() => HandleUpdateRulesAsync(req, ct), ct);
                break;
            }
            case "stop":
            {
                int matchId = GetInt(msg, "match");
                string reason = GetString(msg, "reason");
                await StopMatchInternalAsync(matchId, reason).ConfigureAwait(false);
                break;
            }
            case "join_ticket":
            {
                int reqId = GetInt(msg, "req");
                if (_pendingTickets.TryRemove(reqId, out var tcs))
                {
                    tcs.TrySetResult(msg);
                }
                break;
            }
            case "ice":
            case "candidate":
            case "ice_done":
            {
                await HandleIceSignalAsync(kind, msg).ConfigureAwait(false);
                break;
            }
        }
    }

    private async Task PickBestRelayAsync(JsonElement relaysEl, CancellationToken ct)
    {
        var candidates = new List<(string Host, int Port)>();
        foreach (JsonElement item in relaysEl.EnumerateArray())
        {
            string h = GetString(item, "host");
            int p = GetInt(item, "port");
            if (!string.IsNullOrWhiteSpace(h) && p > 0)
            {
                candidates.Add((h, p));
            }
        }

        if (candidates.Count == 0)
        {
            return;
        }

        Task<(string Host, int Port, double? Rtt)>[] probes = candidates.Select(async c =>
        {
            double? rtt = await _stunProber(c.Host, c.Port, ct).ConfigureAwait(false);
            return (c.Host, c.Port, rtt);
        }).ToArray();

        var results = await Task.WhenAll(probes).ConfigureAwait(false);
        var best = results
            .Where(static r => r.Rtt is not null)
            .OrderBy(static r => r.Rtt!.Value)
            .FirstOrDefault();

        if (string.IsNullOrEmpty(best.Host))
        {
            return;
        }

        _selectedRelayHost = best.Host;
        _selectedRelayPort = best.Port;
        _selectedRelayRttMs = best.Rtt;
        _rttByMatch[0] = best.Rtt!.Value;
        RefreshCurrentStatus();

        await SendJsonAsync(new { type = "relay_pick", host = best.Host, port = best.Port }, ct).ConfigureAwait(false);
    }

    private void ScheduleTurnRefresh(string host, int port, int lifetimeSeconds, CancellationToken sessionCt)
    {
        CancelTurnRefresh();
        int delaySeconds = Math.Max(30, (int)(lifetimeSeconds * 0.75));
        _turnRefreshCts = CancellationTokenSource.CreateLinkedTokenSource(sessionCt);
        CancellationToken token = _turnRefreshCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds), token).ConfigureAwait(false);
                if (!token.IsCancellationRequested)
                {
                    await SendJsonAsync(new { type = "relay_pick", host, port }, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // Cancelled on disconnect or next refresh.
            }
            catch
            {
                // Best effort.
            }
        }, token);
    }

    private void CancelTurnRefresh()
    {
        CancellationTokenSource? cts = Interlocked.Exchange(ref _turnRefreshCts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { /* ignore */ }
            cts.Dispose();
        }
    }

    private void EnsureShimStarted()
    {
        if (_shim is { IsRunning: true })
        {
            return;
        }

        _ticketCache ??= new JoinTicketCache(RequestJoinTicketAsync, TimeSpan.FromSeconds(300));
        _shim = new LocalShimServer(_ticketCache, log: _log);
        _shim.Start();
    }

    private async Task<JoinTicket?> RequestJoinTicketAsync(int userId, CancellationToken ct)
    {
        int reqId = Interlocked.Increment(ref _nextTicketReq);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingTickets[reqId] = tcs;

        try
        {
            await SendJsonAsync(new { type = "ticket", req = reqId, user_id = userId }, ct).ConfigureAwait(false);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));
            using var reg = timeoutCts.Token.Register(() => tcs.TrySetCanceled());

            JsonElement reply = await tcs.Task.ConfigureAwait(false);
            if (!GetBool(reply, "ok"))
            {
                return null;
            }

            byte[] profile = Convert.FromBase64String(GetString(reply, "profile"));
            byte[] inventory = Convert.FromBase64String(GetString(reply, "inventory"));
            return new JoinTicket(profile, inventory, DateTime.UtcNow.AddSeconds(300));
        }
        catch
        {
            _pendingTickets.TryRemove(reqId, out _);
            return null;
        }
    }

    private async Task HandleHostAsync(HostMatchConfig cfg, CancellationToken ct)
    {
        int matchId = cfg.MatchId;
        try
        {
            if (_hostFactory is null && (string.IsNullOrWhiteSpace(_gameExePath) || !File.Exists(_gameExePath)))
            {
                throw new FileNotFoundException("BLR.exe path is missing or invalid.");
            }

            string shimHost = "127.0.0.2";
            if (_hostFactory is null)
            {
                EnsureShimStarted();
                shimHost = _shim!.BoundHost;
            }

            UpdateStatus(HelperConnectionState.Hosting, $"Booting hosted server '{cfg.Title}'...");

            IHostedMatch match = _hostFactory is not null
                ? _hostFactory(_gameExePath, shimHost, cfg)
                : new HeadlessHostedMatchAdapter(new HeadlessServerHost(_gameExePath, shimHost, cfg, log: _log, openMods: OpenMods));

            int port = await match.BootAsync(TimeSpan.FromSeconds(60), cancellationToken: ct).ConfigureAwait(false);
            _ownedMatches[matchId] = match;
            _hostedPlayers[matchId] = [];

            match.StartWatch(
                onPlayerEvent: async (mid, uid, ev) =>
                {
                    if (_hostedPlayers.TryGetValue(mid, out var set))
                    {
                        lock (set)
                        {
                            if (ev == "joined") set.Add(uid);
                            else if (ev == "left") set.Remove(uid);
                        }
                    }

                    if (ev == "joined")
                    {
                        _ticketCache?.Hold(uid, $"match-{mid}");
                        if (uid == _userId)
                        {
                            CancelAutoStopTimer(mid);
                        }
                    }
                    else if (ev == "left")
                    {
                        _ticketCache?.Release(uid, $"match-{mid}");
                        if (uid == _userId && _autoStopOnLeave)
                        {
                            ScheduleAutoStopOnHostLeave(mid);
                        }
                    }

                    RefreshCurrentStatus();
                    await SendJsonAsync(new { type = "player", match = mid, user_id = uid, @event = ev }, CancellationToken.None)
                        .ConfigureAwait(false);
                },
                onMatchStatus: async (mid, map, mode, gs, remaining) =>
                {
                    await SendJsonAsync(new
                    {
                        type = "match_status",
                        match = mid,
                        map,
                        mode,
                        game_status = gs,
                        remaining_time = remaining
                    }, CancellationToken.None).ConfigureAwait(false);
                },
                onMatchReport: async (mid, snap) =>
                {
                    var players = snap.Players
                        .Where(static p => p.UserId > 0)
                        .Select(static p => new
                        {
                            user_id = p.UserId,
                            name = p.Name,
                            team = p.Team,
                            kills = p.Kills,
                            deaths = p.Deaths,
                            assists = p.Assists,
                            score = p.Score
                        })
                        .ToArray();
                    await SendJsonAsync(new
                    {
                        type = "match_report",
                        match = mid,
                        map = snap.Map,
                        mode = snap.Game,
                        elapsed = snap.Elapsed,
                        players
                    }, CancellationToken.None).ConfigureAwait(false);
                });

            await SendJsonAsync(new { type = "ready", match = matchId, port }, ct).ConfigureAwait(false);

            if (cfg.ListenPort > 0)
            {
                var hosts = new List<string> { "127.0.0.1" };
                if (cfg.BrowserHost.StartsWith("240.0.0.", StringComparison.Ordinal))
                {
                    hosts.Add(cfg.BrowserHost);
                }

                var bridge = new LocalUdpBridge(port);
                try
                {
                    bridge.Open(cfg.ListenPort, hosts);
                    _bridges[matchId] = bridge;
                }
                catch
                {
                    bridge.Dispose();
                }
            }

            RefreshCurrentStatus();
        }
        catch (Exception ex)
        {
            _log?.Invoke($"Match {matchId} failed to boot: {ex.Message}");
            await SendJsonAsync(new { type = "host_failed", match = matchId, error = ex.Message }, CancellationToken.None)
                .ConfigureAwait(false);
            RefreshCurrentStatus();
        }
    }

    private async Task HandleUpdateRulesAsync(RuleUpdateRequest req, CancellationToken ct)
    {
        if (!_ownedMatches.TryGetValue(req.MatchId, out IHostedMatch? match))
        {
            await SendJsonAsync(new
            {
                type = "rules_updated",
                req = req.Req,
                match = req.MatchId,
                ok = false,
                port = 0,
                error = "match not hosted locally"
            }, ct).ConfigureAwait(false);
            return;
        }

        RuleUpdateResult res = await match.ApplyRulesAsync(req, ct).ConfigureAwait(false);
        if (res.Ok && _bridges.TryGetValue(req.MatchId, out LocalUdpBridge? bridge))
        {
            bridge.TargetGamePort = res.Port;
        }

        await SendJsonAsync(new
        {
            type = "rules_updated",
            req = req.Req,
            match = req.MatchId,
            ok = res.Ok,
            port = res.Port,
            error = res.Error
        }, ct).ConfigureAwait(false);

        RefreshCurrentStatus();
    }

    private void HandleMatches(JsonElement rowsEl)
    {
        var liveIds = new HashSet<int>();
        foreach (JsonElement row in rowsEl.EnumerateArray())
        {
            int id = GetInt(row, "id");
            if (id <= 0)
            {
                continue;
            }

            liveIds.Add(id);
            int ownerId = GetInt(row, "owner_id");
            int port = GetInt(row, "port");
            int pingPort = GetInt(row, "ping_port");
            string host = GetString(row, "host");

            _listedMatches[id] = new ListedMatch(id, ownerId, host, port, pingPort, GetString(row, "owner_name"));
            _rttByMatch.TryAdd(id, _rttByMatch.GetValueOrDefault(0, 5.0));

            // An address is used again for another match later, so the match is looked up at each ping.
            if (pingPort > 0)
            {
                _pingResponder.EnsureListening("127.0.0.1", pingPort, () => PingAt(m => m.PingPort == pingPort));
            }
            if (host.StartsWith("240.0.0.", StringComparison.Ordinal))
            {
                _pingResponder.EnsureListening(host, 8999, () => PingAt(m => m.Host == host));
            }

            if (ownerId == _userId || port <= 0)
            {
                continue;
            }

            var key = (id, 0);
            if (!_pipes.ContainsKey(key))
            {
                var pipe = new IceUdpPipe(
                    id,
                    0,
                    () => _turn,
                    SendIceSignalAsync,
                    () => _nodePings.StopAsync(id));
                try
                {
                    pipe.StartJoiner(port);
                    if (!_pipes.TryAdd(key, pipe))
                    {
                        pipe.Dispose();
                    }
                }
                catch
                {
                    pipe.Dispose();
                }
            }
        }

        foreach (var key in _pipes.Keys.ToArray())
        {
            if (!liveIds.Contains(key.MatchId) && _pipes.TryRemove(key, out IceUdpPipe? stale))
            {
                stale.Dispose();
            }
        }

        foreach (int id in _listedMatches.Keys.ToArray())
        {
            if (!liveIds.Contains(id))
            {
                _listedMatches.TryRemove(id, out _);
            }
        }

        _nodePings.Update(_listedMatches.Values.Where(static m => m.IsNode).Select(static m => (m.Id, m.OwnerName)));
    }

    /// <summary>What the in-game server list shows for the match at one address, or <see langword="null"/>.</summary>
    private double? PingAt(Func<ListedMatch, bool> isHere)
    {
        ListedMatch? match = _listedMatches.Values.FirstOrDefault(isHere);
        return match is null ? null
            : match.IsNode ? _nodePings.Get(match.OwnerName)
            : _rttByMatch.GetValueOrDefault(match.Id, 5.0);
    }

    private async Task HandleIceSignalAsync(string kind, JsonElement msg)
    {
        int matchId = GetInt(msg, "match");
        int peer = GetInt(msg, "peer");
        string sdp = GetString(msg, "sdp");

        _listedMatches.TryGetValue(matchId, out ListedMatch? listed);
        bool isOwner = _ownedMatches.ContainsKey(matchId) || (listed is not null && listed.OwnerId == _userId);

        if (isOwner)
        {
            var key = (matchId, peer);
            if (!_pipes.TryGetValue(key, out IceUdpPipe? pipe))
            {
                if (!_ownedMatches.TryGetValue(matchId, out IHostedMatch? hosted))
                {
                    return;
                }

                pipe = new IceUdpPipe(
                    matchId,
                    peer,
                    () => _turn,
                    SendIceSignalAsync);
                if (_pipes.TryAdd(key, pipe))
                {
                    await pipe.StartHostAsync(hosted.Port).ConfigureAwait(false);
                }
                else
                {
                    pipe.Dispose();
                    if (!_pipes.TryGetValue(key, out pipe))
                    {
                        return;
                    }
                }
            }

            pipe.HandleRemoteSignal(kind, sdp);
            return;
        }

        if (_nodePings.HandleSignal(matchId, kind, sdp))
        {
            return;
        }

        if (_pipes.TryGetValue((matchId, 0), out IceUdpPipe? joinerPipe))
        {
            // A node only answers. An answer without an offer belongs to a ping that ran out of time.
            if (!joinerPipe.HasAgent && kind == "ice" && listed is not { IsNode: true })
            {
                await joinerPipe.OpenAgentAsync().ConfigureAwait(false);
            }
            joinerPipe.HandleRemoteSignal(kind, sdp);
        }
    }

    private Task SendIceSignalAsync(string type, int matchId, int peerId, string? sdp)
    {
        object payload = sdp is null
            ? new { type, match = matchId, peer = peerId }
            : new { type, match = matchId, peer = peerId, sdp };
        return SendJsonAsync(payload, CancellationToken.None);
    }

    private void ScheduleAutoStopOnHostLeave(int matchId)
    {
        CancelAutoStopTimer(matchId);

        var cts = new CancellationTokenSource();
        _autoStopTimers[matchId] = cts;
        CancellationToken token = cts.Token;
        TimeSpan grace = AutoStopLeaveGrace > TimeSpan.Zero ? AutoStopLeaveGrace : TimeSpan.Zero;

        _ = Task.Run(async () =>
        {
            try
            {
                if (grace > TimeSpan.Zero)
                {
                    await Task.Delay(grace, token).ConfigureAwait(false);
                }

                if (token.IsCancellationRequested || !_autoStopOnLeave || !_ownedMatches.ContainsKey(matchId))
                {
                    return;
                }

                if (_hostedPlayers.TryGetValue(matchId, out var set))
                {
                    lock (set)
                    {
                        if (set.Contains(_userId))
                        {
                            return;
                        }
                    }
                }

                await SendJsonAsync(new { type = "stop", match = matchId }, CancellationToken.None).ConfigureAwait(false);
                await StopMatchInternalAsync(matchId, "host left").ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Host rejoined, toggle disabled, or match already stopped.
            }
            catch
            {
                // Best effort.
            }
        }, token);
    }

    private void CancelAutoStopTimer(int matchId)
    {
        if (_autoStopTimers.TryRemove(matchId, out CancellationTokenSource? cts))
        {
            try { cts.Cancel(); } catch { /* ignore */ }
            cts.Dispose();
        }
    }

    private void CancelAllAutoStopTimers()
    {
        foreach (int matchId in _autoStopTimers.Keys.ToArray())
        {
            CancelAutoStopTimer(matchId);
        }
    }

    private async Task StopMatchInternalAsync(int matchId, string reason)
    {
        CancelAutoStopTimer(matchId);

        if (_bridges.TryRemove(matchId, out LocalUdpBridge? bridge))
        {
            bridge.Dispose();
        }

        if (_ownedMatches.TryRemove(matchId, out IHostedMatch? match))
        {
            await match.StopAsync().ConfigureAwait(false);
            await match.DisposeAsync().ConfigureAwait(false);
        }

        _hostedPlayers.TryRemove(matchId, out _);
        _ticketCache?.ReleaseHolder($"match-{matchId}");

        foreach (var key in _pipes.Keys.Where(k => k.MatchId == matchId).ToArray())
        {
            if (_pipes.TryRemove(key, out IceUdpPipe? pipe))
            {
                pipe.Dispose();
            }
        }

        _log?.Invoke($"Match {matchId} stopped ({reason}).");
        RefreshCurrentStatus();
    }

    private async Task SendJsonAsync(object payload, CancellationToken ct)
    {
        ClientWebSocket? ws = _ws;
        if (ws is null || ws.State != WebSocketState.Open)
        {
            return;
        }

        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (ws.State == WebSocketState.Open)
            {
                await ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
            }
        }
        catch
        {
            // Ignore send errors during socket teardown.
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private void FailPendingTickets()
    {
        foreach (int req in _pendingTickets.Keys.ToArray())
        {
            if (_pendingTickets.TryRemove(req, out var tcs))
            {
                tcs.TrySetCanceled();
            }
        }
    }

    private void RefreshCurrentStatus()
    {
        IHostedMatch? active = _ownedMatches.Values.FirstOrDefault();
        if (active is not null)
        {
            int playerCount = 0;
            if (_hostedPlayers.TryGetValue(active.Config.MatchId, out var set))
            {
                lock (set)
                {
                    playerCount = set.Count;
                }
            }

            UpdateStatus(
                HelperConnectionState.Hosting,
                $"Hosting '{active.Config.Title}' ({playerCount}/{active.Config.MaxPlayers})");
            return;
        }

        string accountCopy;
        lock (_authLock)
        {
            accountCopy = _account;
        }

        if (_ws is { State: WebSocketState.Open } && _userId > 0)
        {
            string relayNote = !string.IsNullOrEmpty(_selectedRelayHost) && _selectedRelayRttMs is not null
                ? $" · relay {_selectedRelayHost} ({_selectedRelayRttMs.Value:0} ms)"
                : string.Empty;
            string accPart = accountCopy.Length > 0 ? $" ({accountCopy})" : string.Empty;
            UpdateStatus(HelperConnectionState.Connected, $"P2P helper ready{accPart}{relayNote}");
        }
    }

    private void UpdateStatus(HelperConnectionState state, string message)
    {
        IHostedMatch? hosted = _ownedMatches.Values.FirstOrDefault();
        int playerCount = 0;
        if (hosted is not null && _hostedPlayers.TryGetValue(hosted.Config.MatchId, out var set))
        {
            lock (set)
            {
                playerCount = set.Count;
            }
        }

        string accountCopy;
        lock (_authLock)
        {
            accountCopy = _account;
        }

        HelperStatusSnapshot next = new(
            State: state,
            UserId: _userId,
            Account: accountCopy,
            RelayHost: _selectedRelayHost,
            RelayRttMs: _selectedRelayRttMs,
            HostedMatchId: hosted?.Config.MatchId,
            HostedMatchTitle: hosted?.Config.Title ?? string.Empty,
            HostedPlayerCount: playerCount,
            HostedMaxPlayers: hosted?.Config.MaxPlayers ?? 0,
            Message: message);

        lock (_statusLock)
        {
            _status = next;
        }

        StatusChanged?.Invoke(next);
    }

    private static void ZeroAndClear(ref byte[]? secret)
    {
        if (secret is not null)
        {
            CryptographicOperations.ZeroMemory(secret);
            secret = null;
        }
    }

    private static string SanitizeStatusMessage(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(Math.Min(value.Length, 120));
        foreach (char ch in value.Trim())
        {
            if (char.IsControl(ch))
            {
                continue;
            }

            sb.Append(ch);
            if (sb.Length >= 120)
            {
                break;
            }
        }

        return sb.ToString();
    }

    private static HostMatchConfig ParseHostConfig(JsonElement el) => new()
    {
        MatchId = GetInt(el, "match"),
        Guid = GetString(el, "guid"),
        Url = GetString(el, "url"),
        Title = GetString(el, "title", "Player Match"),
        Map = GetString(el, "map"),
        GameClass = GetString(el, "game_class"),
        MapIndex = GetInt(el, "map_index"),
        GameIndex = GetInt(el, "game_index", 1),
        Maps = GetStringList(el, "maps"),
        Mods = GetStringList(el, "mods"),
        Modes = GetStringList(el, "modes"),
        RandomMap = GetBool(el, "random_map"),
        RandomMode = GetBool(el, "random_mode"),
        Bots = GetInt(el, "bots"),
        TimeLimit = GetInt(el, "time_limit"),
        GoalScore = GetInt(el, "goal_score"),
        Password = GetString(el, "password"),
        Playlist = GetString(el, "playlist"),
        MaxPlayers = GetInt(el, "max_players", 16),
        MaxSpectators = GetInt(el, "max_spectators"),
        Advertised = GetStringMap(el, "advertised"),
        Hidden = GetStringMap(el, "hidden"),
        ListenPort = GetInt(el, "listen_port"),
        BrowserHost = GetString(el, "browser_host")
    };

    private static RuleUpdateRequest ParseRuleUpdate(JsonElement el) => new()
    {
        Req = GetInt(el, "req"),
        MatchId = GetInt(el, "match"),
        Url = GetString(el, "url"),
        Advertised = GetStringMap(el, "advertised"),
        Hidden = GetStringMap(el, "hidden"),
        Maps = GetStringList(el, "maps"),
        Mods = GetStringList(el, "mods"),
        Modes = GetStringList(el, "modes"),
        RandomMap = GetBool(el, "random_map"),
        RandomMode = GetBool(el, "random_mode"),
        Restart = GetBool(el, "restart")
    };

    private static string GetString(JsonElement el, string prop, string fallback = "")
        => el.TryGetProperty(prop, out JsonElement v) && v.ValueKind == JsonValueKind.String
            ? (v.GetString() ?? fallback)
            : fallback;

    private static int GetInt(JsonElement el, string prop, int fallback = 0)
    {
        if (!el.TryGetProperty(prop, out JsonElement v))
        {
            return fallback;
        }
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n))
        {
            return n;
        }
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out int s))
        {
            return s;
        }
        return fallback;
    }

    private static bool GetBool(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out JsonElement v))
        {
            return false;
        }
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => v.TryGetInt32(out int n) && n != 0,
            JsonValueKind.String => string.Equals(v.GetString(), "true", StringComparison.OrdinalIgnoreCase) || v.GetString() == "1",
            _ => false
        };
    }

    private static List<string> GetStringList(JsonElement el, string prop)
    {
        var list = new List<string>();
        if (el.TryGetProperty(prop, out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in arr.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    string? s = item.GetString();
                    if (!string.IsNullOrWhiteSpace(s))
                    {
                        list.Add(s);
                    }
                }
            }
        }
        return list;
    }

    private static Dictionary<string, string> GetStringMap(JsonElement el, string prop)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (el.TryGetProperty(prop, out JsonElement obj) && obj.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty kv in obj.EnumerateObject())
            {
                map[kv.Name] = kv.Value.ValueKind == JsonValueKind.String
                    ? (kv.Value.GetString() ?? string.Empty)
                    : kv.Value.ToString();
            }
        }
        return map;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancelTurnRefresh();
        CancelAllAutoStopTimers();

        lock (_authLock)
        {
            ZeroAndClear(ref _pendingHelloToken);
            ZeroAndClear(ref _resumeToken);
            _account = string.Empty;
            _isAuthenticated = false;
        }

        _turn = null;

        if (_runCts is not null)
        {
            await _runCts.CancelAsync().ConfigureAwait(false);
        }

        if (_runTask is not null)
        {
            try { await _runTask.ConfigureAwait(false); } catch { /* ignore */ }
        }

        foreach (int matchId in _ownedMatches.Keys.ToArray())
        {
            await StopMatchInternalAsync(matchId, "launcher closing").ConfigureAwait(false);
        }

        foreach (var key in _pipes.Keys.ToArray())
        {
            if (_pipes.TryRemove(key, out IceUdpPipe? pipe))
            {
                pipe.Dispose();
            }
        }

        _pingResponder.Dispose();

        if (_shim is not null)
        {
            await _shim.DisposeAsync().ConfigureAwait(false);
            _shim = null;
        }

        _runCts?.Dispose();
        _sendLock.Dispose();
    }

    private sealed record ListedMatch(int Id, int OwnerId, string Host, int Port, int PingPort, string OwnerName)
    {
        /// <summary>A Community Node with NAT traversal, not a match that a player hosts.</summary>
        public bool IsNode => OwnerId == 0;
    }
}
