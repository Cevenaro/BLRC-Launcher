using System.Buffers.Binary;
using System.Text;

namespace BlrClientUpdate.Protocol;

/// <summary>Checks that a cooked v1.40 package holds only parts of a map: no script code, weapons, characters or menus.</summary>
public static class MapPackageCheck
{
    private const uint Tag = 0x9E2A83C1;
    private const int PackageVersion = 841;
    private const uint LzoCompression = 2;
    private const int MaxTableEntries = 2_000_000;

    private static readonly Dictionary<string, HashSet<string>> Rules = ReadRules();

    /// <summary>Returns one sentence with the first thing that is not allowed, or null.</summary>
    public static string? FindProblem(string path)
    {
        string file = Path.GetFileName(path);
        try
        {
            using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return FindProblem(new PackageReader(stream)) is { } problem ? $"{file} {problem}" : null;
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or IndexOutOfRangeException or ArgumentException or OverflowException)
        {
            return $"{file} is not a valid package for v1.40.";
        }
    }

    private static string? FindProblem(PackageReader package)
    {
        for (int i = 1; i <= package.ExportCount; i++)
        {
            string kind = package.KindOf(i);
            string path = package.PathOf(i);
            if (kind == "Class")
            {
                if (!Rules["classes"].Contains(path) || package.ClassHasCode(i))
                {
                    return $"contains script code ({path}).";
                }

                continue;
            }

            if (kind is "Function" or "State" or "ScriptStruct" or "Enum" or "Const" or "TextBuffer")
            {
                return $"contains script code ({path}).";
            }

            if (!Rules["kinds"].Contains(kind))
            {
                return $"contains {path} ({kind}). A map cannot contain this kind of object.";
            }

            if (kind != "Package" && Rules["closed"].Contains(path.Split('.')[0]) && !Rules["objects"].Contains(package.PathOf(package.TopObjectOf(i))))
            {
                return $"contains {path}. A map cannot change weapons, characters or menus.";
            }
        }

        return null;
    }

    private static Dictionary<string, HashSet<string>> ReadRules()
    {
        using Stream stream = typeof(MapPackageCheck).Assembly.GetManifestResourceStream("MapPackageRules.txt")!;
        using var reader = new StreamReader(stream);
        var rules = new Dictionary<string, HashSet<string>>();
        HashSet<string> section = [];
        while (reader.ReadLine() is { } line)
        {
            if (line.StartsWith('['))
            {
                section = rules[line.Trim('[', ']')] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }
            else if (!line.StartsWith('#'))
            {
                section.Add(line);
            }
        }

        return rules;
    }

    private sealed record Export(int Class, int Outer, int Name, int Number, int Size, int Offset);

    private sealed record Import(int Outer, int Name, int Number);

    private sealed record Chunk(int Offset, int Size, int FileOffset);

    /// <summary>The name, import and export tables of a package. Decompresses only the parts that it reads.</summary>
    private sealed class PackageReader
    {
        private readonly Stream _stream;
        private readonly List<Chunk> _chunks = [];
        private readonly Dictionary<Chunk, byte[]> _open = [];
        private readonly string[] _names;
        private readonly Import[] _imports;
        private readonly Export[] _exports;
        private int _at;

        public PackageReader(Stream stream)
        {
            _stream = stream;
            Require(Int32() == unchecked((int)Tag));
            Require((Int32() & 0xffff) == PackageVersion);
            Int32();
            Text();
            Int32();
            int[] tables = Ints(6);
            _at += 4 + 12 + 4 + 16;
            int generations = Count();
            _at += 12 * generations + 8;
            uint compression = (uint)Int32();
            int chunks = Count();
            Require(chunks == 0 || compression == LzoCompression);
            var read = new List<Chunk>();
            for (int i = 0; i < chunks; i++)
            {
                int[] chunk = Ints(4);
                read.Add(new Chunk(chunk[0], chunk[1], chunk[2]));
            }

            _chunks.AddRange(read);

            _at = tables[1];
            _names = new string[Checked(tables[0])];
            for (int i = 0; i < _names.Length; i++)
            {
                _names[i] = Text();
                _at += 8;
            }

            _at = tables[5];
            _imports = new Import[Checked(tables[4])];
            for (int i = 0; i < _imports.Length; i++)
            {
                int[] import = Ints(7);
                _imports[i] = new Import(import[4], import[5], import[6]);
            }

            _at = tables[3];
            _exports = new Export[Checked(tables[2])];
            for (int i = 0; i < _exports.Length; i++)
            {
                int[] export = Ints(11);
                _exports[i] = new Export(export[0], export[2], export[3], export[4], export[8], export[9]);
                int netObjects = Count();
                _at += 4 * netObjects + 20;
            }
        }

