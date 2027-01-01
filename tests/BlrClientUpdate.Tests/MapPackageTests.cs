using System.IO;
using System.Security.Cryptography;
using System.Text;
using BlrClientUpdate.Protocol;
using Xunit;

namespace BlrClientUpdate.Tests;

public sealed class MapPackageTests
{
    /// <summary>A small v1.40 package with these objects. The parts of a path before the last one are packages.</summary>
    internal static byte[] Package(string tail, params (string Kind, string Path)[] objects) => Package(841, 0, tail, objects);

    private static byte[] Package(short version, int classMembers, string tail, params (string Kind, string Path)[] objects)
    {
        var names = new List<string>();
        var kinds = new List<string>();
        var exports = new List<(string Path, string Kind)>();
        foreach ((string kind, string path) in objects)
        {
            string[] parts = path.Split('.');
            for (int i = 1; i < parts.Length; i++)
            {
                string group = string.Join('.', parts[..i]);
                if (!exports.Any(e => e.Path == group))
                {
                    exports.Add((group, "Package"));
                }
            }

            exports.Add((path, kind));
        }

        int Name(string name)
        {
            if (!names.Contains(name))
            {
                names.Add(name);
            }

            return names.IndexOf(name);
        }

        foreach ((string path, string kind) in exports)
        {
            Name(path[(path.LastIndexOf('.') + 1)..]);
            Name(kind);
            if (kind != "Class" && !kinds.Contains(kind))
            {
                kinds.Add(kind);
            }
        }

        const int NameOffset = 200;
        int importOffset = NameOffset + names.Sum(static n => 4 + n.Length + 1 + 8);
        int exportOffset = importOffset + kinds.Count * 28;
        int dataOffset = exportOffset + exports.Count * 68;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.Latin1);
        void Text(string text)
        {
            writer.Write(text.Length + 1);
            writer.Write(Encoding.Latin1.GetBytes(text + '\0'));
        }

        writer.Write(0x9E2A83C1);
        writer.Write(version);
        writer.Write((short)2);
        writer.Write(dataOffset);
        Text("None");
        foreach (int value in new[] { 8, names.Count, NameOffset, exports.Count, exportOffset, kinds.Count, importOffset, 0 })
        {
            writer.Write(value);
        }

        writer.Write(new byte[NameOffset - stream.Position]);
        foreach (string name in names)
        {
            Text(name);
            writer.Write(0L);
        }

        foreach (string kind in kinds)
        {
            foreach (int value in new[] { 0, 0, 0, 0, 0, Name(kind), 0 })
            {
                writer.Write(value);
            }
        }

        foreach ((string path, string kind) in exports)
        {
            int dot = path.LastIndexOf('.');
            int outer = dot < 0 ? 0 : exports.FindIndex(e => e.Path == path[..dot]) + 1;
            foreach (int value in new[] { kind == "Class" ? 0 : -1 - kinds.IndexOf(kind), 0, outer, Name(path[(dot + 1)..]), 0, 0, 0, 0, 40, dataOffset, 1, 0 })
            {
                writer.Write(value);
            }

            writer.Write(new byte[20]);
        }

        foreach (int value in new[] { 0, 0, 0, 0, classMembers, 0, -1, -1, 0, 0 })
        {
            writer.Write(value);
        }

        writer.Write(Encoding.Latin1.GetBytes(tail));
        return stream.ToArray();
    }

    private static string? Problem(byte[] package)
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, package);
            return MapPackageCheck.FindProblem(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("StaticMesh", "MyKit.Walls.SM_Wall")]
    [InlineData("Texture2D", "WPN_AssaultRifle.Material.TX_Receivers_AR_3rd_dif")]
    [InlineData("Class", "FoxGameContent.FoxHeroPoseActorPlaceable")]
    [InlineData("Texture2D", "CH_Camos.Camo.TX_Camo_49_Dif")] // In the Search and Destroy part of SDK maps.
    public void Parts_of_a_map_are_allowed(string kind, string path) => Assert.Null(Problem(Package("", ("World", "TheWorld"), (kind, path))));

    [Theory]
    [InlineData("Class", "MyKit.Aimbot", "script code (MyKit.Aimbot)")]
    [InlineData("Function", "MyKit.Tick", "script code (MyKit.Tick)")]
    [InlineData("SeqAct_ConsoleCommand", "TheWorld.Cheat", "cannot contain this kind of object")]
    [InlineData("FoxWeapon_HardSuitHMG", "MyKit.Gun", "cannot contain this kind of object")]
    [InlineData("Texture2D", "WPN_AssaultRifle.Material.TX_Gold", "cannot change weapons")]
    [InlineData("Material", "ch_materials.MT_Glow", "cannot change weapons")]
    public void Everything_else_is_refused(string kind, string path, string reason)
        => Assert.Contains(reason, Problem(Package("", ("World", "TheWorld"), (kind, path))));

    [Fact]
    public void A_game_class_with_new_members_is_refused()
        => Assert.Contains("script code", Problem(Package(841, 1, "", ("Class", "FoxGameContent.FoxHeroPoseActorPlaceable"))));

    [Fact]
    public void Bad_packages_and_other_versions_are_refused()
    {
        byte[] package = Package("", ("World", "TheWorld"));
        Assert.Contains("not a valid package", Problem(Package(868, 0, "", ("World", "TheWorld"))));
        Assert.Contains("not a valid package", Problem(package[..^80]));
        Assert.Contains("not a valid package", Problem("text"u8.ToArray()));
    }

    [Fact]
    public void Lzo_data_is_decompressed()
    {
        byte[] output = new byte[16743];
        Lzo.Decompress(Convert.FromHexString("1641424344455100780800017778797a2005380000037477656e74792d6f6e65206c69746572616c7321212000000000000000000a020070712100000268656c6c6f0c0120000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000011800121400110000"), output);
        Assert.Equal("29dc722303679b14038ee76318b3b288b3ef3934678cec9abf450433be5284f6", Convert.ToHexStringLower(SHA256.HashData(output)));
        Assert.ThrowsAny<Exception>(() => Lzo.Decompress([0x40, 0xff, 0x11, 0, 0], new byte[8]));
    }
}
