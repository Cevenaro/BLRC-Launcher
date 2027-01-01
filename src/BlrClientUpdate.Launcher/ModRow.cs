using System.IO;
using BlrClientUpdate.Protocol;

namespace BlrClientUpdate.Launcher;

/// <summary>One row of the Mods tab.</summary>
/// <param name="Id">The mod on the list of the game server, or empty.</param>
/// <param name="Folder">The folder of a map that was copied by hand.</param>
/// <param name="Page">Path of the mod's page on the site, or empty.</param>
/// <param name="Installed">The first button uninstalls the mod instead of downloading it.</param>
/// <param name="CanAct">The first button works. The state says why it does not.</param>
public sealed record ModRow(
    string Name, string Summary, string Author, string Version, string Size, string State, string Colour,
    string Id = "", string Folder = "", string Page = "", bool Installed = false, bool CanAct = true)
{
    private const string Good = "#3DDC97", Bad = "#F87171", Warning = "#FF8A4F", Muted = "#A3B2B9";

    public string ActionText => Installed ? "Uninstall" : "Download";

    public bool HasPage => Page.Length > 0;

    /// <summary>
    /// The mods of the game server, then what else is installed, then mods that only the site has.
    /// </summary>
    /// <param name="listLoaded">False when the list of the game server could not be read.</param>
    public static IReadOnlyList<ModRow> Build(
        IReadOnlyList<CommunityMod> site, IReadOnlyList<ListedMod> listed, IReadOnlyList<InstalledMod> installed,
        bool listLoaded = true)
    {
        var rows = new List<ModRow>();
        foreach (ModDescriptor mod in listed.Where(static m => m.Approved).Select(static m => m.Mod).OrderBy(static m => m.Name, StringComparer.OrdinalIgnoreCase))
        {
            InstalledMod? here = installed.FirstOrDefault(i => i.Id == mod.Id);
            ModRow row = Describe(mod, site.FirstOrDefault(s => IsSame(s, mod)));
            rows.Add(here switch
            {
                null => row with { State = "Not installed", Colour = Muted },
                { State: ModState.Ready } => row with { State = "Installed", Colour = Good, Installed = true },
                _ => row with { State = here.Text, Colour = Warning }
            });
        }

        foreach (InstalledMod other in installed.Where(i => rows.All(r => r.Id.Length == 0 || r.Id != i.Id)))
        {
            ModRow row = other.Mod is { } mod
                ? Describe(mod, other.Folder is null && !ModRules.IsCustom(other.Id) ? site.FirstOrDefault(s => IsSame(s, mod)) : null)
                : new ModRow(other.Id, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty);
            rows.Add(row with
            {
                Name = other.Mod?.Name ?? (other.Folder is null ? other.Id : Path.GetFileName(other.Folder)),
                Id = other.Id,
                Folder = other.Folder ?? string.Empty,
                // Nobody signed a custom map, so its version and author say nothing. Players compare the start of its id.
                Version = other.Folder is not null ? string.Empty
                    : ModRules.IsCustom(other.Id) ? other.Id.Substring(ModRules.CustomPrefix.Length, 8) : row.Version,
                Author = other.Folder is null && !ModRules.IsCustom(other.Id) ? row.Author : string.Empty,
                State = other.Text,
                Colour = other.State == ModState.Refused ? Bad : Warning,
                Installed = true
            });
        }

        rows.AddRange(site.Where(s => rows.All(r => r.Page != s.Page)).ToList().Select(s => new ModRow(
            s.Title, s.Summary, s.Author, s.Version, SizeText(s.Size),
            listLoaded ? "On the website only. The selected server does not offer it for the game yet." : "Not available now.",
            Muted, Page: s.Page, CanAct: false)));
        return rows;
    }

    /// <summary>The site gives the id of a released mod. Without an id, the names must match.</summary>
    private static bool IsSame(CommunityMod site, ModDescriptor mod) => site.ModId is { Length: > 0 } id
        ? id == mod.Id
        : string.Equals(site.Title.Trim(), mod.Name.Trim(), StringComparison.OrdinalIgnoreCase);

    private static ModRow Describe(ModDescriptor mod, CommunityMod? site)
    {
        string modes = "Map: " + string.Join(", ", mod.Maps.SelectMany(static m => m.Modes).Distinct());
        string text = mod.Description.Length > 0 ? mod.Description : site?.Summary ?? string.Empty;
        return new ModRow(
            mod.Name, text.Length > 0 ? $"{text} ({modes})" : modes, mod.Author, mod.Version, SizeText(mod.Size),
            string.Empty, Muted, mod.Id, Page: site?.Page ?? string.Empty);
    }

    private static string SizeText(long bytes) => bytes <= 0 ? string.Empty : $"{Math.Max(1, bytes / 1048576.0):0} MB";
}
