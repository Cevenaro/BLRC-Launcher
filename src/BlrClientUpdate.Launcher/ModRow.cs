using System.IO;
using BlrClientUpdate.Protocol;

namespace BlrClientUpdate.Launcher;

/// <summary>One row of the Mods tab.</summary>
/// <param name="Id">The mod on the list of the game server, or empty.</param>
/// <param name="Folder">The folder of a map that was copied by hand.</param>
/// <param name="Page">Path of the mod's page on the site, or empty.</param>
/// <param name="DownloadText">Text of the download button, or empty when there is nothing to download.</param>
public sealed record ModRow(
    string Name, string Summary, string Author, string Version, string Size, string State, string Colour,
    string Id = "", string Folder = "", string Page = "", string DownloadText = "", bool CanRemove = false)
{
    private const string Good = "#3DDC97", Bad = "#F87171", Warning = "#FF8A4F", Muted = "#A3B2B9";

    public bool CanDownload => DownloadText.Length > 0;

    public bool HasPage => Page.Length > 0;

    /// <summary>
    /// The mods of the game server, then what else is installed, then mods that only the site has. The site and the server
    /// don't share an id yet, so a mod gets its page by name.
    /// </summary>
    public static IReadOnlyList<ModRow> Build(
        IReadOnlyList<CommunityMod> site, IReadOnlyList<ListedMod> listed, IReadOnlyList<InstalledMod> installed)
    {
        var rows = new List<ModRow>();
        foreach (ModDescriptor mod in listed.Where(static m => m.Approved).Select(static m => m.Mod).OrderBy(static m => m.Name, StringComparer.OrdinalIgnoreCase))
        {
            InstalledMod? here = installed.FirstOrDefault(i => i.Id == mod.Id);
            ModRow row = Describe(mod, site.FirstOrDefault(s => SameName(s, mod)));
            rows.Add(here switch
            {
                null => row with { State = "Not installed", Colour = Muted, DownloadText = "Download" },
                { State: ModState.Ready } => row with { State = "Installed", Colour = Good, CanRemove = true },
                _ => row with { State = here.Text, Colour = Warning, DownloadText = "Download", CanRemove = true }
            });
        }

        foreach (InstalledMod other in installed.Where(i => rows.All(r => r.Id.Length == 0 || r.Id != i.Id)))
        {
            ModRow row = other.Mod is { } mod
                ? Describe(mod, null)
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
                CanRemove = true
            });
        }

        rows.AddRange(site.Where(s => !listed.Any(m => m.Approved && SameName(s, m.Mod))).Select(static s => new ModRow(
            s.Title, s.Summary, s.Author, s.Version, SizeText(s.Size), "Only on the website", Muted, Page: s.Page)));
        return rows;
    }

    private static bool SameName(CommunityMod site, ModDescriptor mod) =>
        string.Equals(site.Title.Trim(), mod.Name.Trim(), StringComparison.OrdinalIgnoreCase);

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