        public int ExportCount => _exports.Length;

        public string KindOf(int export) => _exports[export - 1].Class is var kind and not 0 ? NameOf(kind) : "Class";

        public string PathOf(int reference)
        {
            var parts = new Stack<string>();
            for (int at = reference; at != 0; at = OuterOf(at))
            {
                Require(parts.Count < 64);
                parts.Push(NameOf(at));
            }

            return string.Join('.', parts);
        }

        /// <summary>The object that is directly in a package or in a group: the particle system for one of its modules.</summary>
        public int TopObjectOf(int export)
        {
            while (_exports[export - 1].Outer is var outer and > 0 && KindOf(outer) != "Package")
            {
                export = outer;
            }

            return export;
        }

        /// <summary>True when a class record has members or bytecode.</summary>
        public bool ClassHasCode(int export)
        {
            _at = _exports[export - 1].Offset;
            Require(_exports[export - 1].Size >= 40);
            int[] record = Ints(10);
            return record[4] != 0 || record[8] != 0 || record[9] != 0;
        }

        private int OuterOf(int reference) => reference > 0 ? _exports[reference - 1].Outer : _imports[-reference - 1].Outer;

        private string NameOf(int reference)
        {
            (int name, int number) = reference > 0
                ? (_exports[reference - 1].Name, _exports[reference - 1].Number)
                : (_imports[-reference - 1].Name, _imports[-reference - 1].Number);
            return number == 0 ? _names[name] : $"{_names[name]}_{number - 1}";
        }

        private int[] Ints(int count)
        {
            var values = new int[count];
            for (int i = 0; i < count; i++)
            {
                values[i] = Int32();
            }

            return values;
        }

        private int Int32() => BinaryPrimitives.ReadInt32LittleEndian(Read(4));

        private int Count() => Checked(Int32());

        private string Text()
        {
            int length = Int32();
            return length >= 0
                ? Encoding.Latin1.GetString(Read(Checked(length))).TrimEnd('\0')
                : Encoding.Unicode.GetString(Read(Checked(-length) * 2)).TrimEnd('\0');
        }

        private byte[] Read(int count)
        {
            Require(_at >= 0);
            byte[] data = new byte[count];
            for (int done = 0; done < count;)
            {
                int at = _at + done;
                Chunk? chunk = _chunks.Find(c => at >= c.Offset && at < c.Offset + c.Size);
                Require(_chunks.Count == 0 || chunk is not null);
                if (chunk is null)
                {
                    ReadFile(at, data.AsSpan(done));
                    break;
                }

                byte[] open = _open.TryGetValue(chunk, out byte[]? known) ? known : _open[chunk] = Decompress(chunk);
                int part = Math.Min(count - done, chunk.Offset + chunk.Size - at);
                open.AsSpan(at - chunk.Offset, part).CopyTo(data.AsSpan(done));
                done += part;
            }

            _at += count;
            return data;
        }

        private byte[] Decompress(Chunk chunk)
        {
            byte[] head = new byte[16];
            ReadFile(chunk.FileOffset, head);
            int block = Checked(BinaryPrimitives.ReadInt32LittleEndian(head.AsSpan(4)));
            Require(BinaryPrimitives.ReadUInt32LittleEndian(head) == Tag && block > 0 && chunk.Size is > 0 and <= 64 * 1024 * 1024 &&
                    BinaryPrimitives.ReadInt32LittleEndian(head.AsSpan(12)) == chunk.Size);
            byte[] sizes = new byte[(chunk.Size + block - 1) / block * 8];
            ReadFile(chunk.FileOffset + 16, sizes);
            byte[] data = new byte[chunk.Size];
            int from = chunk.FileOffset + 16 + sizes.Length;
            int to = 0;
            for (int i = 0; i < sizes.Length; i += 8)
            {
                byte[] packed = new byte[Checked(BinaryPrimitives.ReadInt32LittleEndian(sizes.AsSpan(i)))];
                int size = Checked(BinaryPrimitives.ReadInt32LittleEndian(sizes.AsSpan(i + 4)));
                ReadFile(from, packed);
                Lzo.Decompress(packed, data.AsSpan(to, size));
                from += packed.Length;
                to += size;
            }

            Require(to == data.Length);
            return data;
        }

        private void ReadFile(int offset, Span<byte> data)
        {
            Require(offset >= 0 && offset <= _stream.Length);
            _stream.Position = offset;
            _stream.ReadExactly(data);
        }

        private static int Checked(int count)
        {
            Require(count is >= 0 and <= MaxTableEntries);
            return count;
        }

        private static void Require(bool ok)
        {
            if (!ok)
            {
                throw new InvalidDataException();
            }
        }
    }
}
