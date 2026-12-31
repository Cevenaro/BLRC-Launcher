using System.IO;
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

    private ModService Service() => new(Path.Combine(_root, "game"), _url.Replace("http", "ws") + "helper", Key.PublicKey);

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
