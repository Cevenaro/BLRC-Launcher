using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace BlrClientUpdate.P2P;

public static class PwMessageType
{
    public const byte Hello = 0;
    public const byte Login = 1;
    public const byte QueryInventory = 6;
    public const byte QueryServerAvailability = 8;
    public const byte Heartbeat = 43;
    public const byte QueryBasicProfile = 96;
}

public sealed record PwMessage(byte Type, byte[] Body)
{
    public byte[] Raw => PwWireCodec.Decompress(Body);

    public string Text => Encoding.UTF8.GetString(Raw);

    public string[] Fields => Text.Split(':');
}

/// <summary>
/// PWAPI XXTEA wire framing matching BLR.exe v1.40 and <c>blr-node/blr_node/shim/wire.py</c>:
/// <c>"&lt;&lt;" + XXTEA('&lt;' pad type '&gt;' + XXTEA(body)) + "&gt;&gt;"</c>.
/// </summary>
public static class PwWireCodec
{
    private static readonly uint[] Key = [0xFE9823DFu, 0xDFAB9823u, 0x433ABC66u, 0x68732FFDu];
    private const int Passes = 12;
    private const uint Delta = 0x9E3779B9u;
    private const byte Open = 0x3C;
    private const byte Close = 0x3E;
    private static readonly byte[] Header = [(byte)'<', (byte)'<'];
    private static readonly byte[] Footer = [(byte)'>', (byte)'>'];

    public static byte[] Encode(byte msgType, string body)
        => Encode(msgType, Encoding.UTF8.GetBytes(body ?? string.Empty));

    public static byte[] Encode(byte msgType, byte[] body)
    {
        if (body.Length == 0)
        {
            body = [0x01];
        }

        byte[] inner = Xxtea(body, encrypt: true);
        byte padding = (byte)(inner.Length - body.Length);

        byte[] outerPlain = new byte[4 + inner.Length];
        outerPlain[0] = Open;
        outerPlain[1] = padding;
        outerPlain[2] = msgType;
        outerPlain[3] = Close;
        Buffer.BlockCopy(inner, 0, outerPlain, 4, inner.Length);

        byte[] outerEnc = Xxtea(outerPlain, encrypt: true);
        byte[] packet = new byte[4 + outerEnc.Length];
        packet[0] = Header[0];
        packet[1] = Header[1];
        Buffer.BlockCopy(outerEnc, 0, packet, 2, outerEnc.Length);
        packet[^2] = Footer[0];
        packet[^1] = Footer[1];
        return packet;
    }

    public static List<PwMessage> DecodeAll(List<byte> buffer)
    {
        var messages = new List<PwMessage>();
        while (true)
        {
            int firstStart = IndexOfSequence(buffer, Header, 0);
            if (firstStart < 0)
            {
                if (buffer.Count > 1)
                {
                    buffer.RemoveRange(0, buffer.Count - 1);
                }
                return messages;
            }

            if (firstStart > 0)
            {
                buffer.RemoveRange(0, firstStart);
            }

            bool matched = false;
            int start = 0;
            while (start >= 0)
            {
                int footer = IndexOfSequence(buffer, Footer, start + 2);
                while (footer >= 0)
                {
                    int frameLen = footer - (start + 2);
                    byte[] frameBytes = new byte[frameLen];
                    buffer.CopyTo(start + 2, frameBytes, 0, frameLen);
                    PwMessage? msg = DecodeFrame(frameBytes);
                    if (msg is not null)
                    {
                        messages.Add(msg);
                        buffer.RemoveRange(0, footer + 2);
                        matched = true;
                        break;
                    }

                    footer = IndexOfSequence(buffer, Footer, footer + 1);
                }

                if (matched)
                {
                    break;
                }

                start = IndexOfSequence(buffer, Header, start + 1);
            }

            if (!matched)
            {
                if (buffer.Count > (1 << 20))
                {
                    buffer.Clear();
                }
                return messages;
            }
        }
    }

