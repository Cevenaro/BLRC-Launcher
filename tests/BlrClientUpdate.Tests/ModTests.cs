using System.IO;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using BlrClientUpdate.Cli;
using BlrClientUpdate.Launcher;
using BlrClientUpdate.P2P;
using BlrClientUpdate.Protocol;
using Xunit;

namespace BlrClientUpdate.Tests;

public sealed class ModTests : IDisposable
{
    private static readonly PublisherKeyFile Key = Ed25519Signing.GenerateKeyPair();

    private readonly string _root = Directory.CreateTempSubdirectory("blr-mods-").FullName;
    private readonly HttpListener _site = new();
    private readonly string _url;
    private readonly Dictionary<string, byte[]> _bucket = [];
    private readonly List<string> _asked = [];
    private string _list = "{}";

    public ModTests()
    {
        for (int port = 20000 + Environment.ProcessId % 20000; ; port++)
        {
            _site.Prefixes.Clear();
            _site.Prefixes.Add(_url = $"http://127.0.0.1:{port}/");
            try
            {
                _site.Start();
                break;
            }
            catch (HttpListenerException)
            {
                // The port is in use.
            }
        }

        _ = Task.Run(ServeAsync);
    }

    public void Dispose()
    {
        _site.Close();
        Directory.Delete(_root, recursive: true);
    }

    private async Task ServeAsync()
    {
        while (_site.IsListening)
        {
            HttpListenerContext context = await _site.GetContextAsync();
            string path = context.Request.Url!.AbsolutePath;
            byte[]? body = path == "/mods" ? Encoding.UTF8.GetBytes(_list) : _bucket.GetValueOrDefault(path[(path.LastIndexOf('/') + 1)..]);
            lock (_asked)
            {
                _asked.Add($"{context.Request.HttpMethod} {path}");
            }

            if (context.Request.HttpMethod == "PUT")
            {
                using var stored = new MemoryStream();
                await context.Request.InputStream.CopyToAsync(stored);
                string sha256 = Sha256Helper.ComputeHex(stored.ToArray());
                bool named = path.EndsWith("/files/" + sha256, StringComparison.Ordinal) && context.Request.Headers["x-amz-content-sha256"] == sha256;
                _bucket[sha256] = stored.ToArray();
                context.Response.StatusCode = named ? 200 : 400;
            }
            else if (body is null)
            {
                context.Response.StatusCode = 404;
            }
            else
            {
                context.Response.ContentLength64 = body.Length;
                if (context.Request.HttpMethod == "GET")
                {
                    await context.Response.OutputStream.WriteAsync(body);
                }
            }

            context.Response.Close();
        }
    }

    private string Bake(string map, string parent, string level = "level")
    {
        string folder = Directory.CreateDirectory(Path.Combine(_root, parent, map + "DLC")).FullName;
        File.WriteAllText(Path.Combine(folder, "FoxMapInfo.ini"),
            $"[{map} FoxDataProvider_MapInfo]\r\nFriendlyName={map}\r\nMapName={map}\r\n+BaseLevelStreamNames={map}\r\n" +
            $"+SupportedGameModes=TDM\r\n+SupportedGameModes=S+D\r\n\r\n[MapRefresh_{map}DLC FoxDLC_MapRefresh]\r\n");
        File.WriteAllBytes(Path.Combine(folder, $"{map}.upk"), MapPackageTests.Package(level + map, ("World", "TheWorld")));
        File.WriteAllText(Path.Combine(folder, $"BaseTextures_{map}.tfc"), "textures" + map);
        File.WriteAllText(Path.Combine(folder, $"{map}DLCScript_SF.upk"), "script");
        File.WriteAllText(Path.Combine(folder, "PCConsole-FoxGame.ini"), "settings");
        return folder;
    }

