namespace BlrClientUpdate.P2P;

public sealed record MapInfo(int Index, string Provider, string Package, string Name);

public sealed record GameModeInfo(
    int Index,
    string Provider,
    string GameClass,
    string Abbreviation,
    string DisplayName);

/// <summary>
/// Map and game mode catalog matching BLR v1.40 <c>FoxDataStore_MenuItems</c> provider indices.
/// </summary>
public static class Catalog
{
    public const string EntryMap = "FoxEntry";

    public static IReadOnlyList<MapInfo> Maps { get; } =
    [
        new(0, "Offshore", "OffShore", "OffShore"),
        new(1, "Deadlock", "Deadlock", "Deadlock"),
        new(2, "Piledriver", "Piledriver1", "Piledriver"),
        new(3, "COMP_Piledriver", "COMP_Piledriver", "Competitive Piledriver"),
        new(4, "HeavyMetal", "HeavyMetal", "Heavy Metal"),
        new(5, "COMP_HeavyMetal", "COMP_HeavyMetal", "Competitive Heavy Metal"),
        new(6, "Vertigo", "Vertigo", "Vertigo"),
        new(7, "Containment", "Containment", "Containment"),
        new(8, "Vortex", "Vortex", "Vortex"),
        new(9, "HeloDeck", "HeloDeck", "HeloDeck"),
        new(10, "SeaPort", "SeaPort", "SeaPort"),
        new(11, "Nuken", "Nuken", "Nuken"),
        new(12, "COMP_Nuken", "COMP_Nuken", "Competitive Nuken"),
        new(13, "Decay", "Decay", "Decay"),
        new(14, "Evac", "Evac", "Evac"),
        new(15, "Trench", "Trench", "Trench"),
        new(16, "Metro", "Metro", "Metro"),
        new(17, "Centre", "Centre", "Centre"),
        new(18, "Shelter", "Shelter", "Shelter"),
        new(19, "Safehold", "Safehold", "Safehold"),
        new(20, "Deadlock_D", "Deadlock_dest", "Deadlock D"),
        new(21, "Piledriver_Dest", "Piledriver1_Dest", "Piledriver Destroyed"),
        new(22, "Dropzone", "Dropzone2", "Dropzone"),
        new(23, "Slumlord", "Slumlord", "Slumlord"),
        new(24, "Outpost", "Outpost", "Outpost"),
        new(25, "Convoy", "Convoy", "Convoy"),
        new(26, "Rig", "Rig", "Rig"),
        new(27, "Crashsite", "Crashsite", "Crashsite"),
        new(28, "DeathMetal", "DeathMetal", "DeathMetal"),
        new(29, "Lockdown", "Lockdown", "Lockdown"),
        new(30, "Terminus", "Terminus", "Terminus")
    ];

    public static IReadOnlyList<GameModeInfo> Modes { get; } =
    [
        new(0, "DeathMatch", "FoxGame.FoxGameMP_DM", "DM", "Deathmatch"),
        new(1, "TeamDeathMatch", "FoxGame.FoxGameMP_TDM", "TDM", "Team Deathmatch"),
        new(2, "ControlPoint", "FoxGame.FoxGameMP_CP", "CP", "Domination"),
        new(3, "KingOfTheHill", "FoxGame.FoxGameMP_TKOTH", "TKOTH", "King of the Hill"),
        new(4, "CaptureTheFlag", "FoxGame.FoxGameMP_CTF", "CTF", "Capture the Flag"),
        new(5, "CompetitiveTDM", "FoxGame.FoxGameMP_CTDM", "CTDM", "Competitive TDM"),
        new(6, "EyeOfTheStorm", "FoxGame.FoxGameMP_EOTS", "EOTS", "NetWar"),
        new(7, "Payload", "FoxGame.FoxGameMP_PL", "PL", "Siege (Payload)"),
        new(8, "KillConfirmed", "FoxGame.FoxGameMP_KC", "KC", "Kill Confirmed"),
        new(9, "Onslaught", "FoxGame.FoxGameMP_OS", "OS", "Onslaught (Co-op)"),
        new(10, "SearchAndDestroy", "FoxGame.FoxGameMP_SND", "SND", "Search & Destroy"),
        new(11, "LastTeamStanding", "FoxGame.FoxGameMP_LTS", "LTS", "Last Team Standing"),
        new(12, "LastManStanding", "FoxGame.FoxGameMP_LMS", "LMS", "Last Man Standing")
    ];

    private static readonly Dictionary<string, string> ModeAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["dom"] = "CP",
        ["domination"] = "CP",
        ["koth"] = "TKOTH",
        ["netwar"] = "EOTS",
        ["nw"] = "EOTS",
        ["eos"] = "EOTS",
        ["siege"] = "PL",
        ["s&d"] = "SND"
    };

    public static MapInfo? MapByIndex(int? index)
        => index is null ? null : Maps.FirstOrDefault(m => m.Index == index.Value);

    public static GameModeInfo? ModeByIndex(int? index)
        => index is null ? null : Modes.FirstOrDefault(g => g.Index == index.Value);

    public static MapInfo? FindMap(string? name)
    {
        string trimmed = (name ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }

        return Maps.FirstOrDefault(m =>
            trimmed.Equals(m.Package, StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals(m.Provider, StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals(m.Name, StringComparison.OrdinalIgnoreCase));
    }

    public static GameModeInfo? FindMode(string? name)
    {
        string trimmed = (name ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }

        if (ModeAliases.TryGetValue(trimmed, out string? alias))
        {
            trimmed = alias;
        }

        return Modes.FirstOrDefault(g =>
        {
            int dot = g.GameClass.LastIndexOf('.');
            string shortClass = dot >= 0 ? g.GameClass[(dot + 1)..] : g.GameClass;
            return trimmed.Equals(g.Abbreviation, StringComparison.OrdinalIgnoreCase) ||
                   trimmed.Equals(g.Provider, StringComparison.OrdinalIgnoreCase) ||
                   trimmed.Equals(g.DisplayName, StringComparison.OrdinalIgnoreCase) ||
                   trimmed.Equals(g.GameClass, StringComparison.OrdinalIgnoreCase) ||
                   trimmed.Equals(shortClass, StringComparison.OrdinalIgnoreCase);
        });
    }

    public static bool SameMap(string a, string b)
    {
        MapInfo? left = FindMap(a);
        MapInfo? right = FindMap(b);
        if (left is not null && right is not null)
        {
            return left.Package.Equals(right.Package, StringComparison.OrdinalIgnoreCase);
        }

        return a.Equals(b, StringComparison.OrdinalIgnoreCase);
    }
}
