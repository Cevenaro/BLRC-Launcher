using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BlrClientUpdate.P2P;

/// <summary>
/// Reads UE3 <c>GNames</c>, <c>GObjects</c>, property offsets, and bool masks out of a live BLR.exe v1.40 process
/// (C# port of <c>blr-node/blr_node/game/uobject.py</c>).
/// </summary>
public sealed class Ue3Names
{
    private readonly Win32Process _proc;
    private readonly Dictionary<int, string?> _cache = [];
    private byte[] _table = [];

    public Ue3Names(Win32Process proc) => _proc = proc;

    private void Load()
    {
        byte[] head = _proc.Read(BlrEnginePatcher.GNames, 8);
        if (head.Length < 8)
        {
            _table = [];
            return;
        }

        uint data = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(0, 4));
        int num = BinaryPrimitives.ReadInt32LittleEndian(head.AsSpan(4, 4));
        if (data == 0 || num <= 0 || num > 1_000_000)
        {
            _table = [];
            return;
        }

        _table = _proc.Read(data, num * 4);
    }

    public string? Get(int index)
    {
        if (_cache.TryGetValue(index, out string? cached))
        {
            return cached;
        }

        if (index < 0 || index >= _table.Length / 4)
        {
            Load();
            if (index < 0 || index >= _table.Length / 4)
            {
                return null;
            }
        }

        uint entry = BinaryPrimitives.ReadUInt32LittleEndian(_table.AsSpan(index * 4, 4));
        string? name = null;
        if (entry != 0)
        {
            byte[] raw = _proc.Read(entry, 0x50);
            if (raw.Length >= 0x10)
            {
                int flags = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(8, 4));
                ReadOnlySpan<byte> body = raw.AsSpan(0x10);
                if ((flags & 1) != 0)
                {
                    string wide = Encoding.Unicode.GetString(body);
                    int nul = wide.IndexOf('\0');
                    name = nul >= 0 ? wide[..nul] : wide;
                }
                else
                {
                    int nul = body.IndexOf((byte)0);
                    ReadOnlySpan<byte> slice = nul >= 0 ? body[..nul] : body;
                    name = Encoding.Latin1.GetString(slice);
                }
            }
        }

        _cache[index] = name;
        return name;
    }

    public Dictionary<string, int> Find(IEnumerable<string> wanted)
    {
        var set = new HashSet<string>(wanted, StringComparer.Ordinal);
        Load();
        var found = new Dictionary<string, int>(StringComparer.Ordinal);
        int count = _table.Length / 4;
        for (int i = 0; i < count; i++)
        {
            string? n = Get(i);
            if (n is not null && set.Contains(n) && !found.ContainsKey(n))
            {
                found[n] = i;
                if (found.Count == set.Count)
                {
                    break;
                }
            }
        }

        return found;
    }
}

public sealed class Ue3Objects
{
    public const uint OuterOffset = 0x28;
    public const uint NameOffset = 0x2C;
    public const uint ClassOffset = 0x34;
    public const uint PropertyOffsetField = 0x60;
    public const uint BoolMaskField = 0x70;

    private readonly Win32Process _proc;

    public Ue3Objects(Win32Process proc)
    {
        _proc = proc;
        Names = new Ue3Names(proc);
    }

    public Ue3Names Names { get; }

    public string GetName(uint obj)
        => obj == 0 ? string.Empty : (Names.Get(_proc.ReadI32(obj + NameOffset)) ?? string.Empty);

    public string GetClassName(uint obj)
        => obj == 0 ? string.Empty : GetName(_proc.ReadU32(obj + ClassOffset));

    public string GetOuterName(uint obj)
        => obj == 0 ? string.Empty : GetName(_proc.ReadU32(obj + OuterOffset));

    public uint[] GetAll()
    {
        byte[] head = _proc.Read(BlrEnginePatcher.GObjects, 8);
        if (head.Length < 8)
        {
            return [];
        }

        uint data = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(0, 4));
        int num = BinaryPrimitives.ReadInt32LittleEndian(head.AsSpan(4, 4));
        if (data == 0 || num <= 0 || num > 4_000_000)
        {
            return [];
        }

        byte[] raw = _proc.Read(data, num * 4);
        int count = raw.Length / 4;
        var list = new List<uint>(count);
        for (int i = 0; i < count; i++)
        {
            uint p = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(i * 4, 4));
            if (p != 0)
            {
                list.Add(p);
            }
        }

        return list.ToArray();
    }
}

public sealed class Ue3Layout
{
    public sealed record PropertySpec(string Owner, string Property, bool Required);

