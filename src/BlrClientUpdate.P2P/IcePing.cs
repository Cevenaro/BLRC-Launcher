using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace BlrClientUpdate.P2P;

/// <summary>
/// Measures the ping to a game server that players reach through NAT traversal. Nothing behind such a router answers a
/// normal ping, and libjuice does not tell how long a check took. So this makes the same offer as a player who joins,
/// and times the node's answers to its own ICE checks (RFC 8445, STUN with the passwords of both descriptions). It never
/// sends anything to the game server.
/// </summary>
internal sealed class IcePing : IDisposable
{
    private const int MaxCandidates = 20;
    private const int Samples = 4;
    private const string IceAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan AnswerLimit = TimeSpan.FromSeconds(2);

    private readonly TurnRelayCredentials? _stun;
    private readonly Func<string, string?, Task> _signal;
    private readonly string _ufrag = RandomNumberGenerator.GetString(IceAlphabet, 4);
    private readonly string _password = RandomNumberGenerator.GetString(IceAlphabet, 22);
    private readonly byte[] _tieBreaker = RandomNumberGenerator.GetBytes(8);

    private readonly object _gate = new();
    private readonly Dictionary<string, (long Sent, IPEndPoint To)> _requests = [];
    private readonly HashSet<IPEndPoint> _remotes = [];
    private readonly List<double> _samples = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _answered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<IPEndPoint> _mapped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _sampled = new(0);

    private Socket? _socket;
    private string? _stunRequest;
    private string _remoteUfrag = string.Empty;
    private byte[] _remotePassword = [];
    private IPEndPoint? _way;
    private volatile bool _offered;

    /// <param name="stun">Tells this PC its own public address. Only the local network is tried without it.</param>
    /// <param name="signal">Sends "ice", "candidate" or "ice_done" to the node, through Main Server.</param>
    public IcePing(TurnRelayCredentials? stun, Func<string, string?, Task> signal)
    {
        _stun = stun;
        _signal = signal;
    }

