using System.IO;
using System.Text;
using BlrClientUpdate.Launcher;
using BlrClientUpdate.Protocol;
using Xunit;

namespace BlrClientUpdate.Tests;

public sealed class LauncherTests : IDisposable
{
    private const string StockLiveEnvVar = "BLR_TEST_STOCK_LIVE";

    private readonly string _tempDir;

    public LauncherTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"blr-cu-launcher-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try
            {
                Directory.Delete(_tempDir, recursive: true);
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }
    }

    [Fact]
    public async Task VerifyAndSaveInstallAsync_RejectsWrongSizeOrWrongHashExe_WithoutCreatingOrModifyingLauncherJson()
    {
        string settingsPath = Path.Combine(_tempDir, "launcher.json");
        var settingsService = new LauncherSettingsService(settingsPath);
        var settings = settingsService.Load();

        // 1. Wrong size BLR.exe when launcher.json does not exist yet -> must not create launcher.json.
        string badLiveDir = Path.Combine(_tempDir, "BadLive");
        string badWin32Dir = Path.Combine(badLiveDir, "Binaries", "Win32");
        Directory.CreateDirectory(badWin32Dir);
        string badExePath = Path.Combine(badWin32Dir, "BLR.exe");
        await File.WriteAllBytesAsync(badExePath, [0x4D, 0x5A, 0x90, 0x00, 0x01, 0x02]);

        await Assert.ThrowsAsync<StockExeException>(
            () => settingsService.VerifyAndSaveInstallAsync(badExePath, settings));
        Assert.False(File.Exists(settingsPath));
        Assert.Equal(string.Empty, settings.Install);

        // 2. Wrong SHA-256 with matching expected byte count -> must not create launcher.json.
        byte[] customExeBytes = Encoding.ASCII.GetBytes("mock-stock-blr-exe-payload-v140");
        string validHash = Sha256Helper.ComputeHex(customExeBytes);
        string wrongHash = new('a', 64);
        await File.WriteAllBytesAsync(badExePath, customExeBytes);

        var wrongPin = new StockExePin(BlrConstants.StockExeRelativePath, customExeBytes.Length, wrongHash);
        await Assert.ThrowsAsync<StockExeException>(
            () => settingsService.VerifyAndSaveInstallAsync(badExePath, settings, stockExePin: wrongPin));
        Assert.False(File.Exists(settingsPath));

        // 3. Valid custom pin saves launcher.json cleanly.
        var matchingPin = new StockExePin(BlrConstants.StockExeRelativePath, customExeBytes.Length, validHash);
        string verifiedRoot = await settingsService.VerifyAndSaveInstallAsync(
            badExePath,
            settings,
            stockExePin: matchingPin);

        Assert.Equal(badLiveDir, verifiedRoot);
        Assert.True(File.Exists(settingsPath));
        string savedSnapshot = await File.ReadAllTextAsync(settingsPath, Encoding.UTF8);

        // 4. Subsequent failed verification against another bogus exe leaves existing launcher.json untouched!
        string bogusLive2 = Path.Combine(_tempDir, "BogusLive2");
        string bogusExe2 = Path.Combine(bogusLive2, "Binaries", "Win32", "BLR.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(bogusExe2)!);
        await File.WriteAllBytesAsync(bogusExe2, [0x00, 0x11, 0x22]);

        await Assert.ThrowsAsync<StockExeException>(
            () => settingsService.VerifyAndSaveInstallAsync(bogusExe2, settings));

        string afterFailedSnapshot = await File.ReadAllTextAsync(settingsPath, Encoding.UTF8);
        Assert.Equal(savedSnapshot, afterFailedSnapshot);
        Assert.Equal(badLiveDir, settings.Install);
    }

    [Fact]
    public async Task StockExeVerifier_RejectsNonBinariesWin32Hierarchy_AndVerifiesRealStockDepotIfPresent()
    {
        // BLR.exe directly in temp root (not inside Binaries\Win32\BLR.exe) must be rejected.
        string looseExe = Path.Combine(_tempDir, "BLR.exe");
        await File.WriteAllBytesAsync(looseExe, [0x4D, 0x5A]);
        Assert.Throws<StockExeException>(() => StockExeVerifier.VerifyStockExe(looseExe));

        string? optionalStockLive = Environment.GetEnvironmentVariable(StockLiveEnvVar);
        if (!string.IsNullOrWhiteSpace(optionalStockLive))
        {
            string realDepotExe = Path.Combine(optionalStockLive, "Binaries", "Win32", "BLR.exe");
            if (File.Exists(realDepotExe))
            {
                string settingsPath = Path.Combine(_tempDir, "real-depot-launcher.json");
                var settingsService = new LauncherSettingsService(settingsPath);
                var settings = settingsService.Load();

                string resolvedFromExe = await settingsService.VerifyAndSaveInstallAsync(realDepotExe, settings);
                Assert.Equal(Path.GetFullPath(optionalStockLive), resolvedFromExe);
                Assert.True(File.Exists(settingsPath));

                string resolvedFromDir = StockExeVerifier.VerifyStockExe(optionalStockLive);
                Assert.Equal(Path.GetFullPath(optionalStockLive), resolvedFromDir);
            }
        }
    }

    [Fact]
    public void LauncherSettingsService_StripsCredentialsFromArgs_AndNeverPersistsPasswords()
    {
        string dirtyArgs = "-windowed ?user=player1?password=SuperSecret123 -ResX=1920 ?PASSWORD=leak2 -ResY=1080 ?User=test";
        string stripped = LauncherSettingsService.StripCredentialTokens(dirtyArgs);
        Assert.Equal("-windowed -ResX=1920 -ResY=1080", stripped);

        string settingsPath = Path.Combine(_tempDir, "sanitized-launcher.json");
        var service = new LauncherSettingsService(settingsPath);
        var settings = new LauncherSettings
        {
            Install = @"C:\Games\BLR\Live",
            UpdateUrl = "https://updates.example.com/",
            Args = dirtyArgs,
            Account = "player1",
            Selected = "Localhost"
        };

        service.Save(settings);

        string diskJson = File.ReadAllText(settingsPath, Encoding.UTF8);
        Assert.DoesNotContain("SuperSecret123", diskJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("leak2", diskJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("password", diskJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("?user=", diskJson, StringComparison.OrdinalIgnoreCase);

        LauncherSettings reloaded = service.Load();
        Assert.Equal("https://updates.example.com", reloaded.UpdateUrl);
        Assert.Equal("-windowed -ResX=1920 -ResY=1080", reloaded.Args);
        Assert.Equal("player1", reloaded.Account);
        Assert.Equal("Localhost", reloaded.Selected);
        Assert.Equal(LauncherSettingsService.DefaultPublisherPublicKey, reloaded.EffectivePublisherKey);
    }

    [Fact]
    public void LauncherSettingsService_UsesLocalhostDefaults_AndAllowsOverridesOrOffline()
    {
        // 1. Fresh load with no launcher.json uses self-host localhost URL, Localhost server, and empty publisher key
        string settingsPath = Path.Combine(_tempDir, "defaults-launcher.json");
        var service = new LauncherSettingsService(settingsPath);
        LauncherSettings fresh = service.Load();
        Assert.Equal("http://127.0.0.1:5120", fresh.UpdateUrl);
        Assert.Equal(string.Empty, fresh.PublisherKey);
        Assert.Equal(string.Empty, fresh.EffectivePublisherKey);
        Assert.Equal("Localhost", fresh.Selected);
        ServerEntry onlyDefault = Assert.Single(fresh.Servers);
        Assert.Equal("Localhost", onlyDefault.Name);
        Assert.Equal("127.0.0.1", onlyDefault.Host);

        // 2. Explicit custom URL + custom publisher key override persist cleanly
        var customKey = Ed25519Signing.GenerateKeyPair();
        fresh.UpdateUrl = "https://updates.example.com/";
        fresh.PublisherKey = customKey.PublicKey;
        service.Save(fresh);

        LauncherSettings overridden = service.Load();
        Assert.Equal("https://updates.example.com", overridden.UpdateUrl);
        Assert.Equal(customKey.PublicKey, overridden.PublisherKey);
        Assert.Equal(customKey.PublicKey, overridden.EffectivePublisherKey);

        // 3. Explicit empty URL persists for offline-only play, while empty PublisherKey reverts to default
        overridden.UpdateUrl = "";
        overridden.PublisherKey = "";
        service.Save(overridden);

        LauncherSettings offline = service.Load();
        Assert.Equal(string.Empty, offline.UpdateUrl);
        Assert.Equal(LauncherSettingsService.DefaultPublisherPublicKey, offline.EffectivePublisherKey);
    }

    [Fact]
    public async Task ClientPatchService_ThrowsClearError_WhenNoPublisherKeyIsConfigured()
    {
        using var patchService = new ClientPatchService();
        ClientUpdateException ex = await Assert.ThrowsAsync<ClientUpdateException>(
            () => patchService.CheckForUpdatesAsync("http://127.0.0.1:5120", _tempDir, string.Empty));
        Assert.Contains("publisher public key", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Settings", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void GameLauncher_BuildsArgumentsCorrectly_WithAndWithoutProxyDll_AndCredentials()
    {
        string fakeLive = Path.Combine(_tempDir, "GameLive");
        string win32 = Path.Combine(fakeLive, "Binaries", "Win32");
        Directory.CreateDirectory(win32);

        Assert.False(GameLauncher.HasProxyDll(fakeLive));

        // 1. Without dinput8.dll and without credentials
        string noProxyNoCreds = GameLauncher.BuildLaunchArguments(
            hasProxyDll: false,
            serverTarget: "game.example.com",
            serverName: "Community Server",
            userArgs: "-windowed ?user=injected?password=bad");
        Assert.Equal("-windowed", noProxyNoCreds);

        // 2. Without dinput8.dll, WITH credentials
        string noProxyWithCreds = GameLauncher.BuildLaunchArguments(
            hasProxyDll: false,
            serverTarget: "127.0.0.1",
            serverName: "Localhost",
            userArgs: "-windowed",
            account: "player1",
            password: "MySecretPassword");
        Assert.Equal("?user=player1?password=MySecretPassword -windowed", noProxyWithCreds);

        // Create dinput8.dll
        File.WriteAllBytes(Path.Combine(win32, "dinput8.dll"), [0x4D, 0x5A]);
        Assert.True(GameLauncher.HasProxyDll(fakeLive));

        // 3. With dinput8.dll and without credentials (default port 9000)
        string proxyNoCreds = GameLauncher.BuildLaunchArguments(
            hasProxyDll: true,
            serverTarget: "game.example.com",
            serverName: "Community Server",
            userArgs: "-windowed");
        Assert.Equal("-windowed -Region=0 -serverurl=game.example.com -servername=\"Community Server\"", proxyNoCreds);

        // 4. With dinput8.dll, custom port, and full credentials
        string proxyCustomPortWithCreds = GameLauncher.BuildLaunchArguments(
            hasProxyDll: true,
            serverTarget: "127.0.0.1:19000",
            serverName: "Localhost",
            userArgs: "-windowed",
            account: " tester?\" ",
            password: " pass word?\" ");
        Assert.Equal(
            "?user=tester?password=password -windowed -Region=0 -serverurl=127.0.0.1 -authport=19000 -servername=\"Localhost\"",
            proxyCustomPortWithCreds);

        // 5. Partial credentials (account filled, password empty) -> no ?user=/?password= prepended
        string partialCreds = GameLauncher.BuildLaunchArguments(
            hasProxyDll: true,
            serverTarget: "127.0.0.1",
            serverName: "Localhost",
            userArgs: "-windowed",
            account: "tester",
            password: "");
        Assert.DoesNotContain("?user=", partialCreds, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("?password=", partialCreds, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("-windowed -Region=0 -serverurl=127.0.0.1 -servername=\"Localhost\"", partialCreds);
    }

    [Fact]
    public void GameLauncher_SplitHostPort_HandlesDefaultAndCustomPorts()
    {
        Assert.Equal(("game.example.com", 9000), GameLauncher.SplitHostPort("game.example.com"));
        Assert.Equal(("127.0.0.1", 19005), GameLauncher.SplitHostPort(" 127.0.0.1:19005 "));
        Assert.Equal(("", 9000), GameLauncher.SplitHostPort("   "));
    }

    [Fact]
    public void LauncherSettingsService_RejectsServerHostWithWhitespaceOrControlChars_AndGameLauncherTrimsTrailingBackslash()
    {
        string settingsPath = Path.Combine(_tempDir, "host-sanitize-launcher.json");
        var service = new LauncherSettingsService(settingsPath);
        var settings = new LauncherSettings
        {
            Selected = "Bad Space",
            Servers =
            [
                new ServerEntry("Bad Space", "127.0.0.1 -injected"),
                new ServerEntry("Bad Tab", "127.0.0.1\t-foo"),
                new ServerEntry("Bad Control", "127.0.0.1\r\n-bar"),
                new ServerEntry("Good Local", "127.0.0.1:9000")
            ]
        };

        service.Save(settings);
        LauncherSettings reloaded = service.Load();

        ServerEntry onlyValid = Assert.Single(reloaded.Servers);
        Assert.Equal("Good Local", onlyValid.Name);
        Assert.Equal("127.0.0.1:9000", onlyValid.Host);
        Assert.Equal("Good Local", reloaded.Selected);

        // Trailing backslashes in serverName must be trimmed so -servername="..." cannot escape closing quote.
        string args = GameLauncher.BuildLaunchArguments(
            hasProxyDll: true,
            serverTarget: "127.0.0.1",
            serverName: @"My Server\\",
            userArgs: "-windowed");
        Assert.Equal("-windowed -Region=0 -serverurl=127.0.0.1 -servername=\"My Server\"", args);

        string onlySlashesArgs = GameLauncher.BuildLaunchArguments(
            hasProxyDll: true,
            serverTarget: "127.0.0.1",
            serverName: @"\\\",
            userArgs: "-windowed");
        Assert.DoesNotContain("-servername=", onlySlashesArgs, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ClientPatchService_ApplyDeltaUpdateAsync_RejectsNullEnvelopeOrManifestMismatch_WhenDownloadsPending()
    {
        string liveDir = Path.Combine(_tempDir, "LiveNoEnvelope");
        string win32Dir = Path.Combine(liveDir, "Binaries", "Win32");
        Directory.CreateDirectory(win32Dir);
        byte[] mockExe = Encoding.ASCII.GetBytes("mock-stock-blr-exe-for-envelope-check");
        await File.WriteAllBytesAsync(Path.Combine(win32Dir, "BLR.exe"), mockExe);

        var pin = new StockExePin(BlrConstants.StockExeRelativePath, mockExe.Length, Sha256Helper.ComputeHex(mockExe));
        PublisherKeyFile keyPair = Ed25519Signing.GenerateKeyPair();
        string fakeHash = new('b', 64);

        using var patchService = new ClientPatchService(stockExePin: pin);

        // 1. Null Envelope with non-empty pending download list MUST throw ManifestVerificationException.
        var forgedNoEnvelope = new ClientCheckResult(
            Status: ClientCheckStatus.UpdateAvailable,
            Version: "v140-build-v1.0.1",
            Notes: string.Empty,
            Message: "Forged check result without envelope",
            Items:
            [
                new FileInspectionItem(
                    BlrConstants.Dinput8RelativePath,
                    128,
                    fakeHash,
                    BlrConstants.InstallModeEnforce,
                    FileInstallStatus.Missing,
                    NeedsDownload: true)
            ],
            NeedsUpdate: true,
            Envelope: null,
            Manifest: null);

        await Assert.ThrowsAsync<ManifestVerificationException>(
            () => patchService.ApplyDeltaUpdateAsync(
                "http://127.0.0.1:5120",
                liveDir,
                forgedNoEnvelope,
                keyPair.PublicKey));

        // 2. Valid signed Envelope, but tampered FileInspectionItem not matching manifest entry -> MUST throw.
        string validHash = new('c', 64);
        SignedReleaseEnvelope signedEnvelope = ManifestSerializer.CreateSignedEnvelope(
            version: "v140-build-v1.0.1",
            files: [new ManifestFileEntry(BlrConstants.Dinput8RelativePath, 128, validHash)],
            publisherKey: keyPair,
            notes: "Signed release");

        var tamperedItemResult = new ClientCheckResult(
            Status: ClientCheckStatus.UpdateAvailable,
            Version: "v140-build-v1.0.1",
            Notes: "Signed release",
            Message: "Tampered item hash",
            Items:
            [
                new FileInspectionItem(
                    BlrConstants.Dinput8RelativePath,
                    128,
                    fakeHash,
                    BlrConstants.InstallModeEnforce,
                    FileInstallStatus.Missing,
                    NeedsDownload: true)
            ],
            NeedsUpdate: true,
            Envelope: signedEnvelope,
            Manifest: null);

        await Assert.ThrowsAsync<ManifestVerificationException>(
            () => patchService.ApplyDeltaUpdateAsync(
                "http://127.0.0.1:5120",
                liveDir,
                tamperedItemResult,
                keyPair.PublicKey));
    }
}
