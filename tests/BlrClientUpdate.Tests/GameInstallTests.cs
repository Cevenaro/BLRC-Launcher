using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using BlrClientUpdate.Cli;
using BlrClientUpdate.Launcher;
using BlrClientUpdate.Protocol;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BlrClientUpdate.Tests;

/// <summary>The full-game installer, with a small fake game and a local web server that can misbehave.</summary>
public sealed class GameInstallTests : IAsyncLifetime
{
    private const string Exe = BlrConstants.StockExeRelativePath;
    private const string Big = "FoxGame/CookedPCConsole/Startup.upk";
    private const string OddName = "FoxGame/CookedPCConsole/English(US)/voice #1 50%.wem";
    private const string Config = "FoxGame/Config/PCConsole/Cooked/FoxGame.ini";
    private const string StockDlc = "FoxGame/DLC/PCConsole/HeavyMetal/Map.upk";
    private const string OtherDlc = "FoxGame/DLC/PCConsole/Deadlock/Map.upk";

    private readonly string _temp = Path.Combine(Path.GetTempPath(), $"blr-game-install-{Guid.NewGuid():N}");
    private readonly PublisherKeyFile _key = Ed25519Signing.GenerateKeyPair();
    private readonly Dictionary<string, byte[]> _game = CreateGame();
    private readonly StockExePin _pin;
    private readonly ConcurrentDictionary<string, byte[]> _hosted = new();
    private readonly ConcurrentQueue<string> _requests = new();
    private Func<HttpContext, Task<bool>>? _misbehave;
    private long _bytesSent;
    private WebApplication _server = null!;
    private string _url = string.Empty;

    public GameInstallTests()
        => _pin = new StockExePin(Exe, _game[Exe].Length, Sha256Helper.ComputeHex(_game[Exe]));