    /// <returns>Milliseconds there and back, or <see langword="null"/> when there is no direct way.</returns>
    public async Task<double?> MeasureAsync()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Any, 0));
        _socket = socket;
        _stop.CancelAfter(Limit);
        CancellationToken ct = _stop.Token;
        Task receiving = Task.Run(() => ReceiveAsync(socket, ct), CancellationToken.None);
        try
        {
            _offered = true;
            await _signal("ice", $"a=ice-ufrag:{_ufrag}\r\na=ice-pwd:{_password}\r\na=ice-options:ice2 trickle\r\n").ConfigureAwait(false);
            _ = OfferCandidatesAsync(((IPEndPoint)socket.LocalEndPoint!).Port, ct);

            // The node's router lets these in once the node has sent its own checks the other way.
            while (Way is null)
            {
                foreach (IPEndPoint remote in Remotes())
                {
                    SendCheck(remote);
                }

                await _sampled.WaitAsync(CheckInterval, ct).ConfigureAwait(false);
            }

            while (Count() < Samples)
            {
                SendCheck(Way!);
                await _sampled.WaitAsync(AnswerLimit, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Out of time, or the player joins. What was measured so far is still right.
        }
        finally
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            await receiving.ConfigureAwait(false);
        }

        lock (_gate)
        {
            return _samples.Count > 0 ? _samples.Min() : null;
        }
    }

    /// <summary>
    /// For a player who joins now. Waits for the node's answer, so that it is not taken for the answer to the real offer.
    /// </summary>
    public async Task StopAsync()
    {
        try
        {
            await _stop.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        if (_offered)
        {
            await Task.WhenAny(_answered.Task, Task.Delay(AnswerLimit)).ConfigureAwait(false);
        }
    }

    public void HandleSignal(string kind, string sdp)
    {
        foreach (string line in sdp.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (ParseCandidate(line) is { } candidate)
            {
                AddRemote(candidate);
            }
            else if (kind == "ice" && line.StartsWith("a=ice-ufrag:", StringComparison.Ordinal))
            {
                lock (_gate)
                {
                    _remoteUfrag = line[12..];
                }
            }
            else if (kind == "ice" && line.StartsWith("a=ice-pwd:", StringComparison.Ordinal))
            {
                lock (_gate)
                {
                    _remotePassword = Encoding.ASCII.GetBytes(line[10..]);
                }
            }
        }

        if (kind == "ice")
        {
            _answered.TrySetResult();
        }
    }

    public void Dispose() => _stop.Dispose();

    /// <summary><c>a=candidate:1 1 UDP 2114977791 192.168.1.2 49284 typ host</c></summary>
    internal static IPEndPoint? ParseCandidate(string line)
    {
        string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 8 && parts[0].StartsWith("a=candidate:", StringComparison.Ordinal) &&
               parts[2].Equals("UDP", StringComparison.OrdinalIgnoreCase) &&
               IPAddress.TryParse(parts[4], out IPAddress? ip) && ip.AddressFamily == AddressFamily.InterNetwork &&
               ushort.TryParse(parts[5], out ushort port) && port > 0
            ? new IPEndPoint(ip, port)
            : null;
    }

    private IPEndPoint? Way
    {
        get
        {
            lock (_gate)
            {
                return _way;
            }
        }
    }

    private int Count()
    {
        lock (_gate)
        {
            return _samples.Count;
        }
    }

    private IPEndPoint[] Remotes()
    {
        lock (_gate)
        {
            return _remotePassword.Length == 0 ? [] : [.. _remotes];
        }
    }

    private void AddRemote(IPEndPoint remote)
    {
        lock (_gate)
        {
            if (_remotes.Count < MaxCandidates)
            {
                _remotes.Add(remote);
            }
        }
    }

    private async Task OfferCandidatesAsync(int port, CancellationToken ct)
    {
        try
        {
            int number = 0;
            foreach (IPAddress local in LocalAddresses())
            {
                number++;
                await _signal("candidate", $"a=candidate:{number} 1 UDP {2114977791 - number} {local} {port} typ host").ConfigureAwait(false);
            }

            if (_stun is not null && await PublicAddressAsync(_stun, ct).ConfigureAwait(false) is { } mapped)
            {
                await _signal(
                    "candidate",
                    $"a=candidate:{number + 1} 1 UDP 1678769919 {mapped.Address} {mapped.Port} typ srflx raddr 0.0.0.0 rport 0").ConfigureAwait(false);
            }

            await _signal("ice_done", null).ConfigureAwait(false);
        }
        catch
        {
            // Cancelled, or Main Server is gone: nothing gets measured.
        }
    }

    private static IEnumerable<IPAddress> LocalAddresses() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(static n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .SelectMany(static n => n.GetIPProperties().UnicastAddresses)
        .Select(static a => a.Address)
        .Where(static a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))
        .Distinct()
        .Take(8);

    private async Task<IPEndPoint?> PublicAddressAsync(TurnRelayCredentials stun, CancellationToken ct)
    {
        IPAddress? server = (await Dns.GetHostAddressesAsync(stun.Host, AddressFamily.InterNetwork, ct).ConfigureAwait(false)).FirstOrDefault();
        if (server is null)
        {
            return null;
        }

        byte[] request = StunClient.BuildBindingRequest();
        lock (_gate)
        {
            _stunRequest = TransactionOf(request);
        }

        for (int attempt = 0; attempt < 4 && !_mapped.Task.IsCompleted; attempt++)
        {
            Send(request, new IPEndPoint(server, stun.Port));
            await Task.WhenAny(_mapped.Task, Task.Delay(500, ct)).ConfigureAwait(false);
        }

        return _mapped.Task.IsCompletedSuccessfully ? await _mapped.Task.ConfigureAwait(false) : null;
    }

    private void SendCheck(IPEndPoint remote)
    {
        byte[] request;
        lock (_gate)
        {
            request = IceStun.BuildCheck($"{_remoteUfrag}:{_ufrag}", _remotePassword, _tieBreaker);
            _requests[TransactionOf(request)] = (Stopwatch.GetTimestamp(), remote);
        }

        Send(request, remote);
    }

    private void Send(byte[] packet, IPEndPoint to)
    {
        try
        {
            _socket?.SendTo(packet, SocketFlags.None, to);
        }
        catch (SocketException)
        {
            // No route to this address. Another one may work.
        }
        catch (ObjectDisposedException)
        {
            // Measured already.
        }
    }

    private async Task ReceiveAsync(Socket socket, CancellationToken ct)
    {
        byte[] buffer = new byte[2048];
        while (!ct.IsCancellationRequested)
        {
            SocketReceiveFromResult result;
            try
            {
                result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), ct).ConfigureAwait(false);
            }
            catch (SocketException)
            {
                continue;       // Windows reports an address that refused an earlier packet here.
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }

            HandlePacket(buffer.AsSpan(0, result.ReceivedBytes), (IPEndPoint)result.RemoteEndPoint, Stopwatch.GetTimestamp());
        }
    }

    private void HandlePacket(ReadOnlySpan<byte> packet, IPEndPoint from, long now)
    {
        if (!IceStun.IsStun(packet))
        {
            return;
        }

        ushort type = BinaryPrimitives.ReadUInt16BigEndian(packet);
        if (type == StunClient.BindingRequestType)
        {
            // The node's own check. Its router may use another port for this PC than the one the node knows about.
            if (IceStun.IsSignedWith(packet, Encoding.ASCII.GetBytes(_password)))
            {
                AddRemote(from);
            }

            return;
        }

        if (type != StunClient.BindingSuccessResponseType)
        {
            return;
        }

        string transaction = TransactionOf(packet);
        lock (_gate)
        {
            if (transaction == _stunRequest)
            {
                if (StunClient.ReadMappedEndpoint(packet) is { } mapped)
                {
                    _mapped.TrySetResult(mapped);
                }

                return;
            }

            if (_requests.Remove(transaction, out (long Sent, IPEndPoint To) request) && IceStun.IsSignedWith(packet, _remotePassword))
            {
                _way ??= request.To;
                if (request.To.Equals(_way))
                {
                    _samples.Add(Stopwatch.GetElapsedTime(request.Sent, now).TotalMilliseconds);
                    _sampled.Release();
                }
            }
        }
    }

    private static string TransactionOf(ReadOnlySpan<byte> packet) => Convert.ToHexString(packet.Slice(8, 12));
}