    private async Task<(int Exit, string Output, SignedMod? Signed)> PushAsync(string folder, string id, string version = "1.0.0")
    {
        string keyPath = Path.Combine(_root, "key.json"), result = Path.Combine(_root, id + version + ".signed.json");
        Ed25519Signing.SaveKeyFile(keyPath, Key);
        using var output = new StringWriter();
        int exit = await CliApp.RunAsync(
            ["mod-push", "--folder", folder, "--id", id, "--name", "Crossroads", "--version", version, "--author", "alice", "--key", keyPath, "--out", result],
            output, output, httpClient: null,
            name => name switch { "BLR_CU_R2_URL" => _url + "bucket", "BLR_CU_R2_KEY_ID" => "id", "BLR_CU_R2_SECRET" => "secret", _ => null });
        return (exit, output.ToString(), File.Exists(result) ? JsonSerializer.Deserialize<SignedMod>(File.ReadAllText(result), ProtocolJson.Options) : null);
    }

    private void List(params (SignedMod Signed, string Status)[] mods)
        => _list = JsonSerializer.Serialize(new
        {
            files_url = _url,
            mods = mods.Select(static m => new { number = 1, status = m.Status, signed_mod = m.Signed.Text, signature = m.Signed.Signature })
        }, ProtocolJson.Options);

    private ModService Service() => new(Path.Combine(_root, "game"), _url.Replace("http", "ws") + "helper", [Key.PublicKey]);

    private string Installed(string file) => Path.Combine(_root, "game", "Mods", "crossroads", "files", file);

    [Fact]
    public void R2_signature_matches_the_published_example()
        => Assert.EndsWith("Signature=fea454ca298b7da1c68078a5d1bdbfbbe0d65c699e0f91ac7a200a0136783543", R2Client.Authorization(
            "GET", new Uri("https://examplebucket.s3.amazonaws.com/?lifecycle="),
            "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", new DateTimeOffset(2013, 5, 24, 0, 0, 0, TimeSpan.Zero),
            "us-east-1", "AKIAIOSFODNN7EXAMPLE", "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY"));

    [Fact]
    public async Task Push_signs_only_the_map_files_and_uploads_each_file_once()
    {
        string folder = Bake("Crossroads", "bake");
        (int exit, string output, SignedMod? signed) = await PushAsync(folder, "crossroads");
        Assert.True(exit == 0, output);
        ModDescriptor mod = signed!.Verify([Key.PublicKey]);
        Assert.Equal(["FoxMapInfo.ini", "BaseTextures_Crossroads.tfc", "Crossroads.upk"], mod.Files.Select(static f => f.Path));
        Assert.Equal(["TDM", "SND"], mod.Maps.Single().Modes);
        Assert.DoesNotContain("MapRefresh", Encoding.UTF8.GetString(_bucket[mod.Files[0].Sha256]));
        Assert.All(mod.Files, f => Assert.Equal(f.Size, _bucket[f.Sha256].Length));
        _asked.Clear();
        await PushAsync(folder, "crossroads", "1.0.1");
        Assert.DoesNotContain(_asked, static a => a.StartsWith("PUT", StringComparison.Ordinal));

        File.WriteAllBytes(Path.Combine(folder, "Startup.upk"), MapPackageTests.Package("", ("Package", "Startup")));
        (exit, output, _) = await PushAsync(folder, "other");
        Assert.Equal(1, exit);
        Assert.Contains("must contain the name of the map", output);
    }

