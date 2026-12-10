using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace BlrClientUpdate.P2P;

public sealed record JoinTicket(byte[] Profile, byte[] Inventory, DateTime ExpiresUtc);

/// <summary>
/// Per-user join ticket cache fed by Main Server <c>/helper</c> <c>ticket</c>/<c>join_ticket</c> messages.
/// </summary>
public sealed class JoinTicketCache
{
    private readonly Func<int, CancellationToken, Task<JoinTicket?>> _requestTicket;
    private readonly TimeSpan _ttl;
    private readonly ConcurrentDictionary<int, JoinTicket> _tickets = new();
    private readonly ConcurrentDictionary<int, Task<JoinTicket?>> _inflight = new();
    private readonly ConcurrentDictionary<int, ConcurrentDictionary<string, byte>> _holders = new();

    public JoinTicketCache(Func<int, CancellationToken, Task<JoinTicket?>> requestTicket, TimeSpan? ttl = null)
    {
        _requestTicket = requestTicket;
        _ttl = ttl ?? TimeSpan.FromSeconds(300);
    }

    public void Hold(int userId, string holder)
    {
        var set = _holders.GetOrAdd(userId, static _ => new ConcurrentDictionary<string, byte>(StringComparer.Ordinal));
        set[holder] = 1;
    }

    public void Release(int userId, string holder)
    {
        if (_holders.TryGetValue(userId, out var set))
        {
            set.TryRemove(holder, out _);
            if (set.IsEmpty)
            {
                _holders.TryRemove(userId, out _);
            }
        }

        if (!_holders.ContainsKey(userId))
        {
            _tickets.TryRemove(userId, out _);
        }
    }

    public void ReleaseHolder(string holder)
    {
        foreach (int uid in _holders.Keys.ToArray())
        {
            Release(uid, holder);
        }
    }

    public JoinTicket Put(int userId, byte[] profile, byte[] inventory)
    {
        var ticket = new JoinTicket(profile, inventory, DateTime.UtcNow + _ttl);
        _tickets[userId] = ticket;
        return ticket;
    }

    public Task<JoinTicket?> GetAsync(int userId, CancellationToken cancellationToken = default)
    {
        PurgeExpired();
        if (_tickets.TryGetValue(userId, out JoinTicket? existing))
        {
            return Task.FromResult<JoinTicket?>(existing);
        }

        return _inflight.GetOrAdd(userId, id => FetchAsync(id, cancellationToken));
    }

    private async Task<JoinTicket?> FetchAsync(int userId, CancellationToken cancellationToken)
    {
        try
        {
            JoinTicket? ticket = await _requestTicket(userId, cancellationToken).ConfigureAwait(false);
            if (ticket is not null)
            {
                _tickets[userId] = ticket;
            }
            return ticket;
        }
        finally
        {
            _inflight.TryRemove(userId, out _);
        }
    }

    private void PurgeExpired()
    {
        DateTime now = DateTime.UtcNow;
        foreach ((int uid, JoinTicket ticket) in _tickets)
        {
            if (ticket.ExpiresUtc < now && !_holders.ContainsKey(uid))
            {
                _tickets.TryRemove(uid, out _);
            }
        }
    }
}

