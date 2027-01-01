using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace BlrClientUpdate.P2P;

public sealed record TurnRelayCredentials(string Host, int Port, string Username, string Password, int LifetimeSeconds);

/// <summary>
/// Event-driven bidirectional bridge between one local UDP socket and one <see cref="JuiceAgent"/> ICE session.
/// Incoming ICE packets are forwarded directly inside <c>cb_recv</c> with zero polling delay.
/// </summary>
public sealed class IceUdpPipe : IDisposable
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(45);

    private readonly int _matchId;
    private readonly int _peerId;
    private readonly Func<TurnRelayCredentials?> _getTurn;
    private readonly Func<string, int, int, string?, Task> _sendIceSignal;
    private readonly Action<int, double>? _onRttMeasured;

    private readonly object _stateLock = new();
    private readonly object _bufferLock = new();
    private readonly List<string> _heldCandidates = [];
    private readonly Queue<byte[]> _preConnectBuffer = new();

    private Socket? _socket;
    private volatile IPEndPoint? _clientEndpoint;
    private volatile JuiceAgent? _agent;
    private bool _remoteSet;
    private bool _isHostMode;
    private int _rttProbed;
    private CancellationTokenSource? _cts;
    private volatile bool _disposed;

    public IceUdpPipe(
        int matchId,
        int peerId,
        Func<TurnRelayCredentials?> getTurn,
        Func<string, int, int, string?, Task> sendIceSignal,
        Action<int, double>? onRttMeasured = null)
    {
        _matchId = matchId;
        _peerId = peerId;
        _getTurn = getTurn;
        _sendIceSignal = sendIceSignal;
        _onRttMeasured = onRttMeasured;
    }

    public bool HasAgent => _agent is not null;

    /// <summary>
    /// Joiner mode: binds <c>127.0.0.1:&lt;listenPort&gt;</c> where the local game client sends UE3 packets
    /// after <c>dinput8.dll</c> rewrites <c>240.0.0.X</c>.
    /// </summary>
    public void StartJoiner(int listenPort)
    {
        _isHostMode = false;
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        _socket.Bind(new IPEndPoint(IPAddress.Loopback, listenPort));
        _cts = new CancellationTokenSource();
        _ = Task.Run(() => JoinerReceiveLoopAsync(_socket, _cts.Token));
    }

    /// <summary>
    /// Host mode: creates a connected localhost UDP socket to <c>127.0.0.1:&lt;gamePort&gt;</c> so each remote
    /// peer appears as a distinct UDP client to the headless server.
    /// </summary>
    public async Task StartHostAsync(int gamePort)
    {
        _isHostMode = true;
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        _socket.Connect(new IPEndPoint(IPAddress.Loopback, gamePort));
        _cts = new CancellationTokenSource();
        await OpenAgentAsync().ConfigureAwait(false);
        _ = Task.Run(() => HostReceiveLoopAsync(_socket, _cts.Token));
    }

    public async Task OpenAgentAsync()
    {
        JuiceAgent created;
        lock (_stateLock)
        {
            if (_disposed || _agent is not null)
            {
                return;
            }

            TurnRelayCredentials? turn = _getTurn();
            string stunHost = turn?.Host ?? string.Empty;
            int stunPort = turn?.Port ?? 0;

            created = new JuiceAgent(
                bindAddress: "0.0.0.0",
                stunHost: stunHost,
                stunPort: stunPort,
                onStateChanged: HandleJuiceStateChanged,
                onCandidate: sdp => _ = _sendIceSignal("candidate", _matchId, _peerId, sdp),
                onGatheringDone: () => _ = _sendIceSignal("ice_done", _matchId, _peerId, null),
                onReceived: HandleJuiceRecvDirect);

            if (turn is not null && !string.IsNullOrEmpty(turn.Username))
            {
                created.AddTurnServer(turn.Host, turn.Port, turn.Username, turn.Password);
            }

            _agent = created;
        }

        if (!_isHostMode)
        {
            _ = StartOverUnlessConnectedAsync(created);
        }

        created.Gather();
        string localSdp = created.GetLocalDescription();
        await _sendIceSignal("ice", _matchId, _peerId, localSdp).ConfigureAwait(false);
    }

    public void HandleRemoteSignal(string type, string? sdp)
    {
        lock (_stateLock)
        {
            if (_disposed || _agent is null)
            {
                return;
            }

            if (type == "ice" && !string.IsNullOrEmpty(sdp) && !_remoteSet)
            {
                _agent.SetRemoteDescription(sdp);
                _remoteSet = true;
                foreach (string held in _heldCandidates)
                {
                    _agent.AddRemoteCandidate(held);
                }
                _heldCandidates.Clear();
            }
            else if (type == "candidate" && !string.IsNullOrEmpty(sdp))
            {
                if (_remoteSet)
                {
                    _agent.AddRemoteCandidate(sdp);
                }
                else
                {
                    _heldCandidates.Add(sdp);
                }
            }
            else if (type == "ice_done" && _remoteSet)
            {
                _agent.SetRemoteGatheringDone();
            }
        }
    }

    /// <summary>
    /// Direct callback from libjuice's network thread: forwards immediately to the local UDP socket!
    /// </summary>
    private void HandleJuiceRecvDirect(byte[] payload)
    {
        Socket? sock = _socket;
        if (_disposed || sock is null || payload.Length == 0)
        {
            return;
        }

        try
        {
            if (_isHostMode)
            {
                sock.Send(payload, SocketFlags.None);
            }
            else
            {
                IPEndPoint? client = _clientEndpoint;
                if (client is not null)
                {
                    sock.SendTo(payload, SocketFlags.None, client);
                }
            }
        }
        catch
        {
            // Socket closed during teardown.
        }
    }

    private void HandleJuiceStateChanged(JuiceState state)
    {
        if (state == JuiceState.Failed && !_isHostMode && _agent is { } failed)
        {
            _ = Task.Run(() => StartOver(failed));
            return;
        }

        if (state is not (JuiceState.Connected or JuiceState.Completed))
        {
            return;
        }

        // Never acquire _stateLock or call juice_send() synchronously inside cb_state_changed:
        // libjuice invokes this callback on its poll thread while holding conn_lock(agent), so
        // acquiring _stateLock (taken by HandleRemoteSignal before conn_lock) causes an AB-BA
        // deadlock, and juice_send() on TURN relay candidates re-acquires conn_lock(agent).
        JuiceAgent? agent = _agent;
        if (agent is null || _disposed)
        {
            return;
        }

        byte[][] toFlush;
        lock (_bufferLock)
        {
            toFlush = _preConnectBuffer.ToArray();
            _preConnectBuffer.Clear();
        }

        if (toFlush.Length > 0)
        {
            _ = Task.Run(() =>
            {
                foreach (byte[] pkt in toFlush)
                {
                    if (_disposed)
                    {
                        break;
                    }
                    agent.Send(pkt);
                }
            });
        }

        if (Interlocked.Exchange(ref _rttProbed, 1) == 0 && _onRttMeasured is not null)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    (_, string remote) = agent.GetSelectedAddresses();
                    int colon = remote.LastIndexOf(':');
                    if (colon > 0 && int.TryParse(remote[(colon + 1)..], out int rPort))
                    {
                        string rHost = remote[..colon];
                        double? rtt = await StunClient.ProbeRttAsync(rHost, rPort, TimeSpan.FromMilliseconds(400))
                            .ConfigureAwait(false);
                        if (rtt is not null)
                        {
                            _onRttMeasured(_matchId, rtt.Value);
                        }
                    }
                }
                catch
                {
                    // Optional RTT measurement.
                }
            });
        }
    }

    /// <summary>An offer that nobody answers never fails by itself.</summary>
    private async Task StartOverUnlessConnectedAsync(JuiceAgent agent)
    {
        await Task.Delay(ConnectTimeout).ConfigureAwait(false);
        if (!agent.IsUp)
        {
            StartOver(agent);
        }
    }

    /// <summary>The next packet of the game client connects again. libjuice does not recover by itself.</summary>
    private void StartOver(JuiceAgent failed)
    {
        lock (_stateLock)
        {
            if (_disposed || _agent != failed)
            {
                return;
            }

            _agent = null;
            _remoteSet = false;
            _heldCandidates.Clear();
        }

        failed.Dispose();
    }

    private async Task JoinerReceiveLoopAsync(Socket sock, CancellationToken ct)
    {
        byte[] buf = new byte[4096];
        EndPoint remoteEp = new IPEndPoint(IPAddress.Any, 0);

        while (!ct.IsCancellationRequested)
        {
            SocketReceiveFromResult res;
            try
            {
                res = await sock.ReceiveFromAsync(buf, SocketFlags.None, remoteEp, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                continue;
            }

            if (res.ReceivedBytes <= 0)
            {
                continue;
            }

            _clientEndpoint = (IPEndPoint)res.RemoteEndPoint;
            byte[] packet = new byte[res.ReceivedBytes];
            Buffer.BlockCopy(buf, 0, packet, 0, res.ReceivedBytes);

            if (_agent is null)
            {
                try
                {
                    await OpenAgentAsync().ConfigureAwait(false);
                }
                catch
                {
                    continue;
                }
            }

            JuiceAgent? agent = _agent;
            if (agent is not null && agent.IsUp)
            {
                agent.Send(packet);
            }
            else
            {
                lock (_bufferLock)
                {
                    if (_preConnectBuffer.Count < 32)
                    {
                        _preConnectBuffer.Enqueue(packet);
                    }
                }
            }
        }
    }

    private async Task HostReceiveLoopAsync(Socket sock, CancellationToken ct)
    {
        byte[] buf = new byte[4096];
        while (!ct.IsCancellationRequested)
        {
            int received;
            try
            {
                received = await sock.ReceiveAsync(buf, SocketFlags.None, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                continue;
            }

            if (received <= 0)
            {
                continue;
            }

            JuiceAgent? agent = _agent;
            if (agent is not null && agent.IsUp)
            {
                byte[] packet = new byte[received];
                Buffer.BlockCopy(buf, 0, packet, 0, received);
                agent.Send(packet);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;

        try { _socket?.Close(); } catch { /* ignore */ }
        _socket?.Dispose();
        _socket = null;

        JuiceAgent? agent;
        lock (_stateLock)
        {
            agent = _agent;
            _agent = null;
        }
        agent?.Dispose();
    }
}

/// <summary>
/// Forwards localhost UDP datagrams from the browser's advertised sentinel port (<c>27000+slot</c>)
/// to the local headless server's game UDP port (<c>127.0.0.1:&lt;gamePort&gt;</c>).
/// </summary>
public sealed class LocalUdpBridge : IDisposable
{
    private readonly List<Socket> _sockets = [];
    private readonly CancellationTokenSource _cts = new();
    private volatile int _targetGamePort;
    private volatile IPEndPoint? _clientEndpoint;
    private bool _disposed;

    public LocalUdpBridge(int gamePort)
    {
        _targetGamePort = gamePort;
    }

    public int TargetGamePort
    {
        get => _targetGamePort;
        set => _targetGamePort = value;
    }

    public void Open(int listenPort, IEnumerable<string> hosts)
    {
        int bound = 0;
        foreach (string host in hosts.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!IPAddress.TryParse(host, out IPAddress? ip))
            {
                continue;
            }

            var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                sock.Bind(new IPEndPoint(ip, listenPort));
                _sockets.Add(sock);
                bound++;
                _ = Task.Run(() => ForwardLoopAsync(sock, _cts.Token));
            }
            catch (SocketException)
            {
                sock.Dispose();
            }
        }

        if (bound == 0)
        {
            throw new IOException($"Could not bind LocalUdpBridge on port {listenPort}.");
        }
    }

    private async Task ForwardLoopAsync(Socket sock, CancellationToken ct)
    {
        byte[] buf = new byte[4096];
        EndPoint remote = new IPEndPoint(IPAddress.Any, 0);

        while (!ct.IsCancellationRequested)
        {
            SocketReceiveFromResult res;
            try
            {
                res = await sock.ReceiveFromAsync(buf, SocketFlags.None, remote, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                continue;
            }

            if (res.ReceivedBytes <= 0)
            {
                continue;
            }

            var sender = (IPEndPoint)res.RemoteEndPoint;
            int gamePort = _targetGamePort;

            try
            {
                if (sender.Address.Equals(IPAddress.Loopback) && sender.Port == gamePort)
                {
                    IPEndPoint? client = _clientEndpoint;
                    if (client is not null)
                    {
                        await sock.SendToAsync(buf.AsMemory(0, res.ReceivedBytes), SocketFlags.None, client, ct)
                            .ConfigureAwait(false);
                    }
                }
                else
                {
                    _clientEndpoint = sender;
                    await sock.SendToAsync(
                        buf.AsMemory(0, res.ReceivedBytes),
                        SocketFlags.None,
                        new IPEndPoint(IPAddress.Loopback, gamePort),
                        ct).ConfigureAwait(false);
                }
            }
            catch
            {
                // Ignore transient send errors.
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cts.Cancel();
        foreach (Socket sock in _sockets)
        {
            try { sock.Close(); } catch { /* ignore */ }
            sock.Dispose();
        }
        _sockets.Clear();
        _cts.Dispose();
    }
}

/// <summary>
/// Answers BLR v1.40 Server Browser UDP pings (PWAPI message type 0 and type 8) on <c>127.0.0.1:(19000+octet)</c>
/// with an optional delay matching measured peer/relay RTT.
/// </summary>
public sealed class PingResponder : IDisposable
{
    private const string AvailabilityReply = "T:3:0:0";
    private const string BrowserReply = "T";

    private readonly ConcurrentDictionary<(string Host, int Port), Socket> _sockets = new();
    private readonly CancellationTokenSource _cts = new();
    private bool _disposed;

    public static byte[]? BuildReplyFor(byte[] datagram)
    {
        var buf = new List<byte>(datagram);
        List<PwMessage> messages = PwWireCodec.DecodeAll(buf);
        if (messages.Any(static m => m.Type == PwMessageType.QueryServerAvailability))
        {
            return PwWireCodec.Encode(PwMessageType.QueryServerAvailability, AvailabilityReply);
        }

        if (messages.Any(static m => m.Type == PwMessageType.Hello))
        {
            return PwWireCodec.Encode(PwMessageType.Hello, BrowserReply);
        }

        return null;
    }

    public bool EnsureListening(string host, int port, Func<double> getDelayMs)
    {
        if (_disposed || port is <= 0 or > 65535 || !IPAddress.TryParse(host, out IPAddress? ip))
        {
            return false;
        }

        var key = (host, port);
        if (_sockets.ContainsKey(key))
        {
            return true;
        }

        var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            sock.Bind(new IPEndPoint(ip, port));
        }
        catch (SocketException)
        {
            sock.Dispose();
            return false;
        }

        if (!_sockets.TryAdd(key, sock))
        {
            sock.Dispose();
            return true;
        }

        _ = Task.Run(() => ServeLoopAsync(sock, getDelayMs, _cts.Token));
        return true;
    }

    private static async Task ServeLoopAsync(Socket sock, Func<double> getDelayMs, CancellationToken ct)
    {
        byte[] buf = new byte[2048];
        EndPoint remote = new IPEndPoint(IPAddress.Any, 0);

        while (!ct.IsCancellationRequested)
        {
            SocketReceiveFromResult res;
            try
            {
                res = await sock.ReceiveFromAsync(buf, SocketFlags.None, remote, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                continue;
            }

            if (res.ReceivedBytes <= 0)
            {
                continue;
            }

            byte[] packet = new byte[res.ReceivedBytes];
            Buffer.BlockCopy(buf, 0, packet, 0, res.ReceivedBytes);
            byte[]? reply = BuildReplyFor(packet);
            if (reply is null)
            {
                continue;
            }

            EndPoint target = res.RemoteEndPoint;
            _ = Task.Run(async () =>
            {
                try
                {
                    double delayMs = Math.Clamp(getDelayMs(), 0.0, 1500.0);
                    if (delayMs >= 1.0)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(delayMs), ct).ConfigureAwait(false);
                    }
                    await sock.SendToAsync(reply, SocketFlags.None, target, ct).ConfigureAwait(false);
                }
                catch
                {
                    // Ignore cancellation/closed socket.
                }
            }, ct);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cts.Cancel();
        foreach (Socket sock in _sockets.Values)
        {
            try { sock.Close(); } catch { /* ignore */ }
            sock.Dispose();
        }
        _sockets.Clear();
        _cts.Dispose();
    }
}
