using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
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

    /// <summary>Returns this PC's address as the STUN server sees it, or <see langword="null"/>.</summary>
    public static IPAddress? ReadMappedAddress(ReadOnlySpan<byte> response) => ReadMappedEndpoint(response)?.Address;

    /// <summary>Returns this socket's address and port as the STUN server sees them, or <see langword="null"/>.</summary>
    public static IPEndPoint? ReadMappedEndpoint(ReadOnlySpan<byte> response)
    {
        const ushort XorMappedAddress = 0x0020;
        int offset = 20;
        while (offset + 4 <= response.Length)
        {
            ushort type = BinaryPrimitives.ReadUInt16BigEndian(response.Slice(offset, 2));
            int length = BinaryPrimitives.ReadUInt16BigEndian(response.Slice(offset + 2, 2));
            offset += 4;
            if (offset + length > response.Length)
            {
                return null;
            }

            // Family 1 is IPv4. Address and port are XORed with the magic cookie.
            if (type == XorMappedAddress && length == 8 && response[offset + 1] == 1)
            {
                uint address = BinaryPrimitives.ReadUInt32BigEndian(response.Slice(offset + 4, 4)) ^ MagicCookie;
                byte[] bytes = new byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(bytes, address);
                int port = BinaryPrimitives.ReadUInt16BigEndian(response.Slice(offset + 2, 2)) ^ (int)(MagicCookie >> 16);
                return new IPEndPoint(new IPAddress(bytes), port);
            }

            offset += (length + 3) & ~3;
        }

        return null;
    }

    /// <summary>Returns this PC's public IPv4 address, or <see langword="null"/> when the server does not answer.</summary>
    public static async Task<IPAddress?> GetPublicAddressAsync(string host, int port, CancellationToken cancellationToken = default)
    {
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        for (int attempt = 0; attempt < 3; attempt++)
        {
            byte[] request = BuildBindingRequest();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(1));
            try
            {
                await udp.SendAsync(request, request.Length, host, port).ConfigureAwait(false);
                UdpReceiveResult result = await udp.ReceiveAsync(timeout.Token).ConfigureAwait(false);
                if (IsMatchingBindingResponse(request, result.Buffer))
                {
                    return ReadMappedAddress(result.Buffer);
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // A lost packet: ask again.
            }
            catch (SocketException)
            {
                return null;
            }
        }

        return null;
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
