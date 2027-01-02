using System.Buffers.Binary;
using System.ComponentModel;
using System.IO;
using System.IO.Compression;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BlrClientUpdate.Launcher;
using BlrClientUpdate.P2P;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Xunit;

namespace BlrClientUpdate.Tests;

public sealed class P2pTests : IDisposable
{
    private static string? GetOptionalRealDepotExePath()
    {
        string? liveDir = Environment.GetEnvironmentVariable("BLR_TEST_STOCK_LIVE");
        return string.IsNullOrWhiteSpace(liveDir)
            ? null
            : Path.Combine(liveDir, "Binaries", "Win32", "BLR.exe");
    }

    private readonly string _tempDir;

    public P2pTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"blr-p2p-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Theory]
    [InlineData(0, "T", "3c3cfa13866bf767eb483e3e")]
    [InlineData(1, "T:0:1:1004:1:", "3c3ce2e937616cec4b9a8eee0fc1ffbbc22e512a96eb3e3e")]
    [InlineData(8, "T:3:0:0", "3c3cd383d8e2780c052a47dd972e3e3e")]
    [InlineData(96, "42", "3c3c0b3d1079162f9baa3e3e")]
    [InlineData(6, "42:T", "3c3c894d1badc955cea73e3e")]
    [InlineData(0, "", "3c3cbb096b7336808af43e3e")]
    public void PwWireCodec_MatchesPythonBlrNodeVectorsByteForByte(byte msgType, string body, string expectedHex)
    {
        byte[] encoded = PwWireCodec.Encode(msgType, body);
        Assert.Equal(expectedHex, Convert.ToHexString(encoded).ToLowerInvariant());

        var buf = new List<byte>(encoded);
        List<PwMessage> decoded = PwWireCodec.DecodeAll(buf);
        PwMessage single = Assert.Single(decoded);
        Assert.Equal(msgType, single.Type);
        Assert.Empty(buf);

        if (body.Length > 0)
        {
            Assert.Equal(body, single.Text);
        }
        else
        {
            Assert.Equal([0x01], single.Body);
        }
    }

    [Fact]
    public void PwWireCodec_HandlesFragmentedStreamGarbageAndZxZlibDecompression()
    {
        byte[] rawPayload = Encoding.UTF8.GetBytes("T:1001:PlayerOne:9999:ClanTag");
        using var compMs = new MemoryStream();
        compMs.Write([(byte)'Z', (byte)'X']);
        byte[] lenBytes = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(lenBytes, rawPayload.Length);
        compMs.Write(lenBytes);
        using (var zlib = new ZLibStream(compMs, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(rawPayload);
        }

        byte[] frame1 = PwWireCodec.Encode(PwMessageType.Hello, "T");
        byte[] frame2 = PwWireCodec.Encode(PwMessageType.QueryBasicProfile, compMs.ToArray());

        var stream = new List<byte>();
        stream.AddRange([0x00, 0xFF, 0x3C]); // stray prefix garbage
        stream.AddRange(frame1);
        stream.AddRange(frame2.AsSpan(0, 6).ToArray());

        List<PwMessage> firstPass = PwWireCodec.DecodeAll(stream);
        PwMessage m1 = Assert.Single(firstPass);
        Assert.Equal(PwMessageType.Hello, m1.Type);
        Assert.Equal("T", m1.Text);
        Assert.NotEmpty(stream);

        stream.AddRange(frame2.AsSpan(6).ToArray());
        List<PwMessage> secondPass = PwWireCodec.DecodeAll(stream);
        PwMessage m2 = Assert.Single(secondPass);
        Assert.Equal(PwMessageType.QueryBasicProfile, m2.Type);
        Assert.Equal("T:1001:PlayerOne:9999:ClanTag", m2.Text);
        Assert.Empty(stream);
    }

    [Fact]
    public void PingResponder_RepliesToAvailabilityAndBrowserPing()
    {
        byte[] availReq = PwWireCodec.Encode(PwMessageType.QueryServerAvailability, "0");
        byte[]? availReply = PingResponder.BuildReplyFor(availReq);
        Assert.NotNull(availReply);
        PwMessage availMsg = Assert.Single(PwWireCodec.DecodeAll(new List<byte>(availReply!)));
        Assert.Equal(PwMessageType.QueryServerAvailability, availMsg.Type);
        Assert.Equal("T:3:0:0", availMsg.Text);

        byte[] pingReq = PwWireCodec.Encode(PwMessageType.Hello, [1, 2, 3, 4]);
        byte[]? pingReply = PingResponder.BuildReplyFor(pingReq);
        Assert.NotNull(pingReply);
        PwMessage pingMsg = Assert.Single(PwWireCodec.DecodeAll(new List<byte>(pingReply!)));
        Assert.Equal(PwMessageType.Hello, pingMsg.Type);
        Assert.Equal("T", pingMsg.Text);

        Assert.Null(PingResponder.BuildReplyFor([0xDE, 0xAD, 0xBE, 0xEF]));
    }

    [Fact]
    public async Task LocalShimServer_BindsLoopbackFallback_AndServesAuthAndItemTickets()
    {
        // Choose ephemeral test ports so we never clash with anything running on 9000-9003.
        int basePort = FindFreeTcpBlock();
        var roles = new Dictionary<string, int>
        {
            ["auth"] = basePort,
            ["item"] = basePort + 1,
            ["super"] = basePort + 2,
            ["social"] = basePort + 3
        };

        // Occupy 127.0.0.2:basePort so LocalShimServer must fall back to 127.0.0.3!
        var blocker = new TcpListener(IPAddress.Parse("127.0.0.2"), basePort);
        blocker.Start();
        try
        {
            var tickets = new JoinTicketCache((uid, _) =>
            {
                if (uid == 77)
                {
                    return Task.FromResult<JoinTicket?>(new JoinTicket(
                        Encoding.UTF8.GetBytes("T:77:Agent77"),
                        Encoding.UTF8.GetBytes("T:77:INV"),
                        DateTime.UtcNow.AddMinutes(5)));
                }
                return Task.FromResult<JoinTicket?>(null);
            });

            var logs = new List<string>();
            await using var shim = new LocalShimServer(
                tickets,
                serverUserId: 1004,
                roles: roles,
                log: msg => { lock (logs) logs.Add(msg); });
            shim.Start();
            Assert.Equal("127.0.0.3", shim.BoundHost);

            // 1. Auth Hello + Login (use a sentinel secret in payload to verify it is never logged)
            const string sentinelSecret = "SecretShimCredential_987654321";
            using (var auth = new TcpClient())
            {
                await auth.ConnectAsync(shim.BoundHost, roles["auth"]);
                await using NetworkStream s = auth.GetStream();
                await s.WriteAsync(PwWireCodec.Encode(PwMessageType.Hello, "T"));
                await s.WriteAsync(PwWireCodec.Encode(PwMessageType.Login, $"gameserver:{sentinelSecret}"));
                List<PwMessage> replies = await ReadPwMessagesAsync(s, expectedCount: 2);
                Assert.Equal(PwMessageType.Hello, replies[0].Type);
                Assert.Equal("T", replies[0].Text);
                Assert.Equal(PwMessageType.Login, replies[1].Type);
                Assert.Equal("T:0:1:1004:1:", replies[1].Text);
            }

            // 2. Item Hello + Login + QueryBasicProfile + QueryInventory
            using (var item = new TcpClient())
            {
                await item.ConnectAsync(shim.BoundHost, roles["item"]);
                await using NetworkStream s = item.GetStream();
                await s.WriteAsync(PwWireCodec.Encode(PwMessageType.Hello, "T"));
                await s.WriteAsync(PwWireCodec.Encode(PwMessageType.Login, $"gameserver:{sentinelSecret}"));
                await s.WriteAsync(PwWireCodec.Encode(PwMessageType.QueryBasicProfile, "77"));
                await s.WriteAsync(PwWireCodec.Encode(PwMessageType.QueryInventory, "77:T"));
                await s.WriteAsync(PwWireCodec.Encode(PwMessageType.QueryBasicProfile, "999"));
                List<PwMessage> replies = await ReadPwMessagesAsync(s, expectedCount: 5);
                Assert.Equal("T", replies[1].Text);
                Assert.Equal("T:77:Agent77", replies[2].Text);
                Assert.Equal("T:77:INV", replies[3].Text);
                Assert.Equal("F:999", replies[4].Text);
            }

            string[] snapshot;
            lock (logs)
            {
                snapshot = logs.ToArray();
            }

            Assert.Contains(snapshot, static m => m.Contains("127.0.0.3", StringComparison.Ordinal));
            Assert.Contains(snapshot, static m => m.Contains("[auth]", StringComparison.Ordinal) && m.Contains("Login", StringComparison.Ordinal));
            Assert.Contains(snapshot, static m => m.Contains("[item]", StringComparison.Ordinal) && m.Contains("Login", StringComparison.Ordinal));
            Assert.Contains(snapshot, static m => m.Contains("QueryBasicProfile", StringComparison.Ordinal) && m.Contains("user_id=77", StringComparison.Ordinal) && m.Contains("hit", StringComparison.Ordinal));
            Assert.Contains(snapshot, static m => m.Contains("QueryInventory", StringComparison.Ordinal) && m.Contains("user_id=77", StringComparison.Ordinal) && m.Contains("hit", StringComparison.Ordinal));
            Assert.Contains(snapshot, static m => m.Contains("QueryBasicProfile", StringComparison.Ordinal) && m.Contains("user_id=999", StringComparison.Ordinal) && m.Contains("miss", StringComparison.Ordinal));
            foreach (string entry in snapshot)
            {
                Assert.DoesNotContain(sentinelSecret, entry, StringComparison.Ordinal);
                Assert.DoesNotContain("Agent77", entry, StringComparison.Ordinal);
                Assert.DoesNotContain("T:77:INV", entry, StringComparison.Ordinal);
            }
        }
        finally
        {
            blocker.Stop();
        }
    }

    [Fact]
    public async Task JuiceInterop_VerifiesStructSizes_ResolvesSideBySideDll_AndTransfersDatagramOverLoopbackIce()
    {
        Assert.Equal(96, Marshal.SizeOf<JuiceConfig>());
        Assert.Equal(32, Marshal.SizeOf<JuiceTurn>());

        string actualPath = JuiceInterop.ResolveLibraryPath();
        Assert.True(File.Exists(actualPath));

        string hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(actualPath))).ToLowerInvariant();
        Assert.Equal(JuiceInterop.ExpectedJuiceDllSha256, hash);

