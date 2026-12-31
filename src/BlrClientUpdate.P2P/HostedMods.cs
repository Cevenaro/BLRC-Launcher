using BlrClientUpdate.Protocol;

namespace BlrClientUpdate.P2P;

public sealed record HostedMod(ModDescriptor Mod, string Folder);

/// <summary>The mods of one hosted match. The checked files stay open, so no other program can change them until <see cref="Dispose"/>.</summary>
public sealed class HostedMods(IReadOnlyList<HostedMod> mods, IReadOnlyList<Stream> files) : IDisposable
{
    public static HostedMods None { get; } = new([], []);

    public IReadOnlyList<HostedMod> Mods => mods;

    /// <summary>The maps in the order in which the game numbers them, after the maps of the game.</summary>
    public IReadOnlyList<MapInfo> Maps { get; } =
        [.. mods.SelectMany(static m => m.Mod.Maps).Select(static (map, i) => new MapInfo(Catalog.Maps.Count + i, map.Entry, map.Map, map.Name))];

    public void Dispose()
    {
        foreach (Stream file in files)
        {
            file.Dispose();
        }
    }
}
