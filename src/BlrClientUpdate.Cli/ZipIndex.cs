using System.Buffers.Binary;
using System.Text;
using BlrClientUpdate.Protocol;

namespace BlrClientUpdate.Cli;

/// <summary>One file in a <c>.zip</c>, with the position of its packed bytes in the archive.</summary>
public sealed record ZipIndexEntry(string Name, long Size, long PackedSize, long Offset, string Packing, uint Crc32);

/// <summary>
/// Reads where each file of a <c>.zip</c> is stored. .NET does not expose these positions, and the launcher needs them
/// to download single files out of one hosted archive. Supports Zip64, because the game is larger than 4 GB.
/// </summary>
public static class ZipIndex
{
    private const uint EndSignature = 0x06054b50;
    private const uint Zip64LocatorSignature = 0x07064b50;
    private const uint Zip64EndSignature = 0x06064b50;
    private const uint CentralSignature = 0x02014b50;
    private const uint LocalSignature = 0x04034b50;
    private const int EndLength = 22;
    private const int MaxDirectoryBytes = 64 * 1024 * 1024;

    public static IReadOnlyList<ZipIndexEntry> Read(Stream zip)
    {
        try
        {
            return ReadEntries(zip);
        }
        catch (Exception ex) when (ex is EndOfStreamException or ArgumentOutOfRangeException or OverflowException)
        {
            throw Invalid("it is damaged or incomplete");
        }
    }

    private static List<ZipIndexEntry> ReadEntries(Stream zip)
    {
        (long directoryOffset, long directorySize, long count) = FindDirectory(zip);
        if (directorySize is < 0 or > MaxDirectoryBytes)
        {
            throw Invalid("its file table is too large");
        }

        byte[] directory = ReadAt(zip, directoryOffset, (int)directorySize);
        var entries = new List<ZipIndexEntry>();
        int at = 0;
        for (long i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> header = directory.AsSpan(at);
            if (U32(header, 0) != CentralSignature)
            {
                throw Invalid("its file table is damaged");
            }

            int flags = U16(header, 8);
            int method = U16(header, 10);
            long packed = U32(header, 20);
            long size = U32(header, 24);
            int nameLength = U16(header, 28);
            int extraLength = U16(header, 30);
            long local = U32(header, 42);
            string name = ((flags & 0x800) != 0 ? Encoding.UTF8 : Encoding.Latin1).GetString(header.Slice(46, nameLength)).Replace('\\', '/');
            ReadZip64Sizes(header.Slice(46 + nameLength, extraLength), ref size, ref packed, ref local);
            at += 46 + nameLength + extraLength + U16(header, 32);

            if (name.EndsWith('/'))
            {
                continue;
            }

            if ((flags & 1) != 0)
            {
                throw Invalid($"'{name}' is encrypted");
            }

            string packing = method switch
            {
                0 => GameInstallRules.PackingNone,
                8 => GameInstallRules.PackingDeflate,
                _ => throw Invalid($"'{name}' uses compression method {method}. Create the archive in 7-Zip as zip with the method Deflate, or with the level Store")
            };

            // The name and extra field of the local header can have other lengths than in the file table.
            byte[] localHeader = ReadAt(zip, local, 30);
            if (U32(localHeader, 0) != LocalSignature)
            {
                throw Invalid($"the data of '{name}' is not where the file table says");
            }

            entries.Add(new ZipIndexEntry(name, size, packed, local + 30 + U16(localHeader, 26) + U16(localHeader, 28), packing, U32(header, 16)));
        }

        return entries;
    }

    private static (long Offset, long Size, long Count) FindDirectory(Stream zip)
    {
        int tailLength = (int)Math.Min(zip.Length, EndLength + ushort.MaxValue);
        long tailStart = zip.Length - tailLength;
        byte[] tail = ReadAt(zip, tailStart, tailLength);
        for (int i = tailLength - EndLength; i >= 0; i--)
        {
            if (U32(tail, i) != EndSignature || i + EndLength + U16(tail, i + 20) != tailLength)
            {
                continue;
            }

            long endAt = tailStart + i;
            if (endAt >= 20 && ReadAt(zip, endAt - 20, 20) is var locator && U32(locator, 0) == Zip64LocatorSignature)
            {
                byte[] end64 = ReadAt(zip, I64(locator, 8), 56);
                return U32(end64, 0) == Zip64EndSignature
                    ? (I64(end64, 48), I64(end64, 40), I64(end64, 32))
                    : throw Invalid("its file table is damaged");
            }

            return (U32(tail, i + 16), U32(tail, i + 12), U16(tail, i + 10));
        }

        throw Invalid("it has no file table");
    }

    private static void ReadZip64Sizes(ReadOnlySpan<byte> extra, ref long size, ref long packed, ref long local)
    {
        while (extra.Length >= 4)
        {
            int length = U16(extra, 2);
            if (U16(extra, 0) == 1)
            {
                ReadOnlySpan<byte> values = extra.Slice(4, length);
                size = TakeIfMarked(size, ref values);
                packed = TakeIfMarked(packed, ref values);
                local = TakeIfMarked(local, ref values);
                return;
            }

            extra = extra[(4 + length)..];
        }
    }

    private static long TakeIfMarked(long value, ref ReadOnlySpan<byte> values)
    {
        if (value != uint.MaxValue)
        {
            return value;
        }

        long result = I64(values, 0);
        values = values[8..];
        return result;
    }

    private static byte[] ReadAt(Stream stream, long offset, int length)
    {
        var bytes = new byte[length];
        stream.Position = offset;
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static int U16(ReadOnlySpan<byte> bytes, int at) => BinaryPrimitives.ReadUInt16LittleEndian(bytes[at..]);

    private static uint U32(ReadOnlySpan<byte> bytes, int at) => BinaryPrimitives.ReadUInt32LittleEndian(bytes[at..]);

    private static long I64(ReadOnlySpan<byte> bytes, int at) => BinaryPrimitives.ReadInt64LittleEndian(bytes[at..]);

    private static ManifestVerificationException Invalid(string reason) => new($"This .zip can't be used: {reason}.");
}