/// <summary>
/// Pure C# local PWAPI shim serving Auth (:9000), Item (:9001), Super (:9002), and Social (:9003)
/// for the local headless <c>BLR.exe</c>. Binds <c>127.0.0.2</c> (falling back through <c>127.0.0.10</c>)
/// so it never collides with a local Main Server on <c>127.0.0.1</c>.
/// </summary>
public sealed class LocalShimServer : IAsyncDisposable
{
    public static IReadOnlyDictionary<string, int> DefaultRoles { get; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
    {
        ["auth"] = 9000,
        ["item"] = 9001,
        ["super"] = 9002,
        ["social"] = 9003
    };

    private static readonly string[] DefaultLoopbackCandidates =
        Enumerable.Range(2, 9).Select(static i => $"127.0.0.{i}").ToArray();

    private readonly JoinTicketCache _tickets;
    private readonly int _serverUserId;
    private readonly IReadOnlyDictionary<string, int> _roles;
    private readonly string[] _candidateHosts;
    private readonly Action<string>? _log;
    private readonly List<TcpListener> _listeners = [];
    private readonly List<Task> _acceptTasks = [];
    private CancellationTokenSource? _cts;

    public LocalShimServer(
        JoinTicketCache tickets,
        int serverUserId = 1004,
        IReadOnlyDictionary<string, int>? roles = null,
        IEnumerable<string>? candidateHosts = null,
        Action<string>? log = null)
    {
        _tickets = tickets;
        _serverUserId = serverUserId;
        _roles = roles ?? DefaultRoles;
        _candidateHosts = candidateHosts?.ToArray() ?? DefaultLoopbackCandidates;
        _log = log;
    }

    public string BoundHost { get; private set; } = string.Empty;

    public bool IsRunning => _listeners.Count > 0;

    public void Start()
    {
        if (IsRunning)
        {
            return;
        }

        Exception? lastError = null;
        foreach (string candidate in _candidateHosts)
        {
            IPAddress ip = IPAddress.Parse(candidate);
            var started = new List<(string Role, TcpListener Listener)>();
            try
            {
                foreach ((string role, int port) in _roles)
                {
                    var listener = new TcpListener(ip, port);
                    listener.Start();
                    started.Add((role, listener));
                }

                BoundHost = candidate;
                _cts = new CancellationTokenSource();
                foreach ((string role, TcpListener listener) in started)
                {
                    _listeners.Add(listener);
                    _acceptTasks.Add(Task.Run(() => AcceptLoopAsync(role, listener, _cts.Token)));
                }
                _log?.Invoke($"LocalShimServer listening on {BoundHost} ({string.Join(", ", _roles.Select(static kv => $"{kv.Key}:{kv.Value}"))})");
                return;
            }
            catch (SocketException ex)
            {
                lastError = ex;
                foreach ((_, TcpListener l) in started)
                {
                    try { l.Stop(); } catch { /* ignore */ }
                }
            }
        }

        throw new IOException(
            $"LocalShimServer could not bind ports {string.Join('/', _roles.Values)} on any loopback candidate ({string.Join(", ", _candidateHosts)}).",
            lastError);
    }

    private async Task AcceptLoopAsync(string role, TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                continue;
            }

            _ = Task.Run(() => HandleClientAsync(role, client, ct), ct);
        }
    }

    private async Task HandleClientAsync(string role, TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            await using NetworkStream stream = client.GetStream();
            var buffer = new List<byte>(4096);
            byte[] chunk = new byte[4096];
            bool handshaken = false;
            var queued = new List<PwMessage>();

            try
            {
                while (!ct.IsCancellationRequested)
                {
                    int read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        break;
                    }

                    for (int i = 0; i < read; i++)
                    {
                        buffer.Add(chunk[i]);
                    }

                    foreach (PwMessage msg in PwWireCodec.DecodeAll(buffer))
                    {
                        if (msg.Type == PwMessageType.Hello)
                        {
                            handshaken = true;
                            byte[] ack = PwWireCodec.Encode(PwMessageType.Hello, "T");
                            await stream.WriteAsync(ack, ct).ConfigureAwait(false);
                            foreach (PwMessage q in queued)
                            {
                                await DispatchAsync(role, q, stream, ct).ConfigureAwait(false);
                            }
                            queued.Clear();
                        }
                        else if (!handshaken)
                        {
                            queued.Add(msg);
                        }
                        else
                        {
                            await DispatchAsync(role, msg, stream, ct).ConfigureAwait(false);
                        }
                    }

                    await stream.FlushAsync(ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // Normal shutdown.
            }
            catch (IOException)
            {
                // Client disconnected.
            }
            catch (SocketException)
            {
                // Client reset.
            }
        }
    }

    private async Task DispatchAsync(string role, PwMessage message, NetworkStream stream, CancellationToken ct)
    {
        if (message.Type == PwMessageType.Heartbeat)
        {
            return;
        }

        if (message.Type == PwMessageType.Login)
        {
            string reply = role.Equals("auth", StringComparison.OrdinalIgnoreCase)
                ? $"T:0:1:{_serverUserId}:1:"
                : "T";
            _log?.Invoke($"LocalShimServer [{role}] Login accepted");
            await stream.WriteAsync(PwWireCodec.Encode(PwMessageType.Login, reply), ct).ConfigureAwait(false);
            return;
        }

        if (role.Equals("item", StringComparison.OrdinalIgnoreCase) &&
            (message.Type == PwMessageType.QueryBasicProfile || message.Type == PwMessageType.QueryInventory))
        {
            string[] fields = message.Fields;
            int userId = fields.Length > 0 && int.TryParse(fields[0], out int parsed) ? parsed : 0;
            JoinTicket? ticket = userId > 0
                ? await _tickets.GetAsync(userId, ct).ConfigureAwait(false)
                : null;

            string queryName = message.Type == PwMessageType.QueryBasicProfile
                ? "QueryBasicProfile"
                : "QueryInventory";
            _log?.Invoke($"LocalShimServer [item] {queryName} user_id={userId}: {(ticket is not null ? "hit" : "miss")}");

            byte[] response = ticket is null
                ? PwWireCodec.Encode(message.Type, $"F:{userId}")
                : message.Type == PwMessageType.QueryBasicProfile
                    ? PwWireCodec.Encode(message.Type, ticket.Profile)
                    : PwWireCodec.Encode(message.Type, ticket.Inventory);

            await stream.WriteAsync(response, ct).ConfigureAwait(false);
        }
    }

    public async Task StopAsync()
    {
        if (_cts is not null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
        }

        foreach (TcpListener listener in _listeners)
        {
            try { listener.Stop(); } catch { /* ignore */ }
        }
        _listeners.Clear();

        if (_acceptTasks.Count > 0)
        {
            try { await Task.WhenAll(_acceptTasks).ConfigureAwait(false); } catch { /* ignore */ }
            _acceptTasks.Clear();
        }

        _cts?.Dispose();
        _cts = null;
        BoundHost = string.Empty;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
    }
}