    private string Live => Path.Combine(_temp, "Live");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_temp);
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _server = builder.Build();
        _server.Run(ServeAsync);
        await _server.StartAsync();
        _url = _server.Urls.First();
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        Directory.Delete(_temp, recursive: true);
    }

    [Fact]
    public async Task Installer_IsSwitchedOff_AndSendsNothing()
    {
        Assert.False(GameInstallOptions.Current.Enabled);
        Assert.False(GameInstallOptions.Current.IsAvailable);

        using var service = CreateService(new GameInstallOptions(false, _url + "/list", [_url]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetListAsync());
        Assert.Empty(_requests);

        string settings = Path.Combine(_temp, "launcher.json");
        new LauncherSettingsService(settings).Save(new LauncherSettings());
        Assert.DoesNotContain("game_install", File.ReadAllText(settings));
    }

    [Fact]
    public async Task Updates_StillRefuseBlrExe_AndTheTwoSignedListsCannotBeSwapped()
    {
        Assert.False(AllowlistRules.IsAllowedManifestPath(Exe));
        Assert.Throws<AllowlistViolationException>(() => AllowlistRules.ResolveSafeDestination(Live, Exe));

        SignedGameInstallList game = SignedGameInstallList.Create((await HostZipAsync()).List, _key, _pin);
        Assert.ThrowsAny<ManifestVerificationException>(() => ManifestVerifier.ParseAndValidateManifestJson(game.SignedManifest));

        SignedReleaseEnvelope release = ManifestSerializer.CreateSignedEnvelope("v140-build-v1.0.0", [], _key);
        string asGame = JsonSerializer.Serialize(new SignedGameInstallList(release.SignedManifest, release.Signature), ProtocolJson.Options);
        Assert.Throws<ManifestVerificationException>(() => SignedGameInstallList.Verify(asGame, _key.PublicKey, _pin));
    }

    [Fact]
    public async Task List_WithAnotherKeyOrChangedText_IsRefused()
    {
        await HostZipAsync();
        string json = Encoding.UTF8.GetString(_hosted["/list"]);
        Assert.Equal(_game.Count, SignedGameInstallList.Verify(json, _key.PublicKey, _pin).Files.Count);
        Assert.Throws<SignatureVerificationException>(() => SignedGameInstallList.Verify(json, Ed25519Signing.GenerateKeyPair().PublicKey, _pin));
        Assert.Throws<SignatureVerificationException>(() => SignedGameInstallList.Verify(json.Replace("Startup.upk", "Startup.exe"), _key.PublicKey, _pin));
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("C:/Windows/x.dll")]
    [InlineData("/rooted.txt")]
    [InlineData("FoxGame\\x.upk")]
    [InlineData("FoxGame/NUL.txt")]
    [InlineData("FoxGame/what?.upk")]
    [InlineData("Binaries/Win32/dinput8.dll")]
    [InlineData("binaries/win32/BLR.INI")]
    [InlineData("Binaries/Win32/BLR.exe.before-x")]
    [InlineData(".blrc-install/done.txt")]
    public void List_RefusesPath(string path) => Assert.NotNull(GameInstallRules.FindPathProblem(path));

    [Fact]
    public async Task List_RefusesDuplicatesFolderClashesAndAMissingExe()
    {
        GameInstallList list = (await HostZipAsync()).List;
        GameFileEntry big = list.Files.Single(f => f.Path == Big);
        foreach (IReadOnlyList<GameFileEntry> files in new IReadOnlyList<GameFileEntry>[]
        {
            [.. list.Files, big with { Path = Big.ToUpperInvariant() }],
            [.. list.Files, big with { Path = Big + "/inner.upk" }],
            [.. list.Files.Where(static f => f.Path != Exe)],
            [.. list.Files.Where(static f => f.Path != Big), big with { Offset = long.MaxValue }],
            [.. list.Files.Where(static f => f.Path != Big), big with { Source = "../other" }],
            [.. list.Files.Where(static f => f.Path != Big), big with { Packing = "lzma" }]
        })
        {
            Assert.Throws<ManifestVerificationException>(() => GameInstallRules.Validate(list with { Files = files }, _pin));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Install_FromAnUnreliableServer_GivesTheExactGame(bool zip)
    {
        GameListResult hosted = zip ? await HostZipAsync() : await HostFolderAsync();
        Assert.Equal(["Binaries/Win32/dinput8.dll", "FoxGame/Logs/Launch.log"], hosted.LeftOut.Select(static p => p.Replace("Old Games/Live/", "")).Order());

        // Each file is first refused, then cut off half way, then redirected.
        var attempts = new ConcurrentDictionary<string, int>();
        _misbehave = async context =>
        {
            if (context.Request.Path.StartsWithSegments("/moved"))
            {
                return false;
            }

            long? end = context.Request.GetTypedHeaders().Range?.Ranges.Single().To;
            switch (attempts.AddOrUpdate($"{context.Request.Path} {end}", 1, static (_, n) => n + 1))
            {
                case 1:
                    context.Response.StatusCode = 503;
                    return true;
                case 2:
                    return await SendRangeAsync(context, cutOff: true);
                default:
                    context.Response.Redirect("/moved" + context.Request.Path.ToUriComponent());
                    return true;
            }
        };

        await RunAsync();
        AssertGameIsComplete();
        Assert.False(Directory.Exists(Path.Combine(Live, GameInstallRules.StateFolder)));
        Assert.Equal(GameFolderState.Game, GameInstallFolder.Examine(Live));
    }

    [Fact]
    public async Task Pause_KeepsProgress_AndResumeDownloadsOnlyTheRest()
    {
        GameInstallList list = (await HostZipAsync()).List;
        long total = list.Files.Sum(static f => f.PackedSize);
        using var pause = new CancellationTokenSource();
        var half = new SemaphoreSlim(0);
        _misbehave = async context =>
        {
            if (!IsRangeOf(context, list.Files.Single(static f => f.Path == Big)))
            {
                return false;
            }

            await SendRangeAsync(context, half: true);
            half.Release();
            await Task.Delay(Timeout.Infinite, context.RequestAborted).ContinueWith(static _ => { });
            return true;
        };

        Task run = RunAsync(ct: pause.Token);
        await half.WaitAsync(TimeSpan.FromSeconds(20));
        string part = new GameInstallFolder(Live).GetPartPath(list.Files.Single(static f => f.Path == Big));
        for (int i = 0; i < 200 && !(File.Exists(part) && new FileInfo(part).Length > 0); i++)
        {
            await Task.Delay(20);
        }

        pause.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.False(File.Exists(Path.Combine(Live, Exe)), "An unfinished install must not look like a game.");
        Assert.Equal(GameFolderState.Unfinished, GameInstallFolder.Examine(Live));
        Assert.True(new FileInfo(part).Length > 0);
        long kept = Directory.EnumerateFiles(Path.GetDirectoryName(part)!, "*.part").Sum(static f => new FileInfo(f).Length);

        _misbehave = null;
        long already = list.Files.Where(f => File.Exists(Path.Combine(Live, f.Path))).Sum(static f => f.PackedSize);
        Interlocked.Exchange(ref _bytesSent, 0);
        await RunAsync();
        AssertGameIsComplete();
        Assert.Equal(total - already - kept, Interlocked.Read(ref _bytesSent));
    }

    [Fact]
    public async Task Repair_DownloadsOnlyBrokenFiles_AndKeepsSettingsAndUpdates()
    {
        await HostZipAsync();
        await RunAsync();
        File.WriteAllText(Path.Combine(Live, Config), "my settings");
        File.WriteAllText(Path.Combine(Live, StockDlc), "newer map from a client update");
        File.WriteAllText(Path.Combine(Live, OtherDlc), "broken");
        File.WriteAllText(Path.Combine(Live, "Binaries/Win32/dinput8.dll"), "proxy");
        byte[] flipped = [.. _game[Big]];
        flipped[1000] ^= 1;
        File.WriteAllBytes(Path.Combine(Live, Big), flipped);
        File.Delete(Path.Combine(Live, Exe));

        GameInstallPlan plan = await RunAsync(updateFiles: new HashSet<string> { StockDlc });
        Assert.Equal(new[] { Exe, Big, OtherDlc }.Order(StringComparer.Ordinal), plan.Downloads.Select(static f => f.Path));
        Assert.Equal([StockDlc], plan.LeftAlone);
        Assert.Equal(_game[Big], File.ReadAllBytes(Path.Combine(Live, Big)));
        Assert.Equal("my settings", File.ReadAllText(Path.Combine(Live, Config)));
        Assert.Equal("newer map from a client update", File.ReadAllText(Path.Combine(Live, StockDlc)));
        Assert.Equal("proxy", File.ReadAllText(Path.Combine(Live, "Binaries/Win32/dinput8.dll")));

        // Without the update's file list, the repair can't tell a broken DLC file from an updated one.
        File.WriteAllText(Path.Combine(Live, OtherDlc), "broken");
        Assert.Equal([OtherDlc, StockDlc], (await RunAsync(updateFiles: null)).LeftAlone);
    }

    [Fact]
    public async Task DamagedSource_FallsBackToTheNextOne_AndNeverReachesTheGame()
    {
        await HostZipAsync();
        byte[] good = _hosted["/game.zip"];
        _hosted["/bad/game.zip"] = new byte[good.Length];
        await RunAsync(sources: [_url + "/bad", _url + "/gone", _url]);
        AssertGameIsComplete();

        Directory.Delete(Live, recursive: true);
        ClientUpdateException error = await Assert.ThrowsAsync<ClientUpdateException>(() => RunAsync(sources: [_url + "/bad"]));
        Assert.Contains("damaged", error.Message);
        Assert.False(File.Exists(Path.Combine(Live, Big)));
        error = await Assert.ThrowsAsync<ClientUpdateException>(() => RunAsync(sources: [_url + "/gone"]));
        Assert.Contains("404", error.Message);
    }

    [Fact]
    public async Task ServerWithoutPartialDownloads_IsRefusedForAZip_ButWorksForSingleFiles()
    {
        await HostZipAsync();
        _misbehave = async context =>
        {
            context.Request.Headers.Remove("Range");
            return await SendRangeAsync(context);
        };
        ClientUpdateException error = await Assert.ThrowsAsync<ClientUpdateException>(() => RunAsync());
        Assert.Contains("partial downloads", error.Message);

        Directory.Delete(Live, recursive: true);
        await HostFolderAsync();
        await RunAsync();
        AssertGameIsComplete();
    }

    [Fact]
    public async Task SilentServer_IsGivenUp_WithoutHanging()
    {
        await HostZipAsync();
        _misbehave = async context =>
        {
            if (context.Request.Path == "/list")
            {
                return false;
            }

            await Task.Delay(Timeout.Infinite, context.RequestAborted).ContinueWith(static _ => { });
            return true;
        };
        ClientUpdateException error = await Assert.ThrowsAsync<ClientUpdateException>(() => RunAsync(stall: TimeSpan.FromMilliseconds(100)));
        Assert.Contains("stopped answering", error.Message);
    }

    [Fact]
    public async Task Install_LeavesFoldersWithOtherFilesAlone()
    {
        await HostZipAsync();
        Directory.CreateDirectory(Live);
        File.WriteAllText(Path.Combine(Live, "holiday.jpg"), "x");
        Assert.Equal(GameFolderState.Other, GameInstallFolder.Examine(Live));
        Assert.Equal(GameFolderState.Other, GameInstallFolder.Examine(Path.GetPathRoot(Live)!));
        await Assert.ThrowsAsync<ClientUpdateException>(() => RunAsync());
        Assert.Equal(["holiday.jpg"], Directory.EnumerateFileSystemEntries(Live).Select(Path.GetFileName));
    }

    [Fact]
    public async Task InsecureAddress_IsRefused()
    {
        using var service = CreateService(new GameInstallOptions(true, "http://example.com/list", ["https://example.com"]));
        Assert.Contains("https", (await Assert.ThrowsAsync<ClientUpdateException>(() => service.GetListAsync())).Message);
    }

    [Fact]
    public async Task Zip_ThatIsDamagedOrWithoutTheGame_IsNotListed()
    {
        await HostZipAsync();
        string file = Path.Combine(_temp, "game.zip");
        byte[] zip = File.ReadAllBytes(file);
        ZipIndexEntry big;
        using (FileStream stream = File.OpenRead(file))
        {
            big = ZipIndex.Read(stream).Single(static e => e.Name.EndsWith("Startup.upk", StringComparison.Ordinal));
        }

        zip[big.Offset + 5000] ^= 1;
        File.WriteAllBytes(file, zip);
        await Assert.ThrowsAnyAsync<Exception>(() => GameListBuilder.FromZipAsync(file, _pin));

        File.WriteAllBytes(file, zip[..^30]);
        await Assert.ThrowsAsync<ManifestVerificationException>(() => GameListBuilder.FromZipAsync(file, _pin));

        File.Delete(file);
        using (ZipArchive empty = ZipFile.Open(file, ZipArchiveMode.Create))
        {
            empty.CreateEntry("readme.txt");
        }

        string key = Path.Combine(_temp, "key.json");
        Ed25519Signing.SaveKeyFile(key, _key);
        var errors = new StringWriter();
        Assert.Equal(1, await CliApp.RunAsync(["game-list", "--zip", file, "--out", Path.Combine(_temp, "out.json"), "--key", key], new StringWriter(), errors));
        Assert.Contains("BLR.exe exactly once", errors.ToString());
        Assert.False(File.Exists(Path.Combine(_temp, "out.json")));
    }

    private static Dictionary<string, byte[]> CreateGame()
    {
        var random = new Random(140);
        byte[] Bytes(int length)
        {
            var bytes = new byte[length];
            random.NextBytes(bytes);
            return bytes;
        }

        var game = new Dictionary<string, byte[]>
        {
            [Exe] = Bytes(50_000),
            [Big] = Bytes(3_000_000),
            [OddName] = Bytes(7_000),
            [Config] = Encoding.ASCII.GetBytes("[Engine]\r\n" + new string('a', 20_000)),
            [StockDlc] = Bytes(300_000),
            [OtherDlc] = Encoding.ASCII.GetBytes(new string('b', 400_000)),
            ["FoxGame/Logs/DO_NOT_DELETE.txt"] = []
        };
        for (int i = 0; i < 30; i++)
        {
            game[$"FoxGame/CookedPCConsole/English(US)/{i}.wem"] = Bytes(random.Next(1, 5_000));
        }

        return game;
    }

    private async Task<GameListResult> HostZipAsync()
    {
        string file = Path.Combine(_temp, "game.zip");
        using (ZipArchive zip = ZipFile.Open(file, ZipArchiveMode.Create))
        {
            zip.CreateEntry("Old Games/Live/FoxGame/");
            int number = 0;
            foreach ((string path, byte[] content) in _game.Append(new("Binaries/Win32/dinput8.dll", [1])).Append(new("FoxGame/Logs/Launch.log", [2])))
            {
                ZipArchiveEntry entry = zip.CreateEntry("Old Games/Live/" + path, number++ % 2 == 0 ? CompressionLevel.Optimal : CompressionLevel.NoCompression);
                using Stream stream = entry.Open();
                stream.Write(content);
            }
        }

        GameListResult result = await GameListBuilder.FromZipAsync(file, _pin);
        _hosted["/game.zip"] = File.ReadAllBytes(file);
        return HostList(result);
    }

    private async Task<GameListResult> HostFolderAsync()
    {
        string source = Path.Combine(_temp, "source");
        foreach ((string path, byte[] content) in _game.Append(new("Binaries/Win32/dinput8.dll", [1])).Append(new("FoxGame/Logs/Launch.log", [2])))
        {
            string file = Path.Combine(source, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllBytes(file, content);
            _hosted["/" + path] = content;
        }

        return HostList(await GameListBuilder.FromFolderAsync(source, _pin));
    }

    private GameListResult HostList(GameListResult result)
    {
        _hosted["/list"] = JsonSerializer.SerializeToUtf8Bytes(SignedGameInstallList.Create(result.List, _key, _pin), ProtocolJson.Options);
        return result;
    }

    private GameInstallService CreateService(GameInstallOptions options, TimeSpan? stall = null)
        => new(options, _key.PublicKey, _pin, retryDelay: TimeSpan.FromMilliseconds(1), stallTimeout: stall ?? TimeSpan.FromSeconds(20));

    private async Task<GameInstallPlan> RunAsync(
        IReadOnlySet<string>? updateFiles = null,
        IReadOnlyList<string>? sources = null,
        TimeSpan? stall = null,
        CancellationToken ct = default)
    {
        using GameInstallService service = CreateService(new GameInstallOptions(true, _url + "/list", sources ?? [_url]), stall);
        GameInstallList list = await service.GetListAsync(ct);
        GameInstallPlan plan = await service.PlanAsync(Live, list, updateFiles, ct: ct);
        await service.InstallAsync(Live, plan, ct: ct);
        return plan;
    }

    private void AssertGameIsComplete()
    {
        Assert.Equal(
            _game.Keys.Order(StringComparer.Ordinal),
            Directory.EnumerateFiles(Live, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(Live, f).Replace('\\', '/')).Order(StringComparer.Ordinal));
        foreach ((string path, byte[] content) in _game)
        {
            Assert.True(content.AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(Live, path))), path);
        }
    }

    private async Task ServeAsync(HttpContext context)
    {
        _requests.Enqueue(context.Request.Path);
        if (_misbehave is null || context.Request.Path == "/list" || !await _misbehave(context))
        {
            await SendRangeAsync(context);
        }
    }

    private static bool IsRangeOf(HttpContext context, GameFileEntry file)
        => context.Request.GetTypedHeaders().Range?.Ranges.Single().From is { } from && from >= file.Offset && from < file.Offset + file.PackedSize;

    private async Task<bool> SendRangeAsync(HttpContext context, bool cutOff = false, bool half = false)
    {
        string path = context.Request.Path.Value!;
        path = path.StartsWith("/moved/", StringComparison.Ordinal) ? path["/moved".Length..] : path;
        if (!_hosted.TryGetValue(path, out byte[]? content))
        {
            context.Response.StatusCode = 404;
            return true;
        }

        int from = 0;
        int length = content.Length;
        if (context.Request.GetTypedHeaders().Range?.Ranges.Single() is { } range)
        {
            from = (int)range.From!.Value;
            length = (int)range.To!.Value - from + 1;
            context.Response.StatusCode = 206;
            context.Response.Headers.ContentRange = $"bytes {from}-{from + length - 1}/{content.Length}";
        }

        context.Response.ContentLength = length;
        int send = cutOff || half ? length / 2 : length;
        await context.Response.Body.WriteAsync(content.AsMemory(from, send));
        await context.Response.Body.FlushAsync();
        Interlocked.Add(ref _bytesSent, path == "/list" ? 0 : send);
        if (cutOff)
        {
            context.Abort();
        }

        return true;
    }
}