    public static IReadOnlyList<PropertySpec> Properties { get; } =
    [
        new("WorldInfo", "Game", true),
        new("WorldInfo", "GRI", true),
        new("WorldInfo", "NextSwitchCountdown", false),
        new("WorldInfo", "bTournamentMode", false),
        new("GameInfo", "AccessControl", true),
        new("GameInfo", "MaxPlayers", true),
        new("GameInfo", "OnlineSub", true),
        new("FoxGame", "bGameEnded", false),
        new("FoxGame", "bForceTournamentMode", false),
        new("GameReplicationInfo", "PRIArray", true),
        new("GameReplicationInfo", "bMatchIsOver", true),
        new("GameReplicationInfo", "Winner", true),
        new("GameReplicationInfo", "ElapsedTime", true),
        new("GameReplicationInfo", "RemainingTime", true),
        new("GameReplicationInfo", "TimeLimit", true),
        new("GameReplicationInfo", "GoalScore", true),
        new("GameReplicationInfo", "bMatchHasBegun", false),
        new("PlayerReplicationInfo", "PlayerName", true),
        new("PlayerReplicationInfo", "UniqueId", true),
        new("PlayerReplicationInfo", "PlayerID", true),
        new("PlayerReplicationInfo", "Score", true),
        new("PlayerReplicationInfo", "Deaths", true),
        new("PlayerReplicationInfo", "Kills", true),
        new("PlayerReplicationInfo", "Team", true),
        new("PlayerReplicationInfo", "bBot", true),
        new("PlayerReplicationInfo", "bOnlySpectator", false),
        new("PlayerReplicationInfo", "bIsInactive", false),
        new("PlayerReplicationInfo", "StartTime", false),
        new("FoxPRI", "Assists", false),
        new("FoxPRI", "TotalExperienceGainedThroughRounds", false),
        new("FoxPRI", "MatchEndExperience", false),
        new("FoxPRI", "BonusExperience", false),
        new("FoxPRI", "CurrentGamePoints", false),
        new("FoxPRI", "BonusGP", false),
        new("FoxPRI", "bOnWinningTeam", false),
        new("FoxPRI", "ScorePlacement", false),
        new("FoxPRI", "TotalKills", false),
        new("FoxPRI", "TotalDeaths", false),
        new("FoxPRI", "Suicides", false),
        new("FoxGRI", "FirstPlaceID", false),
        new("FoxGRI", "SecondPlaceID", false),
        new("FoxGRI", "ThirdPlaceID", false),
        new("FoxGRI", "PrivateMatchXPModifier", false),
        new("FoxGRI", "AntiCheatDisabledXPModifier", false),
        new("FoxGameMP_TDM", "WinningTeamIndex", false),
        new("Actor", "Owner", true),
        new("NetDriver", "ClientConnections", false),
        new("TeamInfo", "TeamIndex", true),
        new("FoxGRI", "MenuTimeRemaining", false),
        new("FoxGRI", "NextMapIndex", false),
        new("FoxGRI", "NextNextMapIndex", false),
        new("FoxGRI", "GameStatus", false),
        new("FoxGRI", "GameFlow", false),
        new("FoxGRI", "NextGameClass", false),
        new("FoxGRI", "MenuItemsDataStore", false),
        new("FoxDataStore_MenuItems", "MapProviders", false),
        new("FoxDataProvider_MapInfo", "MapName", false),
        new("WorldInfo", "StreamingLevels", false),
        new("LevelStreaming", "PackageName", false),
        new("FoxIntermission", "MinRequiredPlayersToStart", false),
        new("FoxIntermission", "PlayerWaitTimer", false),
        new("FoxIntermission", "bMatchCountdownStarted", false),
        new("Actor", "bNetDirty", false)
    ];

    public static IReadOnlyList<string> RequiredFunctions { get; } =
    [
        "RefreshDLC",
        "KickPlayer",
        "ReadBasicProfileForPlayer",
        "ProcessServerTravel",
        "DelayedBeginRoundEnd",
        "StartMatch",
        "EndGameLobby"
    ];

    public static IReadOnlyList<string> OptionalFunctions { get; } =
    [
        "RegisterServer",
        "UpdateCacheFromGameSettingsForInitGame",
        "UpdateCacheFromGameSettingsMidMatch",
        "InitializeSpawnTickets",
        "CheckBotCount",
        "GetGameSettings",
        "UpdateFromURL",
        "OnServerRulesUpdated",
        "LaunchIntermission"
    ];

    private readonly Dictionary<string, int[]> _offsets;
    private readonly Dictionary<string, int> _names;

    private Ue3Layout(Dictionary<string, int[]> offsets, Dictionary<string, int> names)
    {
        _offsets = offsets;
        _names = names;
    }

