using System.Collections.Concurrent;
using System.Diagnostics;

namespace BlrClientUpdate.P2P;

/// <summary>
/// The pings to the Community Nodes that use NAT traversal, for the in-game server list. All game servers of a node are on
/// the same PC, so one of them is measured for all. Main Server keeps the names of nodes unique.
/// </summary>
internal sealed class NodePings
{
    private static readonly TimeSpan KeepFor = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(1);

    private readonly Func<TurnRelayCredentials?> _getStun;
    private readonly Func<string, int, int, string?, Task> _signal;
    private readonly Func<int, bool> _inUse;
    private readonly ConcurrentDictionary<string, Node> _nodes = new();
    private readonly ConcurrentDictionary<int, IcePing> _running = new();

    /// <param name="inUse">The player joins or plays on this game server. It must not get a second offer.</param>
    public NodePings(Func<TurnRelayCredentials?> getStun, Func<string, int, int, string?, Task> signal, Func<int, bool> inUse)
    {
        _getStun = getStun;
        _signal = signal;
        _inUse = inUse;
    }

    /// <summary>Measures new nodes right away, so that the ping is there when the player opens the server list.</summary>
    public void Update(IEnumerable<(int MatchId, string Node)> servers)
    {
        Dictionary<string, int[]> listed = servers.GroupBy(static s => s.Node).ToDictionary(static g => g.Key, static g => g.Select(static s => s.MatchId).ToArray());
        foreach (string gone in _nodes.Keys.Where(n => !listed.ContainsKey(n)).ToArray())
        {
            _nodes.TryRemove(gone, out _);
        }

        foreach ((string name, int[] matchIds) in listed)
        {
            Node node = _nodes.GetOrAdd(name, static _ => new Node());
            node.MatchIds = matchIds;
            MeasureIfDue(node);
        }
    }

    /// <summary>The ping in milliseconds, or <see langword="null"/> while it is not known.</summary>
    public double? Get(string name)
    {
        if (!_nodes.TryGetValue(name, out Node? node))
        {
            return null;
        }

        MeasureIfDue(node);
        return node.Ping;
    }

    /// <returns><see langword="true"/> when the message belongs to a ping and not to a player who joins.</returns>
    public bool HandleSignal(int matchId, string kind, string sdp)
    {
        if (!_running.TryGetValue(matchId, out IcePing? ping))
        {
            return false;
        }

        ping.HandleSignal(kind, sdp);
        return true;
    }

    /// <summary>Call this before the offer of a player who joins.</summary>
    public async Task StopAsync(int matchId)
    {
        if (_running.TryGetValue(matchId, out IcePing? ping))
        {
            await ping.StopAsync().ConfigureAwait(false);
            _running.TryRemove(new KeyValuePair<int, IcePing>(matchId, ping));
        }
    }

    private void MeasureIfDue(Node node)
    {
        lock (node)
        {
            if (node.Measuring || (node.Measured != 0 && Stopwatch.GetElapsedTime(node.Measured) < (node.Ping is null ? RetryAfter : KeepFor)))
            {
                return;
            }

            node.Measuring = true;
        }

        _ = Task.Run(() => MeasureAsync(node));
    }

    private async Task MeasureAsync(Node node)
    {
        try
        {
            foreach (int matchId in node.MatchIds)
            {
                using var ping = new IcePing(_getStun(), (kind, sdp) => _signal(kind, matchId, 0, sdp));
                if (!_running.TryAdd(matchId, ping))
                {
                    continue;
                }

                try
                {
                    // After TryAdd: a player who joins from here on waits in StopAsync.
                    if (!_inUse(matchId))
                    {
                        node.Ping = await ping.MeasureAsync().ConfigureAwait(false) ?? node.Ping;
                        return;
                    }
                }
                finally
                {
                    await ping.StopAsync().ConfigureAwait(false);
                    _running.TryRemove(new KeyValuePair<int, IcePing>(matchId, ping));
                }
            }
        }
        catch
        {
            // No network, or Main Server is gone. The next ping of the game tries again.
        }
        finally
        {
            lock (node)
            {
                node.Measuring = false;
                node.Measured = Stopwatch.GetTimestamp();
            }
        }
    }

    private sealed class Node
    {
        private double _ping = -1;

        public volatile int[] MatchIds = [];
        public bool Measuring;
        public long Measured;

        public double? Ping
        {
            get => Volatile.Read(ref _ping) is >= 0 and var ping ? ping : null;
            set => Volatile.Write(ref _ping, value ?? -1);
        }
    }
}