    [Fact]
    public async Task Push_takes_the_zip_of_the_website_and_tells_a_refused_map_from_trouble()
    {
        string folder = Bake("Crossroads", "bake"), zip = Path.Combine(_root, "upload.zip"), keyPath = Path.Combine(_root, "key.json");
        Ed25519Signing.SaveKeyFile(keyPath, Key);
        ZipFile.CreateFromDirectory(folder, zip, CompressionLevel.Fastest, includeBaseDirectory: true);
        async Task<(int Exit, string Error)> Run(string source, string path, string version, params string[] more)
        {
            using var error = new StringWriter();
            int exit = await CliApp.RunAsync(
                ["mod-push", source, path, "--id", "crossroads", "--name", "Crossroads", "--version", version, "--author", "alice", "--out", Path.Combine(_root, "zip.signed.json"), .. more],
                TextWriter.Null, error, httpClient: null,
                name => name switch { "BLR_CU_R2_URL" => _url + "bucket", "BLR_CU_R2_KEY_ID" => "id", "BLR_CU_R2_SECRET" => "secret", _ => null });
            return (exit, error.ToString());
        }

        Assert.Equal((0, ""), await Run("--zip", zip, "1.0.0", "--check"));
        Assert.Empty(_bucket);
        (int exit, string error) = await Run("--zip", zip, "1.0.0");
        Assert.Equal(2, exit);
        Assert.Contains("BLR_CU_MAP_KEY_PATH", error);
        Assert.Equal((0, ""), await Run("--zip", zip, "1.0.0", "--key", keyPath));
        SignedMod fromZip = JsonSerializer.Deserialize<SignedMod>(File.ReadAllText(Path.Combine(_root, "zip.signed.json")), ProtocolJson.Options)!;
        Assert.Equal((await PushAsync(folder, "crossroads")).Signed!.Verify([Key.PublicKey]).Files, fromZip.Verify([Key.PublicKey]).Files);

        Assert.Equal(1, (await Run("--zip", zip, "one point zero", "--check")).Exit);
        File.WriteAllText(zip, "not a zip");
        Assert.Equal(1, (await Run("--zip", zip, "1.0.0", "--check")).Exit);
        Assert.Equal(2, (await Run("--zip", zip + "x", "1.0.0", "--check")).Exit);
        Assert.Equal(2, (await Run("--zip", zip, "1.0.0", "--folder", folder, "--check")).Exit);
        Assert.Empty(Directory.EnumerateDirectories(Path.GetTempPath(), "blr-map-zip-*"));
    }

    [Fact]
    public async Task An_approved_map_cannot_replace_a_file_of_the_game()
    {
        List(((await PushAsync(Bake("Crossroads", "bake"), "crossroads")).Signed!, "approved"));
        string packages = Path.Combine(_root, "game", "FoxGame", "CookedPCConsole");
        Directory.CreateDirectory(packages);
        File.WriteAllText(Path.Combine(packages, "crossroads.upk"), "stock");
        ModService service = Service();
        await service.RefreshAsync();
        Assert.Contains("name of a game file", (await Assert.ThrowsAsync<ManifestVerificationException>(() => service.InstallAsync("crossroads"))).Message);
        Assert.False(File.Exists(Installed("Crossroads.upk")));
    }

    [Fact]
    public async Task Only_a_signed_list_and_the_approved_files_are_accepted()
    {
        SignedMod good = (await PushAsync(Bake("Crossroads", "bake"), "crossroads")).Signed!;
        ModFile level = good.Verify([Key.PublicKey]).Files[2];
        SignedMod changed = good with { Text = good.Text.Replace(level.Sha256, new string('9', 64)) };
        SignedMod stranger = SignedMod.Create(good.Verify([Key.PublicKey]), Ed25519Signing.GenerateKeyPair());
        ModService service = Service();
        foreach (SignedMod bad in (SignedMod[])[changed, stranger, stranger with { Signature = stranger.Signature with { PublicKey = Key.PublicKey, KeyFingerprint = "" } }])
        {
            List((bad, "approved"));
            await service.RefreshAsync();
            Assert.Empty(service.Listed);
        }

        List((good, "approved"));
        Assert.Contains("Not installed", (await service.FindProblemsAsync(["crossroads"])).Single());
        byte[] real = _bucket[level.Sha256];
        byte[] altered = [.. real];
        altered[^1] ^= 1;
        _bucket[level.Sha256] = altered;
        await Assert.ThrowsAsync<InvalidDataException>(() => service.InstallAsync("crossroads"));
        Assert.False(File.Exists(Installed("Crossroads.upk")));

        _bucket[level.Sha256] = real;
        await service.InstallAsync("crossroads");
        Assert.Empty(await service.FindProblemsAsync(["crossroads"]));
        Assert.Equal(ModState.Ready, (await service.InspectAsync()).Single().State);

        File.WriteAllBytes(Installed("Crossroads.upk"), altered);
        Assert.Contains("Crossroads.upk was changed", (await service.InspectAsync()).Single().Text);

        string descriptor = Path.Combine(_root, "game", "Mods", "crossroads", "mod.json");
        File.WriteAllText(descriptor, JsonSerializer.Serialize(changed, ProtocolJson.Options));
        Assert.Contains("signature is not valid", (await service.FindProblemsAsync(["crossroads"])).Single());
        await service.InstallAsync("crossroads");

        List((good, "blocked"));
        Assert.Contains("Blocked", (await service.FindProblemsAsync(["crossroads"])).Single());
        List();
        Assert.Contains("Not on the whitelist", (await service.FindProblemsAsync(["crossroads"])).Single());
        service.Remove("crossroads");
        Assert.Empty(await service.InspectAsync());
    }

