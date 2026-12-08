using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace BlrClientUpdate.P2P;

/// <summary>
/// Lightweight RFC 5389 STUN Binding Request RTT prober for selecting the lowest-latency TURN relay.
/// </summary>
public static class StunClient
{
    public const ushort BindingRequestType = 0x0001;
    public const ushort BindingSuccessResponseType = 0x0101;
    public const uint MagicCookie = 0x2112A442u;

    public static byte[] BuildBindingRequest()
    {
        byte[] packet = new byte[20];
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(0, 2), BindingRequestType);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2, 2), 0);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4, 4), MagicCookie);
        RandomNumberGenerator.Fill(packet.AsSpan(8, 12));
        return packet;
    }

    public static bool IsMatchingBindingResponse(ReadOnlySpan<byte> request, ReadOnlySpan<byte> response)
    {
        if (request.Length < 20 || response.Length < 20)
        {
            return false;
        }

        ushort type = BinaryPrimitives.ReadUInt16BigEndian(response.Slice(0, 2));
        uint cookie = BinaryPrimitives.ReadUInt32BigEndian(response.Slice(4, 4));
        return type == BindingSuccessResponseType &&
               cookie == MagicCookie &&
               response.Slice(8, 12).SequenceEqual(request.Slice(8, 12));
    }

    public static async Task<double?> ProbeRttAsync(
        string host,
        int port,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(host) || port is <= 0 or > 65535)
        {
            return null;
        }

        byte[] request = BuildBindingRequest();
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linkedCts.CancelAfter(timeout ?? TimeSpan.FromSeconds(1));

        try
        {
            long start = Stopwatch.GetTimestamp();
            await udp.SendAsync(request, request.Length, host, port).ConfigureAwait(false);
            UdpReceiveResult result = await udp.ReceiveAsync(linkedCts.Token).ConfigureAwait(false);
            if (!IsMatchingBindingResponse(request, result.Buffer))
            {
                return null;
            }

            return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }
}
