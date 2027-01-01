using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using BlrClientUpdate.Cli;
using BlrClientUpdate.Launcher;
using BlrClientUpdate.Protocol;
using Xunit;

namespace BlrClientUpdate.Tests;

public sealed class BetaLauncherTests : IDisposable
{
    private const string Url = "http://updates.test";
    private const string OldMap = "FoxGame/DLC/PCConsole/Old/map.upk";
    private const string BetaMap = "FoxGame/DLC/PCConsole/Beta/map.upk";
    private const string BetaBank = "FoxGame/CookedPCConsole/SB_DLC_Beta.bnk";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"blr-beta-tests-{Guid.NewGuid():N}");
    private readonly string _live;
    private readonly StockExePin _pin;
    private readonly PublisherKeyFile _key = Ed25519Signing.GenerateKeyPair();
    private readonly FakeServer _server = new();

    public BetaLauncherTests()
    {
        _live = Path.Combine(_dir, "Live");
        byte[] exe = Encoding.ASCII.GetBytes("stock-exe");
        Write("Binaries/Win32/BLR.exe", "stock-exe");
        _pin = new StockExePin(BlrConstants.StockExeRelativePath, exe.Length, Sha256Helper.ComputeHex(exe));
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    // ---- Versions ----

    [Fact]
    public void ReleaseVersion_BetaIsItsOwnTrack()
    {
        ReleaseVersion beta = ReleaseVersion.Parse("v140-build-v1.1.0b");
        ReleaseVersion live = ReleaseVersion.Parse("v140-build-v1.1.0");
        Assert.True(beta.IsBeta);
        Assert.False(live.IsBeta);
        Assert.NotEqual(beta, live);
        Assert.True(beta < live);
        Assert.Equal("v140-build-v1.1.1b", beta.Next().Value);
        Assert.Equal("v140-build-v1.1.1", live.Next().Value);
    }

    [Theory]
    [InlineData("1.1.0-beta.1", "v1.1.0 BETA")]
    [InlineData("1.1.0-beta.2", "v1.1.0 BETA 2")]
    [InlineData("1.1.0", "v1.1.0")]
    public void LauncherVersion_ReadsAndShows(string text, string shown)
    {
        LauncherVersion version = LauncherVersion.Parse(text);
        Assert.Equal(text, version.ToString());
        Assert.Equal(shown, version.DisplayText);
    }

    [Fact]
    public void LauncherVersion_OrdersBetasBeforeTheFinalVersion()
    {
        string[] order = ["1.0.7", "1.1.0-beta.1", "1.1.0-beta.2", "1.1.0-beta.10", "1.1.0", "1.1.1-beta.1", "1.1.1"];
        Assert.Equal(order, Enumerable.Reverse(order).Select(LauncherVersion.Parse).Order().Select(static v => v.ToString()));
        foreach (string bad in new[] { "", "1.1", "1.1.0-beta", "1.1.0-beta.0", "1.1.0b", "v1.1.0", "1.1.0\n" })
        {
            Assert.False(LauncherVersion.TryParse(bad, out _));
        }
    }

    // ---- Settings next to launcher v1.0.7 ----

    [Fact]
    public void Settings_StartFromLauncher107_AndNeverChangeItsFile()
    {
        string live = Path.Combine(_dir, "launcher.json");
        const string V107 = """
            {
              "install": "A:\\Game\\Live",
              "update_url": "https://client-updates.blr-au.com",
              "publisher_key": "",
              "installed_release": "v140-build-v1.1.21",
              "args": "-windowed -ResX=1920",
              "selected": "Mine",
              "servers": [ { "name": "US / AU", "host": "au-main.blr-au.com" }, { "name": "Mine", "host": "10.0.0.1:9100" } ],
              "account": "player",
              "auto_stop_hosted_server_on_leave": true,
              "scope_fix_302": true,
              "scope_fix_scale": 0.65
            }
            """;
        File.WriteAllText(live, V107);
        string beta = Path.Combine(_dir, "launcher-beta.json");
        var service = new LauncherSettingsService(beta);

        LauncherSettings settings = service.Load();
        Assert.Equal(@"A:\Game\Live", settings.Install);
        Assert.Equal("-windowed -ResX=1920", settings.Args);
        Assert.Equal("Mine", settings.Selected);
        Assert.Equal(2, settings.Servers.Count);
        Assert.Equal("player", settings.Account);
        Assert.True(settings.AutoStopHostedServerOnLeave);
        Assert.True(settings.ScopeFix302);
        Assert.Equal(0.65, settings.ScopeFixScale);
        Assert.Equal(LauncherSettingsService.DefaultUpdateUrl, settings.UpdateUrl);
        Assert.Equal(string.Empty, settings.InstalledRelease);

        settings.Args = "-beta";
        service.Save(settings);
        Assert.Equal(V107, File.ReadAllText(live));
        Assert.Equal("-beta", service.Load().Args);
        Assert.DoesNotContain("update_url", File.ReadAllText(beta), StringComparison.Ordinal);
    }

    [Fact]
    public void Settings_TakeTheDefaultOf107AsUnchanged()
    {
        string path = Path.Combine(_dir, "own.json");
        File.WriteAllText(path, """{ "update_url": "https://client-updates.blr-au.com" }""");
        Assert.Equal(LauncherSettingsService.DefaultUpdateUrl, new LauncherSettingsService(path).Load().UpdateUrl);
        File.WriteAllText(path, """{ "update_url": "http://127.0.0.1:5120" }""");
        Assert.Equal("http://127.0.0.1:5120", new LauncherSettingsService(path).Load().UpdateUrl);
    }

    // ---- Beta releases in the game folder of the live launcher ----

    [Fact]
    public async Task BetaFiles_AreRemovedWhenTheLiveFilesComeBack()
    {
        Dictionary<string, string> live = new() { [BlrConstants.Dinput8RelativePath] = "live-dll", [OldMap] = "old-map" };
        using ClientPatchService service = CreatePatchService();
        await InstallAsync(service, "v140-build-v1.1.21", live, ReleaseTrack.Live);
        Assert.False(File.Exists(Path.Combine(_live, BetaFileRecord.FileName)));

        await InstallAsync(service, "v140-build-v1.1.0b", new(live)
        {
            [BlrConstants.Dinput8RelativePath] = "beta-dll",
            [BetaMap] = "beta-map",
            [BetaBank] = "beta-bank"
        }, ReleaseTrack.Beta);
        Assert.Equal("beta-dll", Read(BlrConstants.Dinput8RelativePath));
        Assert.Equal("beta-map", Read(BetaMap));

        // The next beta drops one file, which goes away with it.
        ClientCheckResult second = await InstallAsync(service, "v140-build-v1.1.1b", new(live)
        {
            [BlrConstants.Dinput8RelativePath] = "beta-dll-2",
            [BetaMap] = "beta-map-2"
        }, ReleaseTrack.Beta);
        Assert.Equal([BetaBank], second.LeftoverBetaFiles);
        Assert.False(File.Exists(FullPath(BetaBank)));

        ClientCheckResult back = await InstallAsync(service, "v140-build-v1.1.21", live, ReleaseTrack.Live);
        Assert.Equal([BetaMap], back.LeftoverBetaFiles);
        Assert.Equal("live-dll", Read(BlrConstants.Dinput8RelativePath));
        Assert.Equal("old-map", Read(OldMap));
        Assert.False(Directory.Exists(Path.GetDirectoryName(FullPath(BetaMap))));
        Assert.True(Directory.Exists(Path.Combine(_live, "FoxGame", "DLC", "PCConsole")));
        Assert.False(File.Exists(Path.Combine(_live, BetaFileRecord.FileName)));
    }

    [Fact]
    public async Task BetaFiles_KeepFilesThatTheBetaDidNotAddOrThatChangedLater()
    {
        using ClientPatchService service = CreatePatchService();
        Write("FoxGame/DLC/PCConsole/MyMod/mod.upk", "mine");
        Write(BetaBank, "was here before");
        await InstallAsync(service, "v140-build-v1.1.0b", new() { [BetaMap] = "beta-map", [BetaBank] = "beta-bank" }, ReleaseTrack.Beta);
        Write(BetaMap, "changed by the player");

        ClientCheckResult back = await InstallAsync(service, "v140-build-v1.1.21", new() { [OldMap] = "old-map" }, ReleaseTrack.Live);
        Assert.Empty(back.LeftoverBetaFiles);
        Assert.Equal("mine", Read("FoxGame/DLC/PCConsole/MyMod/mod.upk"));
        Assert.Equal("changed by the player", Read(BetaMap));
        Assert.True(File.Exists(FullPath(BetaBank)));
    }

    [Theory]
    [InlineData("v140-build-v1.1.21", ReleaseTrack.Beta)]
    [InlineData("v140-build-v1.1.0b", ReleaseTrack.Live)]
    public async Task Check_RefusesAReleaseOfTheOtherTrack(string version, ReleaseTrack track)
    {
        using ClientPatchService service = CreatePatchService();
        Publish(version, new() { [OldMap] = "x" });
        await Assert.ThrowsAsync<ClientUpdateException>(() => service.CheckForUpdatesAsync(Url, _live, _key.PublicKey, track));
        Assert.False(File.Exists(FullPath(OldMap)));
    }

    // ---- Updates of the launcher itself ----

    [Theory]
    [InlineData("1.1.0-beta.1", "1.1.0-beta.2", "1.1.0-beta.2")]
    [InlineData("1.1.0-beta.1", "1.1.0-beta.10,1.1.0-beta.9", "1.1.0-beta.10")]
    [InlineData("1.1.0-beta.2", "1.1.0,1.1.0-beta.3", "1.1.0")]
    [InlineData("1.1.0-beta.2", "1.1.0-beta.2,1.1.0-beta.1,1.0.8", null)]
    [InlineData("1.1.0", "1.2.0-beta.1,1.1.0", null)]
    [InlineData("1.1.0", "1.2.0-beta.1,1.1.1", "1.1.1")]
    public async Task LauncherUpdate_OffersTheNewestVersionOfItsChannel(string current, string published, string? offered)
    {
        PublishLaunchers([.. published.Split(',').Select(v => GitHubRelease(v, "new launcher"))]);
        using LauncherUpdateService service = CreateLauncherService(current);
        Assert.Equal(offered, (await service.CheckAsync())?.Version.ToString());
    }

    [Fact]
    public async Task LauncherUpdate_IgnoresReleasesItCannotUse()
    {
        using LauncherUpdateService service = CreateLauncherService("1.1.0-beta.1");
        Assert.Null(await service.CheckAsync());

        _server.Files["/releases"] = "{ not json"u8.ToArray();
        Assert.Null(await service.CheckAsync());

        PublishLaunchers(
            GitHubRelease("2.0.0", "x", draft: true),
            GitHubRelease("2.0.0", "x", name: "BLRC-Launcher-v2.0.0.exe"),
            GitHubRelease("2.0.0", "x", digest: null),
            GitHubRelease("2.0.0", "x", digest: "sha512:00"),
            GitHubRelease("2.0.0-rc.1", "x"),
            new { tag_name = "nightly", draft = false, prerelease = false });
        Assert.Null(await service.CheckAsync());

        // A live launcher also leaves out a live version that is still marked as a pre-release.
        PublishLaunchers(GitHubRelease("2.0.0", "x", prerelease: true));
        using LauncherUpdateService live = CreateLauncherService("1.1.0");
        Assert.Null(await live.CheckAsync());
    }

    [Fact]
    public async Task LauncherUpdate_IsOffWithoutAnAddress()
    {
        PublishLaunchers(GitHubRelease("9.0.0", "x"));
        using var service = new LauncherUpdateService(
            new LauncherUpdateOptions(string.Empty, LauncherVersion.Parse("1.1.0-beta.1")), _server);
        Assert.Null(await service.CheckAsync());
        Assert.Empty(_server.Requests);
    }

    [Fact]
    public async Task LauncherUpdate_KeepsADownloadOnlyWhenItMatches()
    {
        PublishLaunchers(GitHubRelease("1.1.0-beta.2", "new launcher"));
        using LauncherUpdateService service = CreateLauncherService("1.1.0-beta.1");
        LauncherRelease release = (await service.CheckAsync())!;
        string file = Path.Combine(_dir, "launcher.exe.new");
        await service.DownloadAsync(release, file);
        Assert.Equal("new launcher", File.ReadAllText(file));

        foreach (string bad in new[] { "bad launcher", "short", "new launcher and more" })
        {
            _server.Files["/download/1.1.0-beta.2"] = Encoding.UTF8.GetBytes(bad);
            await Assert.ThrowsAsync<ClientUpdateException>(() => service.DownloadAsync(release, file));
            Assert.False(File.Exists(file));
        }
    }

    [Fact]
    public async Task LauncherSwap_KeepsTheOldLauncherWhenTheNewOneDoesNotStart()
    {
        string program = Path.Combine(_dir, "launcher.exe");
        string download = LauncherSwap.GetDownloadPath(program);
        File.WriteAllText(program, "old");

        // No download: nothing changes.
        await Assert.ThrowsAsync<FileNotFoundException>(() => LauncherSwap.InstallAndStartAsync(program, download, _ => Task.FromResult<string?>(null)));
        Assert.Equal("old", File.ReadAllText(program));

        File.WriteAllText(download, "new");
        ClientUpdateException error = await Assert.ThrowsAsync<ClientUpdateException>(() => LauncherSwap.InstallAndStartAsync(
            program, download, path =>
            {
                Assert.Equal("new", File.ReadAllText(path));
                return Task.FromResult<string?>("It crashed.");
            }));
        Assert.Contains("It crashed.", error.Message, StringComparison.Ordinal);
        Assert.Equal("old", File.ReadAllText(program));
        Assert.False(File.Exists(download));

        File.WriteAllText(download, "new");
        await LauncherSwap.InstallAndStartAsync(program, download, _ => Task.FromResult<string?>(null));
        Assert.Equal("new", File.ReadAllText(program));
        await LauncherSwap.CleanUpAsync(program);
        Assert.Equal([program], Directory.GetFiles(_dir, "launcher.exe*"));
    }

    // ---- Helpers ----

    private ClientPatchService CreatePatchService() => new(new HttpClient(_server, disposeHandler: false), _pin);

    private LauncherUpdateService CreateLauncherService(string current)
        => new(new LauncherUpdateOptions(Url + "/releases", LauncherVersion.Parse(current)), _server);

    private async Task<ClientCheckResult> InstallAsync(
        ClientPatchService service,
        string version,
        Dictionary<string, string> files,
        ReleaseTrack track)
    {
        Publish(version, files);
        ClientCheckResult check = await service.CheckForUpdatesAsync(Url, _live, _key.PublicKey, track);
        Assert.True(check.NeedsUpdate);
        await service.ApplyDeltaUpdateAsync(Url, _live, check, _key.PublicKey);
        Assert.False((await service.CheckForUpdatesAsync(Url, _live, _key.PublicKey, track)).NeedsUpdate);
        return check;
    }

    private void Publish(string version, Dictionary<string, string> files)
    {
        var entries = new List<ManifestFileEntry>();
        foreach ((string path, string text) in files.OrderBy(static f => f.Key, StringComparer.Ordinal))
        {
            byte[] content = Encoding.UTF8.GetBytes(text);
            string sha256 = Sha256Helper.ComputeHex(content);
            _server.Files["/v1/blobs/" + sha256] = content;
            entries.Add(new ManifestFileEntry(path, content.Length, sha256));
        }

        _server.Files["/v1/manifest"] = JsonSerializer.SerializeToUtf8Bytes(
            ManifestSerializer.CreateSignedEnvelope(version: version, files: entries, publisherKey: _key, notes: ""), ProtocolJson.Options);
    }

    private void PublishLaunchers(params object[] releases)
        => _server.Files["/releases"] = JsonSerializer.SerializeToUtf8Bytes(releases);

    /// <summary>A release as GitHub lists it, with the program to download.</summary>
    private object GitHubRelease(
        string version,
        string content,
        bool draft = false,
        bool? prerelease = null,
        string? name = null,
        string? digest = "")
    {
        byte[] program = Encoding.UTF8.GetBytes(content);
        bool isBeta = version.Contains("-beta.", StringComparison.Ordinal);
        _server.Files["/download/" + version] = program;
        return new
        {
            tag_name = "v" + version,
            draft,
            prerelease = prerelease ?? isBeta,
            assets = new object[]
            {
                new { name = "SHA256SUMS.txt", size = 1, digest = (string?)null, browser_download_url = Url },
                new
                {
                    name = name ?? (isBeta ? "BLRC-Launcher-BETA.exe" : "BLRC-Launcher.exe"),
                    size = program.Length,
                    digest = digest?.Length == 0 ? "sha256:" + Sha256Helper.ComputeHex(program) : digest,
                    browser_download_url = $"{Url}/download/{version}"
                }
            }
        };
    }

    private string FullPath(string path) => Path.Combine(_live, path.Replace('/', Path.DirectorySeparatorChar));

    private string Read(string path) => File.ReadAllText(FullPath(path));

    private void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FullPath(path))!);
        File.WriteAllText(FullPath(path), text);
    }

    private sealed class FakeServer : HttpMessageHandler
    {
        public Dictionary<string, byte[]> Files { get; } = [];

        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri!.AbsolutePath;
            Requests.Add(path);
            return Task.FromResult(Files.TryGetValue(path, out byte[]? content)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        // Shared by several clients in one test.
        protected override void Dispose(bool disposing)
        {
        }
    }
}
