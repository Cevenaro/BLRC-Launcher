using System.IO;
using System.IO.Compression;
using System.IO.Pipes;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BlrClientUpdate.Launcher;
using BlrClientUpdate.P2P;
using BlrClientUpdate.Protocol;
using Xunit;

namespace BlrClientUpdate.Tests;

/// <summary>The Community Node tab. The service itself is tested in the repository of the Community Node.</summary>
public sealed class NodeTests : IDisposable
{
    private const string Releases = "https://releases.test/list";
    private const string PackageName = "blrc-community-node-windows.zip";

    private readonly string _dir = Directory.CreateTempSubdirectory("blr-node-tests-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    // ---- Package ----

    [Fact]
    public async Task Package_IsTheNewestReleaseWithAWindowsPackage()
    {
        var github = new FakeWeb();
        github.Json(Releases, new object[]
        {
            Release("v1.9", "old"),
            Release("v1.11", "new"),
            Release("v1.12", "draft", draft: true),
            new { tag_name = "v1.13", draft = false, prerelease = false, assets = Array.Empty<object>() },
            Release("nightly", "no version")
        });
        github.Bytes("https://releases.test/v1.11", Encoding.ASCII.GetBytes("new"));
        using var packages = new NodePackageService(Releases, github);

        NodePackage? package = await packages.FindNewestAsync();

        Assert.Equal(new Version(1, 11, 0), package!.Version);
        string zip = Path.Combine(_dir, "node.zip");
        await packages.DownloadAsync(package, zip, null, CancellationToken.None);
        Assert.Equal("new", await File.ReadAllTextAsync(zip));
    }

    [Fact]
    public async Task Package_ThatDoesNotMatchTheReleaseIsNotKept()
    {
        var github = new FakeWeb();
        github.Json(Releases, new object[] { Release("v1.11", "new") });
        github.Bytes("https://releases.test/v1.11", Encoding.ASCII.GetBytes("bad"));
        using var packages = new NodePackageService(Releases, github);
        NodePackage? package = await packages.FindNewestAsync();

        string zip = Path.Combine(_dir, "node.zip");
        await Assert.ThrowsAsync<ClientUpdateException>(
            () => packages.DownloadAsync(package!, zip, null, CancellationToken.None));
        Assert.False(File.Exists(zip));
    }

    [Fact]
    public async Task Package_IsMissingWhileThereIsNoRelease()
    {
        var github = new FakeWeb();
        using var packages = new NodePackageService(Releases, github);
        Assert.Null(await packages.FindNewestAsync());
        github.Json(Releases, Array.Empty<object>());
        Assert.Null(await packages.FindNewestAsync());
    }

    [Theory]
    [InlineData("v1.10", 1, 10, 0)]
    [InlineData("v2.0.3", 2, 0, 3)]
    [InlineData("BLRC Community Node v1.10\n", 1, 10, 0)]
    public void Version_IsReadFromTagsAndFromThePackage(string text, int major, int minor, int build) =>
        Assert.Equal(new Version(major, minor, build), NodePackageService.ParseVersion(text));

    [Theory]
    [InlineData(null)]
    [InlineData("1.10")]
    [InlineData("v1.10-test")]
    public void Version_IsNullForAnythingElse(string? text) => Assert.Null(NodePackageService.ParseVersion(text));

    // ---- Installer ----

    [Fact]
    public void Installer_RefusesAPackageThatWasChangedAfterTheDownload()
    {
        string zip = Path.Combine(_dir, "node.zip");
        using (ZipArchive archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            using var writer = new StreamWriter(archive.CreateEntry("app/VERSION").Open());
            writer.Write("v1.10");
        }

        string hash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(zip)));
        string target = Path.Combine(_dir, "package");
        Assert.Throws<NodeSetupException>(() => NodeSetup.ExtractVerified(zip, new string('0', 64), target));
        Assert.False(Directory.Exists(target));
        NodeSetup.ExtractVerified(zip, hash, target);
        Assert.Equal("v1.10", File.ReadAllText(Path.Combine(target, "app", "VERSION")));
    }

    [Fact]
    public async Task Installer_ReportsItsStepsAndItsEnd()
    {
        var steps = new List<NodeSetupEvent>();
        NodeSetupRequest request = await TalkAsync(
            steps, """{"step":"copy","done":1,"total":2}""", """{"step":"start"}""", """{"ok":true,"port":5176}""");
        Assert.Equal("abc", request.SetupCode);
        Assert.Equal([new NodeSetupEvent("copy", 1, 2), new NodeSetupEvent("start")], steps);
    }

    [Theory]
    [InlineData("""{"error":"no space"}""", "no space")]
    [InlineData("""{"step":"copy"}""", "stopped before it was done")]
    [InlineData("not json", "stopped before it was done")]
    public async Task Installer_FailureHasAReason(string answer, string reason)
    {
        NodeSetupException ex = await Assert.ThrowsAsync<NodeSetupException>(() => TalkAsync([], answer));
        Assert.Contains(reason, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Installer_OnlyStartsWithItsOwnOption()
    {
        Assert.Equal("blrc-node-1", NodeSetup.GetPipeName(["--node-setup", "blrc-node-1"]));
        Assert.Null(NodeSetup.GetPipeName([]));
        Assert.Null(NodeSetup.GetPipeName(["--node-setup"]));
        Assert.Null(NodeSetup.GetPipeName(["--other", "blrc-node-1"]));
    }

    // ---- First setup ----

    [Fact]
    public async Task Panel_GetsTheOwnerAndTheSettings()
    {
        var node = new FakeWeb();
        node.Json("http://127.0.0.1:5176/api/health", new { name = "Mine", setup_complete = false, servers_running = 2, players_online = 5 });
        node.Json("http://127.0.0.1:5176/api/setup/owner", new { ok = true });
        node.Json("http://127.0.0.1:5176/api/settings", new { ok = true });
        node.Json("http://127.0.0.1:5176/api/onboarding", new { state = "waiting", code = "AB12", error = "", connected = true, locked = false });
        using var client = new NodePanelClient(new Uri("http://127.0.0.1:5176/"), node);

        NodeHealth? health = await client.GetHealthAsync();
        Assert.Equal(("Mine", false, 2, 5), (health!.Name, health.SetupComplete, health.ServersRunning, health.PlayersOnline));
        Assert.Null(health.Nat);
        await client.CreateOwnerAsync("code", "dana", "a long password");
        await client.SaveSettingsAsync(new NodeSettings("Mine", "AU", "203.0.113.5", 3, true));
        Assert.Equal("AB12", (await client.GetOnboardingAsync()).Code);

        Assert.Equal("""POST {"code":"code","username":"dana","password":"a long password"}""", node.Requests["/api/setup/owner"]);
        Assert.Equal("""PUT {"name":"Mine","region":"AU","public_host":"203.0.113.5","max_servers":3,"nat_enabled":true}""", node.Requests["/api/settings"]);
    }

    [Fact]
    public async Task Panel_SwitchesNatTraversal()
    {
        var node = new FakeWeb();
        node.Json("http://127.0.0.1:5176/api/health", new { name = "Mine", setup_complete = true, nat = new { enabled = true, supported = false, error = "", players = 0 } });
        node.Json("http://127.0.0.1:5176/api/settings", new { ok = true });
        using var client = new NodePanelClient(new Uri("http://127.0.0.1:5176/"), node);

        Assert.Equal(new NodeNat(true, false, ""), (await client.GetHealthAsync())!.Nat);
        await client.SetNatAsync(false);
        Assert.Equal("""PUT {"nat_enabled":false}""", node.Requests["/api/settings"]);
    }

    [Fact]
    public async Task Panel_PassesTheReasonOfTheNodeOn()
    {
        var node = new FakeWeb();
        node.Json("http://127.0.0.1:5176/api/setup/owner", new { detail = "That setup code is not right" }, HttpStatusCode.BadRequest);
        using var client = new NodePanelClient(new Uri("http://127.0.0.1:5176/"), node);

        NodePanelException ex = await Assert.ThrowsAsync<NodePanelException>(() => client.CreateOwnerAsync("x", "dana", "a long password"));
        Assert.Equal("That setup code is not right", ex.Message);
        Assert.Null(await client.GetHealthAsync());
    }

    [Theory]
    [InlineData("dana_7-x", "12345678", "12345678", true)]
    [InlineData("", "12345678", "12345678", false)]
    [InlineData("dana x", "12345678", "12345678", false)]
    [InlineData("dana", "1234567", "1234567", false)]
    [InlineData("dana", "12345678", "12345679", false)]
    public void Owner_HasTheRulesOfTheNode(string name, string password, string confirm, bool good) =>
        Assert.Equal(good, NodeView.OwnerProblem(name, password, confirm) is null);

    [Theory]
    [InlineData("203.0.113.5", true)]
    [InlineData("play.example.com", true)]
    [InlineData("", false)]
    [InlineData("http://play.example.com", false)]
    [InlineData("203.0.113.5:7777", false)]
    public void PublicHost_IsAPlainAddress(string host, bool good) =>
        Assert.Equal(good, NodeView.DetailsProblem("Mine", host) is null);

    [Theory]
    [InlineData("au-main.blr-au.com", "wss://au-main.blr-au.com/node")]
    [InlineData("main.example.com:9000", "wss://main.example.com/node")]
    [InlineData("127.0.0.1", "ws://127.0.0.1:9010/node")]
    public void MainServer_IsReachedLikeForPlayerHostedMatches(string server, string address) =>
        Assert.Equal(address, NodeView.MainAddress(server));

    // ---- Maps ----

    [Fact]
    public async Task Maps_AreCopiedWithoutTexturesAndSounds()
    {
        string live = Path.Combine(_dir, "Live"), home = Path.Combine(_dir, "node");
        string nodeMaps = Path.Combine(home, "client", "FoxGame", "DLC", "PCConsole");
        Write(live, "Tower/FoxMapInfo.ini", "Tower/maps/tower.fmap", "Tower/textures.tfc", "Tower/sound.bnk");
        Write(live, "Known/FoxMapInfo.ini", "Weapons/weapons.upk");
        Directory.CreateDirectory(Path.Combine(nodeMaps, "Known"));
        var node = new NodeInstallation(home);

        Assert.Equal(["Tower"], node.FindNewMaps(live).Select(static m => m.Name));
        await node.CopyMapsAsync(node.FindNewMaps(live));

        Assert.Empty(node.FindNewMaps(live));
        Assert.Equal(
            ["FoxMapInfo.ini", Path.Combine("maps", "tower.fmap")],
            Directory.EnumerateFiles(Path.Combine(nodeMaps, "Tower"), "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(Path.Combine(nodeMaps, "Tower"), f))
                .Order(StringComparer.Ordinal));
        Assert.Equal(2, Directory.GetDirectories(nodeMaps).Length);

        static void Write(string live, params string[] files)
        {
            foreach (string file in files)
            {
                string path = Path.Combine(live, "FoxGame", "DLC", "PCConsole", file);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, "x");
            }
        }
    }

    [Fact]
    public async Task Maps_OfTheModsTabAreCopiedAndReplaced()
    {
        string live = Path.Combine(_dir, "Live"), home = Path.Combine(_dir, "node");
        string nodeMaps = Path.Combine(home, "client", "FoxGame", "DLC", "PCConsole");
        string files = Path.Combine(live, "Mods", "tower", "files");
        string byHand = Path.Combine(nodeMaps, "TowerDLC");
        foreach (string folder in new[] { files, byHand, Path.Combine(live, "Mods", ".download", "other", "files") })
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "FoxMapInfo.ini"), folder == byHand ? "changed by hand" : "approved");
            File.WriteAllText(Path.Combine(folder, "Tower.upk"), "map");
        }

        File.WriteAllText(Path.Combine(files, "Tower.tfc"), "textures");
        var node = new NodeInstallation(home);

        NodeMap map = Assert.Single(node.FindNewMaps(live));
        Assert.Equal(("tower", "TowerDLC"), (map.Name, map.Target));
        await node.CopyMapsAsync([map]);
        Assert.Empty(node.FindNewMaps(live));
        Assert.Equal("approved", File.ReadAllText(Path.Combine(byHand, "FoxMapInfo.ini")));
        Assert.False(File.Exists(Path.Combine(byHand, "Tower.tfc")));
        Assert.Equal([byHand], Directory.GetDirectories(nodeMaps));

        File.WriteAllText(Path.Combine(files, "Tower.upk"), "a new version");
        await node.CopyMapsAsync(node.FindNewMaps(live));
        Assert.Equal("a new version", File.ReadAllText(Path.Combine(byHand, "Tower.upk")));
    }

    [Fact]
    public async Task Maps_ThatFailAreNotTriedAgainByThemselves()
    {
        string live = Path.Combine(_dir, "Live"), home = Path.Combine(_dir, "node");
        string nodeMaps = Path.Combine(home, "client", "FoxGame", "DLC", "PCConsole");
        Directory.CreateDirectory(nodeMaps);
        foreach (string id in new[] { "arena", "tower" })
        {
            string files = Path.Combine(live, "Mods", id, "files");
            Directory.CreateDirectory(files);
            File.WriteAllText(Path.Combine(files, "FoxMapInfo.ini"), "x");
            File.WriteAllText(Path.Combine(files, $"{id}.upk"), "map");
        }

        string blocker = Path.Combine(nodeMaps, "arena");
        File.WriteAllText(blocker, "a file where the folder belongs");
        var node = new NodeInstallation(home);

        Assert.NotEmpty(await node.TryCopyMapsAsync(node.FindUntriedMaps(live)));
        Assert.Equal(["arena"], node.FindNewMaps(live).Select(static m => m.Name));
        File.Delete(blocker);
        Assert.Empty(node.FindUntriedMaps(live));
        Assert.Empty(await node.TryCopyMapsAsync(node.FindNewMaps(live)));
        Assert.Empty(node.FindNewMaps(live));
    }

    [Fact]
    public void Installation_ReadsItsPageAndVersion()
    {
        var node = new NodeInstallation(_dir);
        Assert.Null(node.Page);
        Assert.Null(node.InstalledVersion);
        File.WriteAllText(Path.Combine(_dir, "service.json"), """{"service":"BLRCCommunityNode","port":5180}""");
        Directory.CreateDirectory(node.PackageFolder);
        File.WriteAllText(Path.Combine(node.PackageFolder, "VERSION"), "BLRC Community Node v1.10\n");
        Assert.Equal("http://127.0.0.1:5180/", node.Page!.AbsoluteUri);
        Assert.Equal(new Version(1, 10, 0), node.InstalledVersion);
    }

    // ---- Public address ----

    [Fact]
    public void Stun_ReadsThePublicAddress()
    {
        // The IPv4 example of RFC 5769, section 2.2: SOFTWARE, then XOR-MAPPED-ADDRESS with 192.0.2.1.
        byte[] response = Convert.FromHexString(
            "0101003c2112a442b7e7a701bc34d686fa87dfae" + "8022000b7465737420766563746f7220" + "002000080001a147e112a643");
        Assert.Equal(IPAddress.Parse("192.0.2.1"), StunClient.ReadMappedAddress(response));
        Assert.Null(StunClient.ReadMappedAddress(response.AsSpan(0, 40)));
        Assert.Null(StunClient.ReadMappedAddress(response.AsSpan(0, 20)));
    }

    // ---- Helpers ----

    private static object Release(string tag, string content, bool draft = false) => new
    {
        tag_name = tag,
        draft,
        prerelease = false,
        assets = new[]
        {
            new
            {
                name = PackageName,
                size = content.Length,
                digest = $"sha256:{Sha256Helper.ComputeHex(Encoding.ASCII.GetBytes(content))}",
                browser_download_url = $"https://releases.test/{tag}"
            }
        }
    };

    [Theory]
    [InlineData(NodeReset.Login, "config.toml", "data/node.key")]
    [InlineData(NodeReset.Everything)]
    public void Reset_DeletesTheLoginOrAllSettingsAndKeepsTheGame(NodeReset reset, params string[] kept)
    {
        string home = Directory.CreateTempSubdirectory("blr-node-reset-").FullName;
        try
        {
            string[] files = ["config.toml", "data/node.key", "data/panel.json", "client/BLR.exe", "package/VERSION"];
            foreach (string file in files)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(home, file))!);
                File.WriteAllText(Path.Combine(home, file), "x");
            }

            var node = new NodeInstallation(home);
            node.DeleteSettings(reset);
            node.DeleteSettings(reset);     // also when they are gone

            Assert.Equal(kept.Concat(["client/BLR.exe", "package/VERSION"]), files.Where(f => File.Exists(Path.Combine(home, f))));
        }
        finally
        {
            Directory.Delete(home, recursive: true);
        }
    }

    /// <summary>Plays the administrator part: reads the request, sends the lines and closes.</summary>
    private static async Task<NodeSetupRequest> TalkAsync(List<NodeSetupEvent> steps, params string[] answers)
    {
        string name = $"blrc-node-test-{Guid.NewGuid():N}";
        await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        Task<NodeSetupRequest> installer = Task.Run(async () =>
        {
            await using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(10_000);
            using var reader = new StreamReader(client, leaveOpen: true);
            string line = (await reader.ReadLineAsync())!;
            await client.WriteAsync(Encoding.UTF8.GetBytes(string.Concat(answers.Select(static a => a + "\n"))));
            if (OperatingSystem.IsWindows())
            {
                client.WaitForPipeDrain();
            }

            return JsonSerializer.Deserialize<NodeSetupRequest>(line, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        });
        await server.WaitForConnectionAsync();
        await NodeSetup.ExchangeAsync(
            server, new NodeSetupRequest(Uninstall: false, SetupCode: "abc"), new Steps(steps), CancellationToken.None);
        return await installer;
    }

    private sealed class Steps(List<NodeSetupEvent> steps) : IProgress<NodeSetupEvent>
    {
        public void Report(NodeSetupEvent value) => steps.Add(value);
    }

    private sealed class FakeWeb : HttpMessageHandler
    {
        private readonly Dictionary<string, (HttpStatusCode Status, byte[] Body)> _answers = [];

        public Dictionary<string, string> Requests { get; } = [];

        public void Json(string url, object body, HttpStatusCode status = HttpStatusCode.OK) =>
            _answers[url] = (status, JsonSerializer.SerializeToUtf8Bytes(body));

        public void Bytes(string url, byte[] body) => _answers[url] = (HttpStatusCode.OK, body);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(ct);
            Requests[request.RequestUri!.AbsolutePath] = $"{request.Method} {body}";
            return _answers.TryGetValue(request.RequestUri.AbsoluteUri, out var answer)
                ? new HttpResponseMessage(answer.Status) { Content = new ByteArrayContent(answer.Body) }
                : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new ByteArrayContent([]) };
        }
    }
}