        // Tampered side-by-side DLL must be rejected before NativeLibrary.Load.
        string tamperedDir = Path.Combine(_tempDir, "tampered-juice");
        Directory.CreateDirectory(tamperedDir);
        File.WriteAllBytes(Path.Combine(tamperedDir, "juice.dll"), [0x4D, 0x5A, 0x00, 0x00]);
        Assert.Throws<InvalidDataException>(() => JuiceInterop.ResolveLibraryPath(tamperedDir));

        var connectedA = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connectedB = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var receivedOnB = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);

        JuiceAgent? agentA = null;
        JuiceAgent? agentB = null;

        try
        {
            agentA = new JuiceAgent(
                bindAddress: "127.0.0.1",
                onStateChanged: st =>
                {
                    if (st is JuiceState.Connected or JuiceState.Completed) connectedA.TrySetResult(true);
                },
                onCandidate: sdp => agentB?.AddRemoteCandidate(sdp),
                onGatheringDone: () => agentB?.SetRemoteGatheringDone());

            agentB = new JuiceAgent(
                bindAddress: "127.0.0.1",
                onStateChanged: st =>
                {
                    if (st is JuiceState.Connected or JuiceState.Completed) connectedB.TrySetResult(true);
                },
                onCandidate: sdp => agentA?.AddRemoteCandidate(sdp),
                onGatheringDone: () => agentA?.SetRemoteGatheringDone(),
                onReceived: data => receivedOnB.TrySetResult(data));

            string sdpA = agentA.GetLocalDescription();
            string sdpB = agentB.GetLocalDescription();
            Assert.Contains("a=ice-ufrag:", sdpA);
            Assert.Contains("a=ice-ufrag:", sdpB);

            agentA.SetRemoteDescription(sdpB);
            agentB.SetRemoteDescription(sdpA);

            agentA.Gather();
            agentB.Gather();

            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await Task.WhenAll(connectedA.Task, connectedB.Task).WaitAsync(timeoutCts.Token);

            byte[] probePayload = Encoding.UTF8.GetBytes("BLR-ICE-DIRECT-CB-RECV");
            Assert.True(agentA.Send(probePayload));

            byte[] got = await receivedOnB.Task.WaitAsync(timeoutCts.Token);
            Assert.Equal(probePayload, got);
        }
        finally
        {
            agentA?.Dispose();
            agentB?.Dispose();
        }
    }

    [Fact]
    public async Task IceUdpPipe_PreConnectBufferAndConcurrentSignaling_RoundTripsAndDisposesWithoutDeadlock()
    {
        using var gameServerSock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        gameServerSock.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        int gamePort = ((IPEndPoint)gameServerSock.LocalEndPoint!).Port;

        int joinerListenPort;
        using (var tmp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
        {
            tmp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            joinerListenPort = ((IPEndPoint)tmp.LocalEndPoint!).Port;
        }

        IceUdpPipe? hostPipe = null;
        IceUdpPipe? joinerPipe = null;
        var hostReady = new SemaphoreSlim(1, 1);

        joinerPipe = new IceUdpPipe(
            matchId: 77,
            peerId: 0,
            getTurn: () => null,
            sendIceSignal: (kind, _, _, sdp) =>
            {
                _ = Task.Run(async () =>
                {
                    await hostReady.WaitAsync();
                    try
                    {
                        if (hostPipe is null)
                        {
                            hostPipe = new IceUdpPipe(
                                matchId: 77,
                                peerId: 2,
                                getTurn: () => null,
                                sendIceSignal: (hk, _, _, hsdp) =>
                                {
                                    _ = Task.Run(() => joinerPipe?.HandleRemoteSignal(hk, hsdp));
                                    return Task.CompletedTask;
                                });
                            await hostPipe.StartHostAsync(gamePort);
                        }
                        hostPipe.HandleRemoteSignal(kind, sdp);
                    }
                    finally
                    {
                        hostReady.Release();
                    }
                });
                return Task.CompletedTask;
            });

        try
        {
            joinerPipe.StartJoiner(joinerListenPort);

            using var clientSock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            clientSock.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            clientSock.ReceiveTimeout = 5000;
            gameServerSock.ReceiveTimeout = 5000;

            byte[] ping = Encoding.UTF8.GetBytes("BLR-ICE-PIPE-PING");
            byte[] pong = Encoding.UTF8.GetBytes("BLR-ICE-PIPE-PONG");

            DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            EndPoint remoteHostPeer = new IPEndPoint(IPAddress.Any, 0);
            byte[] srvBuf = new byte[256];
            int srvLen = 0;
            while (DateTime.UtcNow < deadline && srvLen == 0)
            {
                clientSock.SendTo(ping, new IPEndPoint(IPAddress.Loopback, joinerListenPort));
                if (gameServerSock.Poll(100_000, SelectMode.SelectRead))
                {
                    srvLen = gameServerSock.ReceiveFrom(srvBuf, ref remoteHostPeer);
                }
            }

            Assert.Equal(ping.Length, srvLen);
            Assert.Equal(ping, srvBuf[..srvLen]);

            // The host side can come up just after the joiner side, and drops answers until then, like any lost UDP packet.
            byte[] cliBuf = new byte[256];
            EndPoint remoteJoiner = new IPEndPoint(IPAddress.Any, 0);
            int cliLen = 0;
            deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTime.UtcNow < deadline && cliLen == 0)
            {
                gameServerSock.SendTo(pong, remoteHostPeer);
                if (clientSock.Poll(100_000, SelectMode.SelectRead))
                {
                    cliLen = clientSock.ReceiveFrom(cliBuf, ref remoteJoiner);
                }
            }

            Assert.Equal(pong, cliBuf[..cliLen]);
        }
        finally
        {
            var disposeTask = Task.Run(() =>
            {
                joinerPipe.Dispose();
                hostPipe?.Dispose();
            });
            await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task NodePings_ShowTheWayToTheNodeAndNeverTouchTheGame()
    {
        // A slow line in front of the node: 150 ms each way.
        using var line = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
        int linePort = ((IPEndPoint)line.Client.LocalEndPoint!).Port;
        var nodeAddress = new TaskCompletionSource<IPEndPoint>(TaskCreationOptions.RunContinuationsAsynchronously);
        IPEndPoint? launcher = null;
        _ = Task.Run(async () =>
        {
            IPEndPoint node = await nodeAddress.Task;
            while (true)
            {
                UdpReceiveResult packet = await line.ReceiveAsync();
                bool fromNode = packet.RemoteEndPoint.Port == node.Port;
                launcher = fromNode ? launcher : packet.RemoteEndPoint;
                if ((fromNode ? launcher : node) is { } to)
                {
                    _ = Task.Delay(150).ContinueWith(_ => line.SendAsync(packet.Buffer, packet.Buffer.Length, to), TaskScheduler.Default);
                }
            }
        });

        NodePings? pings = null;
        bool inUse = false;
        int offers = 0, gamePackets = 0;
        using var agent = new JuiceAgent(
            onCandidate: sdp =>
            {
                IPEndPoint node = IcePing.ParseCandidate(sdp)!;
                nodeAddress.TrySetResult(node);
                pings!.HandleSignal(7, "candidate", $"a=candidate:1 1 UDP 2114977791 {node.Address} {linePort} typ host");
            },
            onReceived: _ => Interlocked.Increment(ref gamePackets));
        pings = new NodePings(
            () => null,
            (kind, match, peer, sdp) =>
            {
                Assert.Equal(7, match);
                if (kind == "ice")
                {
                    Interlocked.Increment(ref offers);
                    _ = Task.Run(() =>
                    {
                        agent.SetRemoteDescription(sdp!);
                        pings!.HandleSignal(7, "ice", agent.GetLocalDescription());
                        agent.Gather();
                    });
                }
                return Task.CompletedTask;      // the node does not learn the direct way, past the slow line
            },
            _ => Volatile.Read(ref inUse));

        Assert.Null(pings.Get("node"));
        Assert.False(pings.HandleSignal(7, "ice", "a=ice-ufrag:nobody"));

        Volatile.Write(ref inUse, true);
        pings.Update([(7, "a player is on it")]);
        await Task.Delay(300);
        Assert.Equal(0, Volatile.Read(ref offers));
        Volatile.Write(ref inUse, false);

        pings.Update([(7, "node"), (8, "node")]);
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (pings.Get("node") is null && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        Assert.InRange(pings.Get("node") ?? 0, 290, 600);
        Assert.Equal(1, offers);
        Assert.Equal(0, gamePackets);

        pings.Update([]);
        Assert.Null(pings.Get("node"));
    }

    [Fact]
    public async Task PingResponder_StaysSilentWhileThePingIsNotKnown()
    {
        int port;
        using (var free = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
        {
            port = ((IPEndPoint)free.Client.LocalEndPoint!).Port;
        }

        double? ping = null;
        using var responder = new PingResponder();
        Assert.True(responder.EnsureListening("127.0.0.1", port, () => ping));
        using var game = new UdpClient();
        game.Connect("127.0.0.1", port);
        byte[] request = PwWireCodec.Encode(PwMessageType.Hello, [1, 2, 3, 4]);
        Task<UdpReceiveResult> answer = game.ReceiveAsync();

        await game.SendAsync(request, request.Length);
        await Assert.ThrowsAsync<TimeoutException>(() => answer.WaitAsync(TimeSpan.FromMilliseconds(300)));

        ping = 20;
        await game.SendAsync(request, request.Length);
        Assert.Equal(PwWireCodec.Encode(PwMessageType.Hello, "T"), (await answer.WaitAsync(TimeSpan.FromSeconds(5))).Buffer);
    }

    [Fact]
    public async Task StunClient_ProbeRttAsync_RoundTripsValidStunBindingResponse()
    {
        using var responder = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)responder.Client.LocalEndPoint!).Port;

        Task serverTask = Task.Run(async () =>
        {
            UdpReceiveResult req = await responder.ReceiveAsync();
            Assert.Equal(20, req.Buffer.Length);
            Assert.Equal(0x00, req.Buffer[0]);
            Assert.Equal(0x01, req.Buffer[1]);

            byte[] resp = new byte[20];
            BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(0, 2), StunClient.BindingSuccessResponseType);
            BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(2, 2), 0);
            BinaryPrimitives.WriteUInt32BigEndian(resp.AsSpan(4, 4), StunClient.MagicCookie);
            Buffer.BlockCopy(req.Buffer, 8, resp, 8, 12);
            await responder.SendAsync(resp, resp.Length, req.RemoteEndPoint);
        });

        double? rtt = await StunClient.ProbeRttAsync("127.0.0.1", port, TimeSpan.FromSeconds(2));
        await serverTask;
        Assert.NotNull(rtt);
        Assert.InRange(rtt!.Value, 0.0, 2000.0);
    }

    [Fact]
    public async Task LoginPipeServer_ValidHelperTokenAndLogoutRoundTrips_ReturnOkAck()
    {
        string pipeName = LoginPipeServer.GenerateRandomPipeName();
        Assert.StartsWith("blr-p2p-", pipeName, StringComparison.Ordinal);
        Assert.Equal(40, pipeName.Length);

        var receivedTokens = new List<HelperTokenMessage>();
        var firstTcs = new TaskCompletionSource<HelperTokenMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondTcs = new TaskCompletionSource<HelperTokenMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var logoutTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new LoginPipeServer(pipeName);
        server.TokenReceived += tok =>
        {
            lock (receivedTokens)
            {
                receivedTokens.Add(tok);
                if (receivedTokens.Count == 1) firstTcs.TrySetResult(tok);
                else if (receivedTokens.Count == 2) secondTcs.TrySetResult(tok);
            }
        };
        server.LogoutReceived += () => logoutTcs.TrySetResult(true);
        server.Start();
        server.SetExpectedClient(Environment.ProcessId, Environment.ProcessPath!);

        string ack1 = await SendPipeMessageAndReadAckAsync(
            pipeName,
            "{\"type\":\"helper_token\",\"token\":\"TokenOne_0123456789abcdef-_\",\"user_id\":42,\"ttl\":90,\"account\":\"pilot1\"}\n");
        Assert.Equal("{\"ok\":true}", ack1);

        HelperTokenMessage t1 = await firstTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("TokenOne_0123456789abcdef-_", t1.Token);
        Assert.Equal(42, t1.UserId);
        Assert.Equal(90, t1.TtlSeconds);
        Assert.Equal("pilot1", t1.Account);

        // Second login (user switched accounts)
        string ack2 = await SendPipeMessageAndReadAckAsync(
            pipeName,
            "{\"type\":\"helper_token\",\"token\":\"TokenTwo_fedcba9876543210-_\",\"user_id\":99,\"ttl\":120,\"account\":\"pilot2\"}\n");
        Assert.Equal("{\"ok\":true}", ack2);

        HelperTokenMessage t2 = await secondTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("TokenTwo_fedcba9876543210-_", t2.Token);
        Assert.Equal(99, t2.UserId);
        Assert.Equal(120, t2.TtlSeconds);
        Assert.Equal("pilot2", t2.Account);

        // Explicit logout round-trip
        string ackLogout = await SendPipeMessageAndReadAckAsync(pipeName, "{\"type\":\"logout\"}\n");
        Assert.Equal("{\"ok\":true}", ackLogout);
        Assert.True(await logoutTcs.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task LoginPipeServer_RejectsPipeSquattingWithFirstPipeInstance()
    {
        string pipeName = LoginPipeServer.GenerateRandomPipeName();

        // 1. Second LoginPipeServer attempting to bind the same pipe name MUST fail immediately.
        await using var first = new LoginPipeServer(pipeName);
        first.Start();

        await using var second = new LoginPipeServer(pipeName);
        Assert.Throws<Win32Exception>(() => second.Start());

        // 2. Pre-existing squatter pipe created by another actor MUST also cause Start() to fail.
        string squattedName = LoginPipeServer.GenerateRandomPipeName();
        await using var squatter = new NamedPipeServerStream(
            squattedName,
            PipeDirection.InOut,
            maxNumberOfServerInstances: 2,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);

        await using var victim = new LoginPipeServer(squattedName);
        Assert.Throws<Win32Exception>(() => victim.Start());
    }

    [Fact]
    public async Task LoginPipeServer_RejectsUnconfiguredClient_WrongPid_AndWrongExecutablePath()
    {
        string pipeName = LoginPipeServer.GenerateRandomPipeName();
        var rejections = new Queue<string>();
        TaskCompletionSource<string>? nextReject = null;
        int tokensReceived = 0;

        await using var server = new LoginPipeServer(pipeName);
        server.TokenReceived += _ => Interlocked.Increment(ref tokensReceived);
        server.ConnectionRejected += reason =>
        {
            lock (rejections)
            {
                if (nextReject is not null && !nextReject.Task.IsCompleted)
                {
                    nextReject.TrySetResult(reason);
                }
                else
                {
                    rejections.Enqueue(reason);
                }
            }
        };
        server.Start();

        async Task<string> WaitNextRejectionAsync()
        {
            Task<string> waitTask;
            lock (rejections)
            {
                if (rejections.Count > 0)
                {
                    return rejections.Dequeue();
                }

                nextReject = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                waitTask = nextReject.Task;
            }

            return await waitTask.WaitAsync(TimeSpan.FromSeconds(5));
        }

        const string validPayload =
            "{\"type\":\"helper_token\",\"token\":\"ValidToken_0123456789abcdef\",\"user_id\":42,\"ttl\":90,\"account\":\"pilot1\"}\n";

        // 1. Before SetExpectedClient -> rejected immediately
        Task<string> r1Task = WaitNextRejectionAsync();
        await TryConnectAndSendExpectingDropAsync(pipeName, validPayload);
        Assert.Equal("expected_client_not_set", await r1Task);
        Assert.Equal(0, Volatile.Read(ref tokensReceived));

        // 2. Wrong PID -> rejected immediately
        server.SetExpectedClient(Environment.ProcessId + 12345, Environment.ProcessPath!);
        Task<string> r2Task = WaitNextRejectionAsync();
        await TryConnectAndSendExpectingDropAsync(pipeName, validPayload);
        Assert.Equal("client_pid_mismatch", await r2Task);
        Assert.Equal(0, Volatile.Read(ref tokensReceived));

        // 3. Matching PID, wrong executable path -> rejected immediately via QueryFullProcessImageNameW
        server.SetExpectedClient(Environment.ProcessId, @"C:\Windows\System32\notepad.exe");
        Task<string> r3Task = WaitNextRejectionAsync();
        await TryConnectAndSendExpectingDropAsync(pipeName, validPayload);
        Assert.Equal("client_image_mismatch", await r3Task);
        Assert.Equal(0, Volatile.Read(ref tokensReceived));

        // 4. Matching PID + exact executable path -> accepted!
        var okTcs = new TaskCompletionSource<HelperTokenMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.TokenReceived += tok => okTcs.TrySetResult(tok);
        server.SetExpectedClient(Environment.ProcessId, Environment.ProcessPath!);

        string ack = await SendPipeMessageAndReadAckAsync(pipeName, validPayload);
        Assert.Equal("{\"ok\":true}", ack);
        HelperTokenMessage accepted = await okTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(42, accepted.UserId);
    }

    [Fact]
    public async Task LoginPipeServer_RejectsMalformedJson_OversizedPayload_AndPlaintextPasswordPayload()
    {
        string pipeName = LoginPipeServer.GenerateRandomPipeName();
        int tokensReceived = 0;
        int logoutsReceived = 0;

        await using var server = new LoginPipeServer(pipeName);
        server.TokenReceived += _ => Interlocked.Increment(ref tokensReceived);
        server.LogoutReceived += () => Interlocked.Increment(ref logoutsReceived);
        server.Start();
        server.SetExpectedClient(Environment.ProcessId, Environment.ProcessPath!);

        // 1. Malformed JSON
        Assert.Equal("{\"ok\":false}", await SendPipeMessageAndReadAckAsync(pipeName, "{not valid json\n"));

        // 2. Oversized (>2048 B) payload
        string oversized = "{\"type\":\"helper_token\",\"token\":\"" + new string('A', 2500) + "\",\"user_id\":1,\"ttl\":90,\"account\":\"a\"}\n";
        Assert.Equal("{\"ok\":false}", await SendPipeMessageAndReadAckAsync(pipeName, oversized));

        // 3. Plaintext password payload (legacy format AND hybrid injection)
        Assert.Equal("{\"ok\":false}", await SendPipeMessageAndReadAckAsync(pipeName, "{\"account\":\"pilot1\",\"password\":\"secret1\"}\n"));
        Assert.Equal(
            "{\"ok\":false}",
            await SendPipeMessageAndReadAckAsync(
                pipeName,
                "{\"type\":\"helper_token\",\"token\":\"ValidToken_0123456789abcdef\",\"user_id\":42,\"ttl\":90,\"account\":\"pilot1\",\"password\":\"secret\"}\n"));

        // 4. Invalid token chars / length, out-of-range user_id / ttl, extra logout fields
        Assert.Equal(
            "{\"ok\":false}",
            await SendPipeMessageAndReadAckAsync(
                pipeName,
                "{\"type\":\"helper_token\",\"token\":\"short\",\"user_id\":42,\"ttl\":90,\"account\":\"pilot1\"}\n"));
        Assert.Equal(
            "{\"ok\":false}",
            await SendPipeMessageAndReadAckAsync(
                pipeName,
                "{\"type\":\"helper_token\",\"token\":\"Bad$Token!With*Symbols12345\",\"user_id\":42,\"ttl\":90,\"account\":\"pilot1\"}\n"));
        Assert.Equal(
            "{\"ok\":false}",
            await SendPipeMessageAndReadAckAsync(
                pipeName,
                "{\"type\":\"helper_token\",\"token\":\"ValidToken_0123456789abcdef\",\"user_id\":0,\"ttl\":90,\"account\":\"pilot1\"}\n"));
        Assert.Equal(
            "{\"ok\":false}",
            await SendPipeMessageAndReadAckAsync(
                pipeName,
                "{\"type\":\"helper_token\",\"token\":\"ValidToken_0123456789abcdef\",\"user_id\":42,\"ttl\":9999,\"account\":\"pilot1\"}\n"));
        Assert.Equal(
            "{\"ok\":false}",
            await SendPipeMessageAndReadAckAsync(pipeName, "{\"type\":\"logout\",\"extra\":1}\n"));

        Assert.Equal(0, Volatile.Read(ref tokensReceived));
        Assert.Equal(0, Volatile.Read(ref logoutsReceived));

        // 5. Server remains healthy and still accepts a valid message afterwards
        var validTcs = new TaskCompletionSource<HelperTokenMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.TokenReceived += tok => validTcs.TrySetResult(tok);
        string okAck = await SendPipeMessageAndReadAckAsync(
            pipeName,
            "{\"type\":\"helper_token\",\"token\":\"RecoveredToken_0123456789ab\",\"user_id\":7,\"ttl\":60,\"account\":\"pilot7\"}\n");
        Assert.Equal("{\"ok\":true}", okAck);
        Assert.Equal(7, (await validTcs.Task.WaitAsync(TimeSpan.FromSeconds(5))).UserId);
    }

    [Fact]
    public async Task LoginPipeServer_EnforcesReadTimeout_WhenAuthorizedClientStallsWithoutWriting()
    {
        string pipeName = LoginPipeServer.GenerateRandomPipeName();
        var timedOutTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new LoginPipeServer(pipeName, processImagePathResolver: null, readTimeoutMs: 150);
        server.ConnectionRejected += reason => timedOutTcs.TrySetResult(reason);
        server.Start();
        server.SetExpectedClient(Environment.ProcessId, Environment.ProcessPath!);

        // Connect as authorized PID+path, then stall without sending a single byte.
        await using (var stalledClient = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
        {
            await stalledClient.ConnectAsync(5000);
            string reason = await timedOutTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal("read_timeout", reason);
        }

        // Subsequent normal message must still succeed cleanly.
        var logoutTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.LogoutReceived += () => logoutTcs.TrySetResult(true);
        string ack = await SendPipeMessageAndReadAckAsync(pipeName, "{\"type\":\"logout\"}\n");
        Assert.Equal("{\"ok\":true}", ack);
        Assert.True(await logoutTcs.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void GameLauncher_BuildLaunchArguments_IncludesHelperPipeOnlyWithProxyDll_AndNeverContainsCredentials()
    {
        string randomPipe = LoginPipeServer.GenerateRandomPipeName();
        Assert.StartsWith("blr-p2p-", randomPipe, StringComparison.Ordinal);

        string withProxy = GameLauncher.BuildLaunchArguments(
            hasProxyDll: true,
            serverTarget: "au-main.blr-au.com",
            serverName: "US / AU",
            userArgs: "-windowed ?user=attacker?password=leaked",
            helperPipeName: randomPipe);
        Assert.Equal(
            $"-windowed -Region=0 -serverurl=au-main.blr-au.com -servername=\"US / AU\" -helperpipe={randomPipe}",
            withProxy);
        Assert.DoesNotContain("?user=", withProxy, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("?password=", withProxy, StringComparison.OrdinalIgnoreCase);

        string withoutProxy = GameLauncher.BuildLaunchArguments(
            hasProxyDll: false,
            serverTarget: "127.0.0.1",
            serverName: "(LOCAL)",
            userArgs: "-windowed ?user=u?password=p",
            helperPipeName: randomPipe);
        Assert.Equal("-windowed", withoutProxy);
        Assert.DoesNotContain("?user=", withoutProxy, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("?password=", withoutProxy, StringComparison.OrdinalIgnoreCase);

        string alreadySpecified = GameLauncher.BuildLaunchArguments(
            hasProxyDll: true,
            serverTarget: "127.0.0.1",
            serverName: "(LOCAL)",
            userArgs: "-windowed -helperpipe=custompipe",
            helperPipeName: randomPipe);
        Assert.DoesNotContain(randomPipe, alreadySpecified);
        Assert.Contains("-helperpipe=custompipe", alreadySpecified);
    }

    [Fact]
    public void BlrEnginePatcher_VerifiesPatchTableAgainstStockExe_AndRuleRestartClassification()
    {
        // Job object creation must work on this x64 Windows host.
        Assert.NotEqual(IntPtr.Zero, Win32Process.EnsureKillOnCloseJob());

        // Tick cave builds clean x86 machine code.
        byte[] cave = BlrEnginePatcher.BuildTickCave(0x20000000);
        Assert.True(cave.Length is > 50 and < 128);

        // Verify Region 0 force patch (OnlineSubsystemPW::Init @ 0x00BF8EE7) and headless -Region=0 launch arg.
        PatchEntry regionPatch = Assert.Single(BlrEnginePatcher.Patches, static p => p.Address == 0x00BF8EE7);
        Assert.Equal("0FB606", Convert.ToHexString(regionPatch.Original));
        Assert.Equal("31C090", Convert.ToHexString(regionPatch.Patched));
        Assert.Contains("-Region=0", HeadlessServerHost.HeadlessLaunchArgs, StringComparison.Ordinal);

        // Verify every patch VA, original bytes, tick site, and RegionHosts against real stock BLR.exe if present.
        string? realDepotExe = GetOptionalRealDepotExePath();
        if (!string.IsNullOrWhiteSpace(realDepotExe) && File.Exists(realDepotExe))
        {
            BlrEnginePatcher.VerifyPatchTableAgainstFile(realDepotExe);
        }

        // Live-updatable vs init-only rules check.
        var baseline = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["MaxPlayers"] = "16",
            ["HM"] = "1.0",
            ["SCP"] = "100",
            ["NumBots"] = "2"
        };
        var liveChange = new Dictionary<string, string>(baseline, StringComparer.OrdinalIgnoreCase)
        {
            ["HM"] = "2.0",
            ["NumBots"] = "4"
        };
        var initOnlyChange = new Dictionary<string, string>(baseline, StringComparer.OrdinalIgnoreCase)
        {
            ["SCP"] = "500"
        };

        Assert.False(HeadlessServerHost.RequiresRestartForRuleChange(baseline, liveChange, explicitRestart: false));
        Assert.True(HeadlessServerHost.RequiresRestartForRuleChange(baseline, liveChange, explicitRestart: true));
        Assert.True(HeadlessServerHost.RequiresRestartForRuleChange(baseline, initOnlyChange, explicitRestart: false));
    }

    [Fact]
    public void HelperSessionClient_EnforcesTlsForNonLoopbackHosts_AndAllowsLoopbackWs()
    {
        // Allowed loopback ws://
        Assert.Equal(new Uri("ws://127.0.0.1:9010/helper"), HelperSessionClient.BuildHelperWebSocketUri("127.0.0.1"));
        Assert.Equal(new Uri("ws://127.0.0.1:9010/helper"), HelperSessionClient.BuildHelperWebSocketUri("127.0.0.1:9000"));
        Assert.Equal(new Uri("ws://localhost:9010/helper"), HelperSessionClient.BuildHelperWebSocketUri("localhost"));
        Assert.Equal(new Uri("ws://[::1]:9010/helper"), HelperSessionClient.BuildHelperWebSocketUri("::1"));
        Assert.Equal(new Uri("ws://[::1]:9010/helper"), HelperSessionClient.BuildHelperWebSocketUri("[::1]:9000"));

        // Non-loopback hosts MUST use wss:// (both domains AND remote raw IPs)
        Assert.Equal(new Uri("wss://au-main.blr-au.com/helper"), HelperSessionClient.BuildHelperWebSocketUri("au-main.blr-au.com"));
        Assert.Equal(new Uri("wss://198.51.100.10/helper"), HelperSessionClient.BuildHelperWebSocketUri("198.51.100.10"));
        Assert.Equal(new Uri("wss://198.51.100.10/helper"), HelperSessionClient.BuildHelperWebSocketUri("198.51.100.10:9000"));

        // Explicit cleartext ws:// to non-loopback hosts MUST be rejected
        string[] forbiddenUris =
        [
            "ws://198.51.100.10:9010/helper",
            "ws://10.0.0.5:9010/helper",
            "ws://au-main.blr-au.com/helper",
            "ws://127.0.0.2:9010/helper",
            "http://127.0.0.1:9010/helper",
            "https://au-main.blr-au.com/helper"
        ];

        foreach (string bad in forbiddenUris)
        {
            Assert.Throws<ArgumentException>(() => HelperSessionClient.BuildHelperWebSocketUri(bad));
            Assert.Throws<ArgumentException>(() => new HelperSessionClient(
                serverTarget: "127.0.0.1",
                gameExePath: "unused.exe",
                explicitHelperUri: new Uri(bad)));
        }
    }

    [Fact]
    public async Task HelperSessionClient_TokenOnlyHello_RotatingResumeTokenReconnect_AndExplicitLogout()
    {
        const string initialToken = "InitialMainToken_0123456789abcdef";
        const string resumeToken1 = "ResumeToken_Rotation_1_aaaaaaaaaa";
        const string resumeToken2 = "ResumeToken_Rotation_2_bbbbbbbbbb";

        int wsPort = FindFreeTcpBlock();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls($"http://127.0.0.1:{wsPort}");
        WebApplication app = builder.Build();
        app.UseWebSockets();

        int connNum = 0;
        var seenHello = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var seenResume1 = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var seenResume2 = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thirdConnClosed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        app.Map("/helper", async context =>
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = 400;
                return;
            }

            int id = Interlocked.Increment(ref connNum);
            using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync();
            JsonElement authMsg = await ReceiveJsonAsync(socket);

            if (id == 1)
            {
                seenHello.TrySetResult(authMsg);
                await SendJsonAsync(socket, new
                {
                    type = "welcome",
                    user_id = 42,
                    account = "pilot1",
                    resume_token = resumeToken1,
                    relays = Array.Empty<object>()
                });
                // Simulate transient server/network drop right after welcome.
                await Task.Delay(50);
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "transient drop 1", CancellationToken.None);
            }
            else if (id == 2)
            {
                seenResume1.TrySetResult(authMsg);
                await SendJsonAsync(socket, new
                {
                    type = "welcome",
                    user_id = 42,
                    account = "pilot1",
                    resume_token = resumeToken2,
                    relays = Array.Empty<object>()
                });
                // Simulate second transient drop to verify rotation to resumeToken2.
                await Task.Delay(50);
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "transient drop 2", CancellationToken.None);
            }
            else if (id == 3)
            {
                seenResume2.TrySetResult(authMsg);
                await SendJsonAsync(socket, new
                {
                    type = "welcome",
                    user_id = 42,
                    account = "pilot1",
                    resume_token = "ResumeToken_Rotation_3_cccccccccc",
                    relays = Array.Empty<object>()
                });

                byte[] buf = new byte[1024];
                try
                {
                    while (socket.State == WebSocketState.Open)
                    {
                        WebSocketReceiveResult r = await socket.ReceiveAsync(buf, CancellationToken.None);
                        if (r.MessageType == WebSocketMessageType.Close) break;
                    }
                }
                catch
                {
                    // Expected on explicit logout abort/disconnect.
                }
                finally
                {
                    thirdConnClosed.TrySetResult(true);
                }
            }
        });

        await app.StartAsync();
        var observedLogsAndStatus = new List<string>();
        try
        {
            await using var client = new HelperSessionClient(
                serverTarget: "127.0.0.1",
                gameExePath: "unused.exe",
                explicitHelperUri: new Uri($"ws://127.0.0.1:{wsPort}/helper"),
                log: msg => { lock (observedLogsAndStatus) observedLogsAndStatus.Add(msg); })
            {
                ReconnectDelay = TimeSpan.FromMilliseconds(50)
            };
            client.StatusChanged += snap => { lock (observedLogsAndStatus) observedLogsAndStatus.Add(snap.Message); };

            client.Start();
            client.UpdateToken(initialToken, 42, "pilot1");

            // 1. Initial handshake uses token-only hello (no password field!)
            JsonElement hello = await seenHello.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("hello", hello.GetProperty("type").GetString());
            Assert.Equal(initialToken, hello.GetProperty("token").GetString());
            Assert.False(hello.TryGetProperty("password", out _));
            Assert.False(hello.TryGetProperty("account", out _));

            // 2. First transient reconnect uses resume_token from welcome #1
            JsonElement resume1 = await seenResume1.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("resume", resume1.GetProperty("type").GetString());
            Assert.Equal(resumeToken1, resume1.GetProperty("token").GetString());
            Assert.False(resume1.TryGetProperty("password", out _));

            // 3. Second transient reconnect uses rotated resume_token from welcome #2
            JsonElement resume2 = await seenResume2.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("resume", resume2.GetProperty("type").GetString());
            Assert.Equal(resumeToken2, resume2.GetProperty("token").GetString());

            // 4. Explicit logout wipes tokens, disconnects /helper, and does NOT reconnect
            await Task.Delay(50);
            client.OnExplicitLogout();
            Assert.True(await thirdConnClosed.Task.WaitAsync(TimeSpan.FromSeconds(5)));

            await Task.Delay(250);
            Assert.Equal(3, Volatile.Read(ref connNum));
            Assert.Equal(HelperConnectionState.WaitingForLogin, client.CurrentStatus.State);
            Assert.Equal(0, client.UserId);

            // 5. Verify no token ever leaked into logs or UI status messages
            lock (observedLogsAndStatus)
            {
                foreach (string entry in observedLogsAndStatus)
                {
                    Assert.DoesNotContain(initialToken, entry, StringComparison.Ordinal);
                    Assert.DoesNotContain(resumeToken1, entry, StringComparison.Ordinal);
                    Assert.DoesNotContain(resumeToken2, entry, StringComparison.Ordinal);
                }
            }
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task HelperSessionClient_HandlesFullWebSocketLifecycleWithTokenAuth()
    {
        const string token = "LifecycleHelperToken_0123456789ab";

        // Spin up an in-process ASP.NET Core Kestrel WebSocket server on a free localhost port.
        int wsPort = FindFreeTcpBlock();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls($"http://127.0.0.1:{wsPort}");
        WebApplication app = builder.Build();
        app.UseWebSockets();

        var seenMenuMods = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var seenRelayPick = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var seenReady = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var seenRulesUpdated = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var seenPlayerJoin = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var seenMatchStatus = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);

        app.Map("/helper", async context =>
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = 400;
                return;
            }

            using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync();
            JsonElement hello = await ReceiveJsonAsync(socket);
            Assert.Equal("hello", hello.GetProperty("type").GetString());
            Assert.Equal(token, hello.GetProperty("token").GetString());
            Assert.False(hello.TryGetProperty("password", out _));

            await SendJsonAsync(socket, new
            {
                type = "welcome",
                user_id = 42,
                account = "hostuser",
                resume_token = "ResumeToken_Lifecycle_0123456789",
                relays = new[]
                {
                    new { host = "10.0.0.1", port = 3478 },
                    new { host = "10.0.0.2", port = 3478 }
                }
            });
            await SendJsonAsync(socket, new { type = "matches", matches = Array.Empty<object>() });

            // Trigger host boot
            await SendJsonAsync(socket, new
            {
                type = "host",
                match = 100001,
                guid = "guid-1",
                url = "FoxEntry?Game=FoxGame.FoxGameMP_TDM?MaxPlayers=12?HM=2.0",
                title = "Test Match",
                map = "HeloDeck",
                game_class = "FoxGame.FoxGameMP_TDM",
                map_index = 9,
                game_index = 1,
                maps = new[] { "HeloDeck", "Deadlock" },
                mods = new[] { "crossroads" },
                modes = new[] { "TDM" },
                random_map = false,
                random_mode = false,
                bots = 4,
                time_limit = 10,
                goal_score = 75,
                password = "",
                playlist = "",
                max_players = 12,
                max_spectators = 2,
                advertised = new Dictionary<string, string> { ["HM"] = "2.0" },
                hidden = new Dictionary<string, string>(),
                listen_port = 0,
                browser_host = ""
            });

            bool sentUpdate = false;
            while (socket.State == WebSocketState.Open)
            {
                JsonElement incoming;
                try { incoming = await ReceiveJsonAsync(socket); }
                catch { break; }

                string t = incoming.GetProperty("type").GetString() ?? "";
                if (t == "menu_mods")
                {
                    seenMenuMods.TrySetResult(incoming);
                }
                else if (t == "relay_pick")
                {
                    seenRelayPick.TrySetResult(incoming);
                    await SendJsonAsync(socket, new
                    {
                        type = "relay",
                        ok = true,
                        host = incoming.GetProperty("host").GetString(),
                        port = incoming.GetProperty("port").GetInt32(),
                        username = "u1",
                        password = "p1",
                        lifetime = 180
                    });
                }
                else if (t == "ready")
                {
                    seenReady.TrySetResult(incoming);
                    if (!sentUpdate)
                    {
                        sentUpdate = true;
                        await SendJsonAsync(socket, new
                        {
                            type = "update_rules",
                            req = 99,
                            match = 100001,
                            url = "FoxEntry?Game=FoxGame.FoxGameMP_TDM?MaxPlayers=12?HM=1.5",
                            advertised = new Dictionary<string, string> { ["HM"] = "1.5" },
                            hidden = new Dictionary<string, string>(),
                            maps = new[] { "HeloDeck", "Metro" },
                            mods = new[] { "crossroads", "harbor" },
                            modes = new[] { "TDM" },
                            random_map = true,
                            random_mode = false,
                            restart = false
                        });
                    }
                }
                else if (t == "rules_updated")
                {
                    seenRulesUpdated.TrySetResult(incoming);
                    await SendJsonAsync(socket, new { type = "stop", match = 100001, reason = "test done" });
                }
                else if (t == "player")
                {
                    seenPlayerJoin.TrySetResult(incoming);
                }
                else if (t == "match_status")
                {
                    seenMatchStatus.TrySetResult(incoming);
                }
            }
        });

        await app.StartAsync();
        FakeHostedMatch? fakeMatch = null;
        try
        {
            await using var client = new HelperSessionClient(
                serverTarget: "127.0.0.1",
                gameExePath: "unused.exe",
                explicitHelperUri: new Uri($"ws://127.0.0.1:{wsPort}/helper"),
                hostFactory: (_, _, cfg) =>
                {
                    fakeMatch = new FakeHostedMatch(cfg, 7777);
                    return fakeMatch;
                },
                stunProber: (host, _, _) => Task.FromResult<double?>(host == "10.0.0.2" ? 12.5 : 48.0));

            await client.SetMenuModsAsync([new MenuMod("crossroads", "1.0.0")]);
            client.Start();
            client.UpdateToken(token, 42, "hostuser");

            JsonElement menu = await seenMenuMods.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("""[{"id":"crossroads","version":"1.0.0"}]""", menu.GetProperty("mods").GetRawText());

            JsonElement pick = await seenRelayPick.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("10.0.0.2", pick.GetProperty("host").GetString());

            JsonElement ready = await seenReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(100001, ready.GetProperty("match").GetInt32());
            Assert.Equal(7777, ready.GetProperty("port").GetInt32());
            Assert.Contains("crossroads", fakeMatch!.Config.Mods);

            JsonElement updated = await seenRulesUpdated.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(99, updated.GetProperty("req").GetInt32());
            Assert.True(updated.GetProperty("ok").GetBoolean());
            Assert.Equal(7777, updated.GetProperty("port").GetInt32());
            Assert.Equal(["crossroads", "harbor"], fakeMatch.Config.Mods);

            JsonElement joined = await seenPlayerJoin.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(42, joined.GetProperty("user_id").GetInt32());
            Assert.Equal("joined", joined.GetProperty("event").GetString());

            JsonElement status = await seenMatchStatus.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("HeloDeck", status.GetProperty("map").GetString());
            Assert.Equal("TDM", status.GetProperty("mode").GetString());

            // Wait briefly for stop to propagate to fake match.
            Assert.NotNull(fakeMatch);
            await fakeMatch!.StoppedTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task HelperSessionClient_KeepsHostedMatchAliveWhenHostLeaves_UntilExplicitStop()
    {
        int wsPort = FindFreeTcpBlock();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls($"http://127.0.0.1:{wsPort}");
        WebApplication app = builder.Build();
        app.UseWebSockets();

        int wsConnections = 0;
        var seenReady = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var seenHostLeft = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var seenExplicitStop = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);

        app.Map("/helper", async context =>
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = 400;
                return;
            }

            Interlocked.Increment(ref wsConnections);
            using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync();
            JsonElement hello = await ReceiveJsonAsync(socket);
            Assert.Equal("hello", hello.GetProperty("type").GetString());

            await SendJsonAsync(socket, new { type = "welcome", user_id = 42, relays = Array.Empty<object>() });
            await SendJsonAsync(socket, new { type = "matches", matches = Array.Empty<object>() });

            await SendJsonAsync(socket, new
            {
                type = "host",
                match = 100002,
                guid = "guid-persist-1",
                url = "FoxEntry?Game=FoxGame.FoxGameMP_TDM?MaxPlayers=16",
                title = "Persistent Room",
                map = "HeloDeck",
                game_class = "FoxGame.FoxGameMP_TDM",
                map_index = 9,
                game_index = 1,
                maps = new[] { "HeloDeck" },
                modes = new[] { "TDM" },
                random_map = false,
                random_mode = false,
                bots = 0,
                time_limit = 10,
                goal_score = 75,
                password = "",
                playlist = "",
                max_players = 16,
                max_spectators = 0,
                advertised = new Dictionary<string, string>(),
                hidden = new Dictionary<string, string>(),
                listen_port = 0,
                browser_host = ""
            });

            while (socket.State == WebSocketState.Open)
            {
                JsonElement incoming;
                try { incoming = await ReceiveJsonAsync(socket); }
                catch { break; }

                string t = incoming.GetProperty("type").GetString() ?? "";
                if (t == "ready")
                {
                    seenReady.TrySetResult(incoming);
                }
                else if (t == "player" && incoming.GetProperty("event").GetString() == "left")
                {
                    seenHostLeft.TrySetResult(incoming);
                }
                else if (t == "stop")
                {
                    seenExplicitStop.TrySetResult(incoming);
                }
            }
        });

        await app.StartAsync();
        ControllableHostedMatch? controllable = null;
        try
        {
            await using var client = new HelperSessionClient(
                serverTarget: "127.0.0.1",
                gameExePath: "unused.exe",
                explicitHelperUri: new Uri($"ws://127.0.0.1:{wsPort}/helper"),
                hostFactory: (_, _, cfg) =>
                {
                    controllable = new ControllableHostedMatch(cfg, 7778);
                    return controllable;
                });

            client.Start();
            client.UpdateToken("PersistHostToken_0123456789abcdef", 42, "hostuser");

            await seenReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(controllable);
            Assert.False(client.AutoStopOnLeave);
            Assert.True(client.HasActiveHostedMatch);

            // Host joins, then leaves the match (player count drops to 0).
            await controllable!.EmitPlayerAsync(42, "joined");
            Assert.Equal(1, client.CurrentStatus.HostedPlayerCount);

            await controllable.EmitPlayerAsync(42, "left");
            JsonElement leftMsg = await seenHostLeft.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(42, leftMsg.GetProperty("user_id").GetInt32());

            // Match must remain active with 0 players.
            Assert.True(client.HasActiveHostedMatch);
            Assert.False(controllable.StoppedTask.IsCompleted);
            Assert.Equal(HelperConnectionState.Hosting, client.CurrentStatus.State);
            Assert.Equal(100002, client.CurrentStatus.HostedMatchId);
            Assert.Equal(0, client.CurrentStatus.HostedPlayerCount);

            // Relaunching BLR.exe / receiving a new token for the SAME authenticated user
            // must NOT reconnect /helper or shut down the hosted match.
            client.UpdateToken("RelaunchHostToken_fedcba987654321", 42, "HostUser");
            await Task.Delay(150);
            Assert.Equal(1, Volatile.Read(ref wsConnections));
            Assert.True(client.HasActiveHostedMatch);
            Assert.False(controllable.StoppedTask.IsCompleted);

            // Only explicit host stop tears down the match and notifies Main Server.
            await client.StopHostedMatchAsync();
            JsonElement stopMsg = await seenExplicitStop.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(100002, stopMsg.GetProperty("match").GetInt32());
            await controllable.StoppedTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(client.HasActiveHostedMatch);
            Assert.Null(client.CurrentStatus.HostedMatchId);
            Assert.Equal(HelperConnectionState.Connected, client.CurrentStatus.State);
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task HelperSessionClient_AutoStopOnLeaveEnabled_StopsHostedMatchWhenHostLeaves_AndCancelsIfRejoined()
    {
        int wsPort = FindFreeTcpBlock();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls($"http://127.0.0.1:{wsPort}");
        WebApplication app = builder.Build();
        app.UseWebSockets();

        var seenReady = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var seenStop = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);

        app.Map("/helper", async context =>
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = 400;
                return;
            }

            using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync();
            _ = await ReceiveJsonAsync(socket);

            await SendJsonAsync(socket, new { type = "welcome", user_id = 42, relays = Array.Empty<object>() });
            await SendJsonAsync(socket, new { type = "matches", matches = Array.Empty<object>() });

            await SendJsonAsync(socket, new
            {
                type = "host",
                match = 100003,
                guid = "guid-autostop-1",
                url = "FoxEntry?Game=FoxGame.FoxGameMP_TDM?MaxPlayers=16",
                title = "AutoStop Room",
                map = "HeloDeck",
                game_class = "FoxGame.FoxGameMP_TDM",
                map_index = 9,
                game_index = 1,
                maps = new[] { "HeloDeck" },
                modes = new[] { "TDM" },
                random_map = false,
                random_mode = false,
                bots = 0,
                time_limit = 10,
                goal_score = 75,
                password = "",
                playlist = "",
                max_players = 16,
                max_spectators = 0,
                advertised = new Dictionary<string, string>(),
                hidden = new Dictionary<string, string>(),
                listen_port = 0,
                browser_host = ""
            });

            while (socket.State == WebSocketState.Open)
            {
                JsonElement incoming;
                try { incoming = await ReceiveJsonAsync(socket); }
                catch { break; }

                string t = incoming.GetProperty("type").GetString() ?? "";
                if (t == "ready")
                {
                    seenReady.TrySetResult(incoming);
                }
                else if (t == "stop")
                {
                    seenStop.TrySetResult(incoming);
                }
            }
        });

        await app.StartAsync();
        ControllableHostedMatch? controllable = null;
        try
        {
            await using var client = new HelperSessionClient(
                serverTarget: "127.0.0.1",
                gameExePath: "unused.exe",
                explicitHelperUri: new Uri($"ws://127.0.0.1:{wsPort}/helper"),
                hostFactory: (_, _, cfg) =>
                {
                    controllable = new ControllableHostedMatch(cfg, 7779);
                    return controllable;
                })
            {
                AutoStopOnLeave = true,
                AutoStopLeaveGrace = TimeSpan.FromMilliseconds(200)
            };

            client.Start();
            client.UpdateToken("AutoStopHostToken_0123456789abcdef", 42, "hostuser");

            await seenReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(controllable);
            Assert.True(client.HasActiveHostedMatch);

            // 1. Another player (99) joining and leaving must NOT trigger auto-stop.
            await controllable!.EmitPlayerAsync(42, "joined");
            await controllable.EmitPlayerAsync(99, "joined");
            await controllable.EmitPlayerAsync(99, "left");
            await Task.Delay(300);
            Assert.True(client.HasActiveHostedMatch);
            Assert.False(controllable.StoppedTask.IsCompleted);
            Assert.False(seenStop.Task.IsCompleted);

            // 2. Host (42) leaves and rejoins within the grace window -> auto-stop cancelled.
            await controllable.EmitPlayerAsync(42, "left");
            await Task.Delay(60);
            await controllable.EmitPlayerAsync(42, "joined");
            await Task.Delay(250);
            Assert.True(client.HasActiveHostedMatch);
            Assert.False(controllable.StoppedTask.IsCompleted);
            Assert.False(seenStop.Task.IsCompleted);

            // 3. Host (42) leaves and stays gone past grace -> auto-stop fires and sends 'stop' to Main Server.
            await controllable.EmitPlayerAsync(42, "left");
            JsonElement stopMsg = await seenStop.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(100003, stopMsg.GetProperty("match").GetInt32());
            await controllable.StoppedTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(client.HasActiveHostedMatch);
            Assert.Null(client.CurrentStatus.HostedMatchId);
            Assert.Equal(HelperConnectionState.Connected, client.CurrentStatus.State);
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    [Fact]
    public void LauncherSettings_AutoStopHostedServerOnLeave_DefaultsFalse_AndPersistsToggle()
    {
        string settingsPath = Path.Combine(_tempDir, "autostop-launcher.json");
        var service = new LauncherSettingsService(settingsPath);

        LauncherSettings fresh = service.Load();
        Assert.False(fresh.AutoStopHostedServerOnLeave);

        fresh.AutoStopHostedServerOnLeave = true;
        service.Save(fresh);

        string json = File.ReadAllText(settingsPath, Encoding.UTF8);
        Assert.Contains("\"auto_stop_hosted_server_on_leave\": true", json, StringComparison.Ordinal);

        LauncherSettings reloadedOn = service.Load();
        Assert.True(reloadedOn.AutoStopHostedServerOnLeave);

        reloadedOn.AutoStopHostedServerOnLeave = false;
        service.Save(reloadedOn);

        LauncherSettings reloadedOff = service.Load();
        Assert.False(reloadedOff.AutoStopHostedServerOnLeave);
    }

    private static async Task<string> SendPipeMessageAndReadAckAsync(string pipeName, string message)
    {
        await using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(5000);
        client.ReadMode = PipeTransmissionMode.Message;

        byte[] bytes = Encoding.UTF8.GetBytes(message);
        await client.WriteAsync(bytes);
        await client.FlushAsync();

        byte[] replyBuf = new byte[256];
        using var readTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        int n = await client.ReadAsync(replyBuf, readTimeout.Token);
        return Encoding.UTF8.GetString(replyBuf, 0, n).Trim();
    }

    private static async Task TryConnectAndSendExpectingDropAsync(string pipeName, string message)
    {
        await using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(5000);
        try
        {
            byte[] bytes = Encoding.UTF8.GetBytes(message);
            await client.WriteAsync(bytes);
            await client.FlushAsync();

            byte[] replyBuf = new byte[256];
            using var readTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            int n = await client.ReadAsync(replyBuf, readTimeout.Token);
            Assert.Equal(0, n);
        }
        catch (IOException)
        {
            // Expected: server immediately disconnected the unauthorized client.
        }
    }

    private static async Task<List<PwMessage>> ReadPwMessagesAsync(NetworkStream stream, int expectedCount)
    {
        var results = new List<PwMessage>();
        var buffer = new List<byte>();
        byte[] chunk = new byte[1024];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        while (results.Count < expectedCount)
        {
            int n = await stream.ReadAsync(chunk, cts.Token);
            if (n <= 0) break;
            for (int i = 0; i < n; i++) buffer.Add(chunk[i]);
            results.AddRange(PwWireCodec.DecodeAll(buffer));
        }

        return results;
    }

    private static int FindFreeTcpBlock()
    {
        for (int attempt = 0; attempt < 50; attempt++)
        {
            int start = 38000 + Random.Shared.Next(0, 10000);
            var listeners = new List<TcpListener>();
            bool ok = true;
            try
            {
                for (int p = 0; p < 4; p++)
                {
                    var l = new TcpListener(IPAddress.Loopback, start + p);
                    l.Start();
                    listeners.Add(l);
                }
            }
            catch
            {
                ok = false;
            }
            finally
            {
                foreach (var l in listeners) l.Stop();
            }

            if (ok) return start;
        }

        throw new InvalidOperationException("No free TCP port block found.");
    }

    private static async Task<JsonElement> ReceiveJsonAsync(WebSocket ws)
    {
        byte[] buf = new byte[16384];
        WebSocketReceiveResult res = await ws.ReceiveAsync(buf, CancellationToken.None);
        string text = Encoding.UTF8.GetString(buf, 0, res.Count);
        using JsonDocument doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }

    private static Task SendJsonAsync(WebSocket ws, object payload)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        return ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);
    }

    private sealed class FakeHostedMatch : IHostedMatch
    {
        private readonly TaskCompletionSource<bool> _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public FakeHostedMatch(HostMatchConfig config, int port)
        {
            Config = config;
            Port = port;
        }

        public int Port { get; }
        public HostMatchConfig Config { get; private set; }
        public Task StoppedTask => _stopped.Task;

        public Task<int> BootAsync(TimeSpan? timeout = null, int? preferredPort = null, CancellationToken cancellationToken = default)
            => Task.FromResult(Port);

        public Task<RuleUpdateResult> ApplyRulesAsync(RuleUpdateRequest update, CancellationToken cancellationToken = default)
        {
            Config = Config with { Url = update.Url, Maps = update.Maps, Mods = update.Mods, RandomMap = update.RandomMap };
            return Task.FromResult(new RuleUpdateResult(true, Port, string.Empty));
        }

        public void StartWatch(
            Func<int, int, string, Task> onPlayerEvent,
            Func<int, string, string, int, int, Task> onMatchStatus,
            Func<int, MatchSnapshot, Task>? onMatchReport = null)
        {
            _ = Task.Run(async () =>
            {
                await onPlayerEvent(Config.MatchId, 42, "joined");
                await onMatchStatus(Config.MatchId, "HeloDeck", "TDM", 3, 540);
            });
        }

        public Task StopAsync()
        {
            _stopped.TrySetResult(true);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            _stopped.TrySetResult(true);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ControllableHostedMatch : IHostedMatch
    {
        private readonly TaskCompletionSource<bool> _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Func<int, int, string, Task>? _onPlayerEvent;

        public ControllableHostedMatch(HostMatchConfig config, int port)
        {
            Config = config;
            Port = port;
        }

        public int Port { get; }
        public HostMatchConfig Config { get; }
        public Task StoppedTask => _stopped.Task;

        public Task<int> BootAsync(TimeSpan? timeout = null, int? preferredPort = null, CancellationToken cancellationToken = default)
            => Task.FromResult(Port);

        public Task<RuleUpdateResult> ApplyRulesAsync(RuleUpdateRequest update, CancellationToken cancellationToken = default)
            => Task.FromResult(new RuleUpdateResult(true, Port, string.Empty));

        public void StartWatch(
            Func<int, int, string, Task> onPlayerEvent,
            Func<int, string, string, int, int, Task> onMatchStatus,
            Func<int, MatchSnapshot, Task>? onMatchReport = null)
        {
            _onPlayerEvent = onPlayerEvent;
        }

        public Task EmitPlayerAsync(int userId, string ev)
            => _onPlayerEvent is not null ? _onPlayerEvent(Config.MatchId, userId, ev) : Task.CompletedTask;

        public Task StopAsync()
        {
            _stopped.TrySetResult(true);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            _stopped.TrySetResult(true);
            return ValueTask.CompletedTask;
        }
    }
}