    public static byte[] Decompress(byte[] body)
    {
        if (body.Length <= 6 || body[0] != (byte)'Z' || body[1] != (byte)'X')
        {
            return body;
        }

        int expectedSize = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(2, 4));
        try
        {
            using var input = new MemoryStream(body, 6, body.Length - 6);
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream(expectedSize > 0 ? expectedSize : body.Length * 2);
            zlib.CopyTo(output);
            byte[] raw = output.ToArray();
            if (expectedSize >= 0 && raw.Length > expectedSize)
            {
                return raw[..expectedSize];
            }
            return raw;
        }
        catch
        {
            return body;
        }
    }

    private static PwMessage? DecodeFrame(byte[] data)
    {
        if (data.Length == 4 && data[0] == Open && data[3] == Close && data[2] != 0xFF)
        {
            return new PwMessage(data[2], []);
        }

        if (data.Length < 8 || (data.Length % 4) != 0)
        {
            return null;
        }

        byte[] head = Xxtea(data, encrypt: false);
        if (head[0] != Open || head[3] != Close || head[1] > 4 || head[2] == 0xFF)
        {
            return null;
        }

        byte[] body = Xxtea(head.AsSpan(4), encrypt: false);
        int padding = head[1];
        if (padding > body.Length)
        {
            return null;
        }

        return new PwMessage(head[2], body[..(body.Length - padding)]);
    }

    private static byte[] Xxtea(ReadOnlySpan<byte> data, bool encrypt)
    {
        int paddedLen = (data.Length + 3) & ~3;
        int n = paddedLen / 4;
        uint[] v = new uint[n];
        for (int i = 0; i < n; i++)
        {
            int offset = i * 4;
            uint b0 = offset < data.Length ? data[offset] : 0u;
            uint b1 = (offset + 1) < data.Length ? data[offset + 1] : 0u;
            uint b2 = (offset + 2) < data.Length ? data[offset + 2] : 0u;
            uint b3 = (offset + 3) < data.Length ? data[offset + 3] : 0u;
            v[i] = b0 | (b1 << 8) | (b2 << 16) | (b3 << 24);
        }

        for (int pass = 0; pass < Passes; pass++)
        {
            Crypt(v, encrypt);
        }

        byte[] result = new byte[paddedLen];
        for (int i = 0; i < n; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(i * 4, 4), v[i]);
        }
        return result;
    }

    private static void Crypt(uint[] v, bool encrypt)
    {
        int n = v.Length;
        if (n <= 1)
        {
            return;
        }

        int rounds = 6 + (52 / n);
        unchecked
        {
            if (encrypt)
            {
                uint s = 0;
                uint z = v[n - 1];
                for (int r = 0; r < rounds; r++)
                {
                    s += Delta;
                    uint e = (s >> 2) & 3u;
                    for (int p = 0; p < n - 1; p++)
                    {
                        v[p] += Mx(v[p + 1], z, s, p, e);
                        z = v[p];
                    }

                    v[n - 1] += Mx(v[0], z, s, n - 1, e);
                    z = v[n - 1];
                }
            }
            else
            {
                uint s = (uint)rounds * Delta;
                uint y = v[0];
                while (s != 0)
                {
                    uint e = (s >> 2) & 3u;
                    for (int p = n - 1; p > 0; p--)
                    {
                        v[p] -= Mx(y, v[p - 1], s, p, e);
                        y = v[p];
                    }

                    v[0] -= Mx(y, v[n - 1], s, 0, e);
                    y = v[0];
                    s -= Delta;
                }
            }
        }
    }

    private static uint Mx(uint y, uint z, uint s, int p, uint e)
    {
        unchecked
        {
            return (((z >> 5) ^ (y << 2)) + ((y >> 3) ^ (z << 4))) ^ ((s ^ y) + (Key[(p & 3) ^ (int)e] ^ z));
        }
    }

    private static int IndexOfSequence(List<byte> buffer, byte[] needle, int startIndex)
    {
        int max = buffer.Count - needle.Length;
        for (int i = startIndex; i <= max; i++)
        {
            if (buffer[i] == needle[0] && buffer[i + 1] == needle[1])
            {
                return i;
            }
        }

        return -1;
    }
}
