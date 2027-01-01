using System.IO;
using BlrClientUpdate.Launcher;
using BlrClientUpdate.Protocol;
using Xunit;

namespace BlrClientUpdate.Tests;

public sealed class ModRowTests
{
    private static ModDescriptor Mod(string id, string name, string description = "") => new(
        ModRules.Format, ModRules.MapKind, ModRules.Game, id, name, "1.0.0", "Dana", description,
        [new ModMap(name, name, name, ["DM", "SND"])], [new ModFile("FoxMapInfo.ini", 5 * 1024 * 1024, new string('0', 64))]);

    private static ListedMod Listed(string id, string name, bool approved = true) =>
        new(Mod(id, name), new SignedMod(string.Empty, null!), approved);

    private static CommunityMod OnSite(string title) => new(title, "From the site", "maps", "1.40", "Dana", "1.0.0", 0, $"/mods/{title}");

    [Fact]
    public void Server_and_site_entries_of_one_mod_are_one_row()
    {
        IReadOnlyList<ModRow> rows = ModRow.Build(
            [OnSite("bulwark"), OnSite("Red Dot")], [Listed("canyon", "Canyon"), Listed("bulwark", "Bulwark")],
            [new InstalledMod("canyon", Mod("canyon", "Canyon"), ModState.Ready, "Ready")]);

        Assert.Equal(["Bulwark", "Canyon", "Red Dot"], rows.Select(static r => r.Name));
        Assert.Equal(["Not installed", "Installed", "On the website only. The selected server does not offer it for the game yet."],
            rows.Select(static r => r.State));
        Assert.Equal(["Download", "Uninstall", "Download"], rows.Select(static r => r.ActionText));
        Assert.Equal([true, true, false], rows.Select(static r => r.CanAct));
        Assert.Equal(["/mods/bulwark", "", "/mods/Red Dot"], rows.Select(static r => r.Page));
        Assert.Equal("From the site (Map: DM, SND)", rows[0].Summary);
        Assert.Equal("5 MB", rows[0].Size);
    }

    [Fact]
    public void Installed_mods_with_a_problem_say_why_and_can_be_replaced_or_uninstalled()
    {
        IReadOnlyList<ModRow> rows = ModRow.Build([], [Listed("canyon", "Canyon"), Listed("blocked", "Blocked", approved: false)],
        [
            new InstalledMod("canyon", Mod("canyon", "Canyon"), ModState.Problem, "Version 0.9 is installed"),
            new InstalledMod("blocked", Mod("blocked", "Blocked"), ModState.Problem, "Blocked by the server"),
            new InstalledMod(string.Empty, null, ModState.Refused, "Refused", Path.Combine("DLC", "MyMap")),
            new InstalledMod(string.Empty, null, ModState.Refused, "Refused", Path.Combine("DLC", "Other"))
        ]);

        Assert.Equal(["Canyon", "Blocked", "MyMap", "Other"], rows.Select(static r => r.Name));
        Assert.Equal(["Download", "Uninstall", "Uninstall", "Uninstall"], rows.Select(static r => r.ActionText));
        Assert.All(rows, static r => Assert.True(r.CanAct));
        Assert.Equal(Path.Combine("DLC", "MyMap"), rows[2].Folder);
    }

    [Fact]
    public void A_released_website_mod_is_matched_by_its_id()
    {
        CommunityMod renamed = OnSite("Canyon Remastered") with { ModId = "canyon" };
        ModRow row = Assert.Single(ModRow.Build([renamed], [Listed("canyon", "Canyon")], []));
        Assert.Equal(("Canyon", "/mods/Canyon Remastered", true), (row.Name, row.Page, row.CanAct));

        CommunityMod namesake = OnSite("Canyon") with { ModId = "other-canyon" };
        Assert.Equal(2, ModRow.Build([namesake], [Listed("canyon", "Canyon")], []).Count);
    }

    [Fact]
    public void A_mod_that_the_selected_server_does_not_list_is_still_one_row()
    {
        ModRow row = Assert.Single(ModRow.Build(
            [OnSite("Canyon")], [], [new InstalledMod("canyon", Mod("canyon", "Canyon"), ModState.Ready, "Ready")], listLoaded: false));

        Assert.Equal(("Uninstall", "/mods/Canyon"), (row.ActionText, row.Page));
        Assert.Equal("Not available now.", Assert.Single(ModRow.Build([OnSite("Canyon")], [], [], listLoaded: false)).State);
    }

    [Fact]
    public void A_custom_map_shows_the_start_of_its_id_instead_of_a_version()
    {
        const string Id = ModRules.CustomPrefix + "0123456789abcdef0123456789abcdef";
        ModRow row = Assert.Single(ModRow.Build([], [], [new InstalledMod(Id, Mod(Id, "My map"), ModState.Unverified, "Unverified")]));

        Assert.Equal(("My map", "01234567", "", "Unverified"), (row.Name, row.Version, row.Author, row.State));
        Assert.Equal(("Uninstall", true), (row.ActionText, row.CanAct));
    }
}