/// <summary>The STUN messages of an ICE check: signed with a password (RFC 8489, MESSAGE-INTEGRITY and FINGERPRINT).</summary>
internal static class IceStun
{
    private const ushort Username = 0x0006, MessageIntegrity = 0x0008, Priority = 0x0024, Fingerprint = 0x8028, IceControlling = 0x802A;

    public static byte[] BuildCheck(string username, byte[] password, byte[] tieBreaker)
    {
        var packet = new List<byte>(StunClient.BuildBindingRequest());
        Add(packet, Username, Encoding.ASCII.GetBytes(username));
        Add(packet, Priority, [0x6E, 0x00, 0x01, 0xFF]);
        Add(packet, IceControlling, tieBreaker);
        SetLength(packet, 24);
        Add(packet, MessageIntegrity, HMACSHA1.HashData(password, packet.ToArray()));
        SetLength(packet, 8);
        byte[] crc = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crc, Crc32([.. packet]) ^ 0x5354554E);
        Add(packet, Fingerprint, crc);
        return [.. packet];
    }

    public static bool IsStun(ReadOnlySpan<byte> packet) =>
        packet.Length >= 20 && BinaryPrimitives.ReadUInt32BigEndian(packet[4..]) == StunClient.MagicCookie &&
        BinaryPrimitives.ReadUInt16BigEndian(packet[2..]) == packet.Length - 20;

    public static bool IsSignedWith(ReadOnlySpan<byte> packet, byte[] password)
    {
        for (int offset = 20; offset + 4 <= packet.Length;)
        {
            ushort type = BinaryPrimitives.ReadUInt16BigEndian(packet[offset..]);
            int length = BinaryPrimitives.ReadUInt16BigEndian(packet[(offset + 2)..]);
            if (type == MessageIntegrity)
            {
                if (length != 20 || offset + 24 > packet.Length)
                {
                    return false;
                }

                // Signed as if the signature were the last thing in the message.
                byte[] signed = packet[..offset].ToArray();
                BinaryPrimitives.WriteUInt16BigEndian(signed.AsSpan(2), (ushort)(offset + 24 - 20));
                return CryptographicOperations.FixedTimeEquals(HMACSHA1.HashData(password, signed), packet.Slice(offset + 4, 20));
            }

            offset += 4 + ((length + 3) & ~3);
        }

        return false;
    }

    private static void Add(List<byte> packet, ushort type, byte[] value)
    {
        packet.AddRange([(byte)(type >> 8), (byte)type, (byte)(value.Length >> 8), (byte)value.Length]);
        packet.AddRange(value);
        while (packet.Count % 4 != 0)
        {
            packet.Add(0);
        }
    }

    /// <summary>The length in the header counts the attribute that is added next.</summary>
    private static void SetLength(List<byte> packet, int next)
    {
        int length = packet.Count - 20 + next;
        packet[2] = (byte)(length >> 8);
        packet[3] = (byte)length;
    }

    internal static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte value in data)
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
            }
        }

        return ~crc;
    }
}