    [Fact]
    public async Task An_update_downloads_only_the_changed_file()
    {
        SignedMod old = (await PushAsync(Bake("Crossroads", "bake"), "crossroads")).Signed!;
        SignedMod next = (await PushAsync(Bake("Crossroads", "bake2", "new level"), "crossroads", "1.1")).Signed!;
        ModService service = Service();
        List((old, "approved"));
        await service.RefreshAsync();
        await service.InstallAsync("crossroads");
        List((next, "approved"));
        Assert.Contains("Version 1.0.0 is installed, the server uses 1.1", (await service.FindProblemsAsync(["crossroads"])).Single());
        _asked.Clear();
        await service.InstallAsync("crossroads");
        Assert.Single(_asked);
        Assert.EndsWith("new levelCrossroads", File.ReadAllText(Installed("Crossroads.upk")));
        Assert.Empty(await service.FindProblemsAsync(["crossroads"]));
    }

    [Fact]
    public async Task Removal_of_a_mod_in_use_deletes_nothing()
    {
        List(((await PushAsync(Bake("Crossroads", "bake"), "crossroads")).Signed!, "approved"));
        ModService service = Service();
        await service.RefreshAsync();
        await service.InstallAsync("crossroads");
        using (new FileStream(Installed("Crossroads.upk"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.ThrowsAny<IOException>(() => service.Remove("crossroads"));
        }

        Assert.Equal(ModState.Ready, (await service.InspectAsync()).Single().State);
    }

    [Fact]
    public async Task A_hosted_match_uses_only_unchanged_mods_without_conflict()
    {
        SignedMod first = (await PushAsync(Bake("Crossroads", "bake"), "crossroads")).Signed!;
        SignedMod twin = (await PushAsync(Bake("Crossroads", "bake2", "other"), "crossroads-two")).Signed!;
        SignedMod other = (await PushAsync(Bake("Harbor", "bake"), "harbor")).Signed!;
        ModService service = Service();
        List((first, "approved"), (twin, "approved"), (other, "approved"));
        await service.RefreshAsync();
        foreach (string id in (string[])["crossroads", "crossroads-two", "harbor"])
        {
            await service.InstallAsync(id);
        }

        IReadOnlyList<ModDescriptor> menu = await service.ListForMenuAsync();
        Assert.Equal(["crossroads", "harbor"], menu.Select(static m => m.Id));
        Assert.Matches("^N\\|crossroads\\|Crossroads\nF\\|crossroads\\|FoxMapInfo.ini\\|[0-9]+\\|[0-9a-f]{64}\nN\\|harbor", ModService.MenuLines(menu));

        using (HostedMods open = await service.OpenAsync(["harbor", "crossroads"], default))
        {
            Assert.Equal([(31, "Harbor"), (32, "Crossroads")], open.Maps.Select(static m => (m.Index, m.Package)));
            Assert.ThrowsAny<IOException>(() => File.WriteAllText(Installed("Crossroads.upk"), "changed"));
        }

        File.AppendAllText(Installed("Crossroads.upk"), "changed");
        Assert.Contains("Crossroads.upk", (await Assert.ThrowsAsync<InvalidDataException>(() => service.OpenAsync(["harbor", "crossroads"], default))).Message);
        File.AppendAllText(Installed("FoxMapInfo.ini"), "changed");
        List((first, "approved"), (other, "blocked"));
        Assert.Empty(await service.ListForMenuAsync());
    }

    [Fact]
    public async Task Known_maps_that_were_copied_by_hand_move_to_the_mods()
    {
        List(((await PushAsync(Bake("Crossroads", "bake"), "crossroads")).Signed!, "approved"));
        string maps = Path.Combine("game", "FoxGame", "DLC", "PCConsole");
        string known = Bake("Crossroads", maps), own = Bake("MyMap", maps);
        ModService service = Service();
        await service.RefreshAsync();
        Assert.Equal(["Crossroads"], await service.MoveKnownMapsAsync());
        Assert.False(Directory.Exists(known));
        Assert.True(Directory.Exists(own));
        IReadOnlyList<InstalledMod> rows = await service.InspectAsync();
        Assert.Equal([ModState.Ready, ModState.Unverified], rows.Select(static r => r.State));
        Assert.Equal("MyMap", rows[1].Mod!.Name);

        Bake("Crossroads", maps, "own version ");
        Assert.Empty(await service.MoveKnownMapsAsync());
        Assert.Contains((await service.InspectAsync()), static r => r.Text.Contains("Conflict with Crossroads"));
    }

    [Fact]
    public async Task A_custom_map_with_more_than_a_map_is_refused()
    {
        List();
        string maps = Path.Combine("game", "FoxGame", "DLC", "PCConsole");
        string folder = Bake("MyMap", maps), package = Path.Combine(folder, "MyMap.upk");
        ModService service = Service();
        await service.RefreshAsync();
        Assert.Equal(ModState.Unverified, (await service.InspectAsync()).Single().State);

        File.WriteAllBytes(package, MapPackageTests.Package("", ("World", "TheWorld"), ("SkeletalMesh", "WPN_AssaultRifle.Mesh.SK_Gold")));
        InstalledMod row = (await service.InspectAsync()).Single();
        Assert.Equal(ModState.Refused, row.State);
        Assert.Contains("MyMap.upk contains WPN_AssaultRifle.Mesh.SK_Gold", row.Text);
        (int exit, string output, _) = await PushAsync(folder, "mymap");
        Assert.Equal(1, exit);
        Assert.Contains("A map cannot change weapons", output);

        File.WriteAllBytes(package, MapPackageTests.Package("", ("World", "TheWorld")));
        Directory.CreateDirectory(Path.Combine(_root, "game", "FoxGame", "CookedPCConsole"));
        File.WriteAllText(Path.Combine(_root, "game", "FoxGame", "CookedPCConsole", "MyMap.upk"), "game");
        Assert.Contains("name of a game file", (await service.InspectAsync()).Single().Text);
    }

    [Fact]
    public void The_id_of_a_custom_map_is_the_same_on_the_main_server()
        => Assert.Equal("local-6e92a9c61bc20ba2b3b6669810bc405e", ModRules.CustomId(
        [
            new ModFile("Mymap.upk", 100, new string('2', 64)),
            new ModFile("FoxMapInfo.ini", 545, new string('1', 64)),
            new ModFile("BaseTextures_Mymap.tfc", 200, new string('3', 64))
        ]));

    [Fact]
    public async Task A_custom_map_is_installed_only_when_the_player_trusts_it()
    {
        SignedMod approved = (await PushAsync(Bake("Crossroads", "bake"), "crossroads")).Signed!;
        List((approved, "approved"));
        ModService service = Service();
        await service.RefreshAsync();
        await service.InstallAsync("crossroads");
        string folder = Bake("MyMap", "own"), mods = Path.Combine(_root, "game", "Mods");

        Assert.Null(await service.AddCustomMapAsync(Path.Combine(folder, "FoxMapInfo.ini"), static _ => false));
        Assert.Equal(["crossroads"], (await service.ListForMenuAsync()).Select(static m => m.Id));

        ModDescriptor mod = (await service.AddCustomMapAsync(Path.Combine(folder, "FoxMapInfo.ini"), static m => m.Name == "MyMap"))!;
        Assert.Equal(["FoxMapInfo.ini", "BaseTextures_MyMap.tfc", "MyMap.upk"], mod.Files.Select(static f => f.Path));
        Assert.Equal([(ModState.Ready, "Crossroads"), (ModState.Unverified, "MyMap")], (await service.InspectAsync()).Select(static r => (r.State, r.Mod!.Name)));
        IReadOnlyList<ModDescriptor> menu = await service.ListForMenuAsync();
        Assert.Equal(["crossroads", mod.Id], menu.Select(static m => m.Id));
        Assert.Null(MenuMod.Of(menu[0]).Custom);
        Assert.Equal(mod.Id, ModRules.Parse(MenuMod.Of(menu[1]).Custom!).Id);
        Assert.Empty(await service.FindProblemsAsync([mod.Id, "crossroads"]));
        (await service.OpenAsync([mod.Id], default)).Dispose();

        string installed = Path.Combine(mods, mod.Id, "files", "BaseTextures_MyMap.tfc"), text = File.ReadAllText(installed);
        File.WriteAllText(installed, "T" + text[1..]);
        Assert.Contains("Add the map again", (await Assert.ThrowsAsync<InvalidDataException>(() => service.OpenAsync([mod.Id], default))).Message);
        Assert.Equal(ModState.Problem, (await service.InspectAsync())[1].State);
        await service.AddCustomMapAsync(Path.Combine(folder, "FoxMapInfo.ini"), static _ => true);
        Assert.Equal(ModState.Unverified, (await service.InspectAsync())[1].State);

        _site.Stop();
        Assert.Empty(await Service().FindProblemsAsync([mod.Id]));
        Assert.Equal([mod.Id], (await Service().ListForMenuAsync()).Select(static m => m.Id));
        Assert.Contains("Get the map from the player who made it", Assert.Single(await Service().FindProblemsAsync(["local-" + new string('0', 32)])));
        string descriptor = Path.Combine(mods, mod.Id, "mod.json");
        File.WriteAllText(descriptor, File.ReadAllText(descriptor).Replace("BaseTextures_MyMap.tfc", "BaseTextures_MyMap2.tfc"));
        Assert.Empty(await Service().ListForMenuAsync());
    }

    [Fact]
    public async Task A_custom_map_folder_made_by_hand_is_checked_too()
    {
        List();
        ModService service = Service();
        await service.RefreshAsync();
        ModDescriptor mod = (await service.AddCustomMapAsync(Path.Combine(Bake("MyMap", "own"), "FoxMapInfo.ini"), static _ => true))!;
        string mods = Path.Combine(_root, "game", "Mods");
        string Copy(string file, byte[] content)
        {
            ModFile[] files = [.. mod.Files.Select(f => f.Path == file ? new ModFile(file, content.Length, Sha256Helper.ComputeHex(content)) : f)];
            ModDescriptor copy = mod with { Id = ModRules.CustomId(files), Files = files };
            string folder = Path.Combine(mods, copy.Id, "files");
            Directory.CreateDirectory(folder);
            foreach (ModFile f in files)
            {
                File.Copy(Path.Combine(mods, mod.Id, "files", f.Path), Path.Combine(folder, f.Path));
            }

            File.WriteAllBytes(Path.Combine(folder, file), content);
            File.WriteAllText(Path.Combine(mods, copy.Id, "mod.json"), JsonSerializer.Serialize(copy, ProtocolJson.Options));
            return copy.Id;
        }

        string same = Copy("MyMap.upk", MapPackageTests.Package("", ("World", "TheWorld"))),
            script = Copy("MyMap.upk", MapPackageTests.Package("", ("World", "TheWorld"), ("Function", "MyMap.Start"))),
            settings = Copy("FoxMapInfo.ini", [.. File.ReadAllBytes(Path.Combine(mods, mod.Id, "files", "FoxMapInfo.ini")), .. "[Engine.Engine]\r\nX=1\r\n"u8]);
        Assert.Empty(await service.FindProblemsAsync([mod.Id, same]));
        Assert.Contains("Refused. MyMap.upk contains script code", Assert.Single(await service.FindProblemsAsync([script])));
        Assert.Contains("Refused. FoxMapInfo.ini contains more than a map list", Assert.Single(await service.FindProblemsAsync([settings])));
        Assert.DoesNotContain(await service.ListForMenuAsync(), m => m.Id == script || m.Id == settings);
        await Assert.ThrowsAsync<InvalidDataException>(() => service.OpenAsync([script], default));
    }

    [Fact]
    public async Task Another_version_of_a_custom_map_has_another_id()
    {
        List((((await PushAsync(Bake("Crossroads", "bake"), "crossroads")).Signed!), "approved"));
        ModService service = Service();
        await service.RefreshAsync();
        await service.InstallAsync("crossroads");
        Task<ModDescriptor?> Add(string folder) => service.AddCustomMapAsync(Path.Combine(folder, "FoxMapInfo.ini"), static _ => true);
        Assert.Contains("Download Crossroads", (await Assert.ThrowsAsync<InvalidDataException>(() => Add(Bake("Crossroads", "copy")))).Message);

        ModDescriptor first = (await Add(Bake("MyMap", "one")))!, second = (await Add(Bake("MyMap", "two", "new")))!, own = (await Add(Bake("Crossroads", "own", "own")))!;
        Assert.NotEqual(first.Id, second.Id);
        Assert.Empty(await service.FindProblemsAsync([first.Id, second.Id, own.Id]));
        IReadOnlyList<ModDescriptor> menu = await service.ListForMenuAsync();
        Assert.Equal(2, menu.Count);
        Assert.Equal("crossroads", menu[0].Id);
        Assert.Contains(await service.InspectAsync(), r => r.Id == own.Id && r.Text.Contains("Crossroads has the same file names"));
    }

    [Fact]
    public async Task A_zip_file_gives_only_the_files_of_one_map()
    {
        List();
        ModService service = Service();
        await service.RefreshAsync();
        string folder = Bake("MyMap", "own"), zip = Path.Combine(_root, "map.zip");
        void Pack(string parent, params (string Name, string Text)[] extra)
        {
            File.Delete(zip);
            using ZipArchive archive = ZipFile.Open(zip, ZipArchiveMode.Create);
            foreach (string file in Directory.EnumerateFiles(folder))
            {
                archive.CreateEntryFromFile(file, parent + Path.GetFileName(file));
            }

            foreach ((string name, string text) in extra)
            {
                using var writer = new StreamWriter(archive.CreateEntry(name).Open());
                writer.Write(text);
            }
        }

        Task<ModDescriptor?> Add(string path) => service.AddCustomMapAsync(path, static _ => true);
        async Task<string> Refused() => (await Assert.ThrowsAnyAsync<Exception>(() => Add(zip))).Message;

        string id = (await Add(Path.Combine(folder, "FoxMapInfo.ini")))!.Id;
        Pack("FoxGame/DLC/PCConsole/MyMapDLC/", ("MyMap.bat", "start"), ("FoxGame/DLC/PCConsole/MyMapDLC/readme.txt", "text"), ("../MyMap_X.upk", "x"), ("Binaries/MyMap_Y.upk", "y"));
        Assert.Equal(id, (await Add(zip))!.Id);
        Assert.Equal(3, Directory.GetFiles(Path.Combine(_root, "game", "Mods", id, "files")).Length);
        Assert.Empty(Directory.EnumerateFiles(_root, "MyMap_*.upk", SearchOption.AllDirectories));
        Pack("", ("other/FoxMapInfo.ini", ""));
        Assert.Contains("more than one map", await Refused());
        Pack("", ("My Map.upk", ""));
        Assert.Contains("'My Map.upk' is not allowed", await Refused());
        Pack("", ("MyMap_Gun.upk", "not a package"));
        Assert.Contains("MyMap_Gun.upk", await Refused());
        File.WriteAllText(zip, "not a zip");
        await Assert.ThrowsAsync<InvalidDataException>(() => Add(zip));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_root, "game", "Mods", ".download")));
        Assert.Contains("cannot start with", (await PushAsync(folder, id)).Output);
    }

    [Theory]
    [InlineData("""{"type":"menu_mods"}""", PipeMessageKind.MenuMods)]
    [InlineData("""{"type":"menu_mods","ids":[]}""", PipeMessageKind.Invalid)]
    public void The_question_for_the_create_menu_has_no_fields(string message, PipeMessageKind kind)
        => Assert.Equal(kind, LoginPipeServer.TryParseMessage(Encoding.UTF8.GetBytes(message)).Kind);

    [Theory]
    [InlineData("""{"type":"mods","ids":["a-1","b"]}""", true)]
    [InlineData("""{"type":"mods","ids":[]}""", true)]
    [InlineData("""{"type":"mods","ids":["../x"]}""", false)]
    [InlineData("""{"type":"mods","ids":[1]}""", false)]
    [InlineData("""{"type":"mods","ids":"a"}""", false)]
    [InlineData("""{"type":"mods","ids":[],"x":1}""", false)]
    public void The_question_of_the_game_is_checked(string message, bool valid)
        => Assert.Equal(valid ? PipeMessageKind.Mods : PipeMessageKind.Invalid, LoginPipeServer.TryParseMessage(Encoding.UTF8.GetBytes(message)).Kind);
}