    public int? Off(string cls, string prop)
        => _offsets.TryGetValue($"{cls}.{prop}", out int[]? pair) && pair.Length >= 1 ? pair[0] : null;

    public uint Mask(string cls, string prop)
        => _offsets.TryGetValue($"{cls}.{prop}", out int[]? pair) && pair.Length >= 2 ? unchecked((uint)pair[1]) : 0u;

    public int GetFunctionName(string name)
        => _names.TryGetValue(name, out int idx) ? idx : 0;

    public bool TryGetFunctionName(string name, out int index)
        => _names.TryGetValue(name, out index);

    public static Ue3Layout Resolve(Win32Process proc, string cachePath)
    {
        string[] currentSearched = Properties.Select(static p => $"{p.Owner}.{p.Property}").OrderBy(static s => s, StringComparer.Ordinal).ToArray();
        var objects = new Ue3Objects(proc);
        string[] allFunctions = [.. RequiredFunctions, .. OptionalFunctions];

        if (File.Exists(cachePath))
        {
            try
            {
                LayoutCacheFile? cached = JsonSerializer.Deserialize<LayoutCacheFile>(File.ReadAllText(cachePath, Encoding.UTF8));
                if (cached?.Searched is not null &&
                    cached.Offsets is not null &&
                    cached.Searched.SequenceEqual(currentSearched, StringComparer.Ordinal) &&
                    Properties.Where(static p => p.Required).All(p => cached.Offsets.ContainsKey($"{p.Owner}.{p.Property}")))
                {
                    // FName indices can differ per boot; always resolve fresh.
                    Dictionary<string, int> freshNames = objects.Names.Find(allFunctions);
                    if (RequiredFunctions.All(freshNames.ContainsKey))
                    {
                        return new Ue3Layout(cached.Offsets, freshNames);
                    }
                }
            }
            catch
            {
                // Rescan on corrupt cache.
            }
        }

        Dictionary<string, int> wantedPropNames = objects.Names.Find(Properties.Select(static p => p.Property).Distinct(StringComparer.Ordinal));
        var byIndex = wantedPropNames.ToDictionary(static kv => kv.Value, static kv => kv.Key);
        var pairSet = Properties.Select(static p => (p.Owner, p.Property)).ToHashSet();
        var owners = new Dictionary<string, int[]>(StringComparer.Ordinal);

        foreach (uint obj in objects.GetAll())
        {
            int nameIdx = proc.ReadI32(obj + Ue3Objects.NameOffset);
            if (!byIndex.TryGetValue(nameIdx, out string? propName))
            {
                continue;
            }

            string owner = objects.GetOuterName(obj);
            if (pairSet.Contains((owner, propName)))
            {
                string kind = objects.GetClassName(obj);
                int mask = kind == "BoolProperty" ? proc.ReadI32(obj + Ue3Objects.BoolMaskField) : 0;
                int offset = proc.ReadI32(obj + Ue3Objects.PropertyOffsetField);
                owners[$"{owner}.{propName}"] = [offset, mask];
            }
        }

        string[] missingProps = Properties
            .Where(p => p.Required && !owners.ContainsKey($"{p.Owner}.{p.Property}"))
            .Select(static p => $"{p.Owner}.{p.Property}")
            .ToArray();
        if (missingProps.Length > 0)
        {
            throw new InvalidOperationException($"Required UE3 properties not found: {string.Join(", ", missingProps)}");
        }

        Dictionary<string, int> names = objects.Names.Find(allFunctions);
        string[] missingFns = RequiredFunctions.Where(f => !names.ContainsKey(f)).ToArray();
        if (missingFns.Length > 0)
        {
            throw new InvalidOperationException($"Required UE3 function names not found: {string.Join(", ", missingFns)}");
        }

        try
        {
            string? dir = Path.GetDirectoryName(cachePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string json = JsonSerializer.Serialize(
                new LayoutCacheFile
                {
                    Offsets = owners,
                    Names = names,
                    Searched = currentSearched
                },
                new JsonSerializerOptions { WriteIndented = true });
            string tmp = cachePath + ".tmp";
            File.WriteAllText(tmp, json, Encoding.UTF8);
            File.Move(tmp, cachePath, overwrite: true);
        }
        catch
        {
            // Cache write is best-effort.
        }

        return new Ue3Layout(owners, names);
    }

    private sealed class LayoutCacheFile
    {
        [JsonPropertyName("offsets")]
        public Dictionary<string, int[]>? Offsets { get; set; }

        [JsonPropertyName("names")]
        public Dictionary<string, int>? Names { get; set; }

        [JsonPropertyName("searched")]
        public string[]? Searched { get; set; }
    }
}
