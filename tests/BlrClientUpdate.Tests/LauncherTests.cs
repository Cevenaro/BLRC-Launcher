using System.Globalization;
using System.IO;
using System.Text;
using BlrClientUpdate.Launcher;
using BlrClientUpdate.P2P;
using BlrClientUpdate.Protocol;
using Xunit;

namespace BlrClientUpdate.Tests;

public sealed class LauncherTests : IDisposable
{
    private static string? OptionalRealDepotLivePath => Environment.GetEnvironmentVariable("BLR_TEST_STOCK_LIVE");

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

        string? realDepotLive = OptionalRealDepotLivePath;
        if (!string.IsNullOrWhiteSpace(realDepotLive) && File.Exists(Path.Combine(realDepotLive, "Binaries", "Win32", "BLR.exe")))
        {
            string realDepotExe = Path.Combine(realDepotLive, "Binaries", "Win32", "BLR.exe");
            string settingsPath = Path.Combine(_tempDir, "real-depot-launcher.json");
            var settingsService = new LauncherSettingsService(settingsPath);
            var settings = settingsService.Load();

            string resolvedFromExe = await settingsService.VerifyAndSaveInstallAsync(realDepotExe, settings);
            Assert.Equal(Path.GetFullPath(realDepotLive), resolvedFromExe);
            Assert.True(File.Exists(settingsPath));

            string resolvedFromDir = StockExeVerifier.VerifyStockExe(realDepotLive);
            Assert.Equal(Path.GetFullPath(realDepotLive), resolvedFromDir);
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
            Install = @"A:\Games\BLR\Live",
            UpdateUrl = "https://client-updates.blr-au.com/",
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
        Assert.Equal(LauncherSettingsService.DefaultUpdateUrl, reloaded.UpdateUrl);
        Assert.Equal("-windowed -ResX=1920 -ResY=1080", reloaded.Args);
        Assert.Equal("player1", reloaded.Account);
        Assert.Equal("Localhost", reloaded.Selected);
        Assert.Equal(LauncherSettingsService.DefaultPublisherPublicKey, reloaded.EffectivePublisherKey);
    }

    [Fact]
    public void LauncherSettingsService_UsesBakedProductionDefaults_AndAllowsOverridesOrOffline()
    {
        // 1. Fresh load with no launcher.json uses baked production URL and publisher key
        string settingsPath = Path.Combine(_tempDir, "defaults-launcher.json");
        var service = new LauncherSettingsService(settingsPath);
        LauncherSettings fresh = service.Load();
        Assert.Equal(LauncherSettingsService.DefaultUpdateUrl, fresh.UpdateUrl);
        Assert.Equal(string.Empty, fresh.PublisherKey);
        Assert.Equal("We/s+4fIQf3EKDRKuCtg25pKtyoi6YP9gMNV8noCC1U=", fresh.EffectivePublisherKey);

        // 2. Explicit custom URL + custom publisher key override persist cleanly
        var customKey = Ed25519Signing.GenerateKeyPair();
        fresh.UpdateUrl = "http://127.0.0.1:5120/";
        fresh.PublisherKey = customKey.PublicKey;
        string mapKey = Ed25519Signing.GenerateKeyPair().PublicKey;
        fresh.MapKey = mapKey;
        service.Save(fresh);
        Assert.Equal(mapKey, fresh.MapKey);

        LauncherSettings overridden = service.Load();
        Assert.Equal("http://127.0.0.1:5120", overridden.UpdateUrl);
        Assert.Equal(customKey.PublicKey, overridden.PublisherKey);
        Assert.Equal(customKey.PublicKey, overridden.EffectivePublisherKey);
        Assert.Equal([mapKey], overridden.EffectiveMapKeys);
        Assert.DoesNotContain(LauncherSettingsService.DefaultPublisherPublicKey, LauncherSettingsService.DefaultMapPublicKeys);

        // 3. Explicit empty URL persists for offline-only play, while empty PublisherKey reverts to default
        overridden.UpdateUrl = "";
        overridden.PublisherKey = "";
        service.Save(overridden);

        LauncherSettings offline = service.Load();
        Assert.Equal(string.Empty, offline.UpdateUrl);
        Assert.Equal(LauncherSettingsService.DefaultPublisherPublicKey, offline.EffectivePublisherKey);
    }

    [Fact]
    public void GameLauncher_BuildsArgumentsCorrectly_WithAndWithoutProxyDll_AndNeverInjectsCredentials()
    {
        string fakeLive = Path.Combine(_tempDir, "GameLive");
        string win32 = Path.Combine(fakeLive, "Binaries", "Win32");
        Directory.CreateDirectory(win32);

        Assert.False(GameLauncher.HasProxyDll(fakeLive));

        // 1. Without dinput8.dll, strips any ?user=/?password= tokens supplied in userArgs
        string noProxyStripped = GameLauncher.BuildLaunchArguments(
            hasProxyDll: false,
            serverTarget: "au-main.blr-au.com",
            serverName: "US / AU",
            userArgs: "-windowed ?user=injected?password=bad -ResX=1920");
        Assert.Equal("-windowed -ResX=1920", noProxyStripped);
        Assert.DoesNotContain("?user=", noProxyStripped, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("?password=", noProxyStripped, StringComparison.OrdinalIgnoreCase);

        // Create dinput8.dll
        File.WriteAllBytes(Path.Combine(win32, "dinput8.dll"), [0x4D, 0x5A]);
        Assert.True(GameLauncher.HasProxyDll(fakeLive));

        // 2. With dinput8.dll (default port 9000) and random blr-p2p pipe name
        string pipeName = LoginPipeServer.GenerateRandomPipeName();
        Assert.StartsWith("blr-p2p-", pipeName, StringComparison.Ordinal);
        Assert.Equal(40, pipeName.Length);

        string proxyDefaultPort = GameLauncher.BuildLaunchArguments(
            hasProxyDll: true,
            serverTarget: "au-main.blr-au.com",
            serverName: "US / AU",
            userArgs: "-windowed ?user=leaked?password=secret",
            helperPipeName: pipeName);
        Assert.Equal(
            $"-windowed -Region=0 -serverurl=au-main.blr-au.com -servername=\"US / AU\" -helperpipe={pipeName}",
            proxyDefaultPort);
        Assert.DoesNotContain("?user=", proxyDefaultPort, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("?password=", proxyDefaultPort, StringComparison.OrdinalIgnoreCase);

        // 3. With dinput8.dll and custom auth port
        string proxyCustomPort = GameLauncher.BuildLaunchArguments(
            hasProxyDll: true,
            serverTarget: "127.0.0.1:19000",
            serverName: "(LOCAL)",
            userArgs: "-windowed",
            helperPipeName: pipeName);
        Assert.Equal(
            $"-windowed -Region=0 -serverurl=127.0.0.1 -authport=19000 -servername=\"(LOCAL)\" -helperpipe={pipeName}",
            proxyCustomPort);
    }

    [Fact]
    public void BuildLaunchArguments_AddsScopeFixOnlyWithProxy()
    {
        string withScope = GameLauncher.BuildLaunchArguments(
            hasProxyDll: true,
            serverTarget: "au-main.blr-au.com",
            serverName: "US / AU",
            userArgs: "-windowed",
            scopeFix302: true);
        Assert.Equal("-windowed -Region=0 -serverurl=au-main.blr-au.com -servername=\"US / AU\" -scopefix -scopefix=0.5", withScope);

        string userFlagOnce = GameLauncher.BuildLaunchArguments(
            hasProxyDll: true,
            serverTarget: "au-main.blr-au.com",
            serverName: "US / AU",
            userArgs: "-windowed -scopefix",
            scopeFix302: true);
        Assert.Single(userFlagOnce.Split(' '), part => part.StartsWith("-scopefix", StringComparison.OrdinalIgnoreCase));

        string off = GameLauncher.BuildLaunchArguments(
            hasProxyDll: true,
            serverTarget: "au-main.blr-au.com",
            serverName: "US / AU",
            userArgs: "-windowed",
            scopeFix302: false);
        Assert.DoesNotContain("-scopefix", off, StringComparison.OrdinalIgnoreCase);

        string noProxy = GameLauncher.BuildLaunchArguments(
            hasProxyDll: false,
            serverTarget: "au-main.blr-au.com",
            serverName: "US / AU",
            userArgs: "-windowed",
            scopeFix302: true);
        Assert.Equal("-windowed", noProxy);
    }

    [Theory]
    [InlineData(true, "-windowed", "-windowed -Region=0 -serverurl=au-main.blr-au.com -servername=\"US / AU\" -autologin")]
    [InlineData(true, "-autologin", "-autologin -Region=0 -serverurl=au-main.blr-au.com -servername=\"US / AU\"")]
    [InlineData(false, "-windowed", "-windowed")]
    public void BuildLaunchArguments_AddsAutoLoginOnlyWithProxy(bool hasProxy, string userArgs, string expected)
    {
        Assert.Equal(expected, GameLauncher.BuildLaunchArguments(
            hasProxy, "au-main.blr-au.com", "US / AU", userArgs, autoLogin: true));
    }

    [Fact]
    public void CanSkipLoginScreen_LooksForTheOptionInTheInstalledDll()
    {
        Assert.False(GameLauncher.CanSkipLoginScreen(string.Empty));
        Assert.False(GameLauncher.CanSkipLoginScreen(_tempDir));
        string win32 = Directory.CreateDirectory(Path.Combine(_tempDir, "Binaries", "Win32")).FullName;
        string dll = Path.Combine(win32, "dinput8.dll");
        File.WriteAllBytes(dll, [1, .. Encoding.Unicode.GetBytes("scopefix\0"), 2]);
        Assert.False(GameLauncher.CanSkipLoginScreen(_tempDir));
        File.WriteAllBytes(dll, [1, .. Encoding.Unicode.GetBytes("scopefix\0autologin\0"), 2]);
        Assert.True(GameLauncher.CanSkipLoginScreen(_tempDir));
    }

    [Theory]
    [InlineData(0.5, "-scopefix=0.5")]
    [InlineData(0.8, "-scopefix=0.8")]
    [InlineData(0.83, "-scopefix=0.85")]
    [InlineData(5.0, "-scopefix=1.2")]
    [InlineData(0.0, "-scopefix=0.3")]
    [InlineData(double.NaN, "-scopefix=0.5")]
    public void BuildLaunchArguments_WritesScopeFixScaleInvariant(double scale, string expected)
    {
        CultureInfo previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("de-DE");
        try
        {
            string args = GameLauncher.BuildLaunchArguments(
                hasProxyDll: true,
                serverTarget: "au-main.blr-au.com",
                serverName: "US / AU",
                userArgs: "-windowed",
                scopeFix302: true,
                scopeFixScale: scale);
            Assert.EndsWith(" -scopefix " + expected, args);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void LauncherSettingsService_ScopeFixScale_DefaultsAndPersists()
    {
        string settingsPath = Path.Combine(_tempDir, "scope-scale-launcher.json");
        var service = new LauncherSettingsService(settingsPath);

        LauncherSettings defaults = service.Load();
        Assert.Equal(0.5, LauncherSettingsService.DefaultScopeFixScale);
        Assert.Equal(0.5, defaults.ScopeFixScale);

        defaults.ScopeFixScale = 0.8;
        service.Save(defaults);
        Assert.Equal(0.8, service.Load().ScopeFixScale);

        defaults.ScopeFixScale = 7.0;
        service.Save(defaults);
        Assert.Equal(1.2, service.Load().ScopeFixScale);
    }

    [Theory]
    [InlineData("0.8", 0.5)]
    [InlineData("0.65", 0.65)]
    [InlineData("null", 0.5)]
    public void LauncherSettingsService_ReadsTheOldDefaultScopeSizeAsTheNewOne(string saved, double expected)
    {
        string settingsPath = Path.Combine(_tempDir, "old-scope-scale-launcher.json");
        File.WriteAllText(settingsPath, $$"""{ "scope_fix_302": true, "scope_fix_scale": {{saved}} }""");
        var service = new LauncherSettingsService(settingsPath);

        LauncherSettings settings = service.Load();
        Assert.Equal(expected, settings.ScopeFixScale);

        settings.ScopeFixScale = 0.8;
        service.Save(settings);
        Assert.Equal(0.8, service.Load().ScopeFixScale);
        Assert.DoesNotContain("scope_fix_scale", File.ReadAllText(settingsPath), StringComparison.Ordinal);
    }

    [Fact]
    public void LauncherSettingsService_ScopeFix302_DefaultsFalse_AndPersistsTrue()
    {
        string settingsPath = Path.Combine(_tempDir, "scope-fix-launcher.json");
        var service = new LauncherSettingsService(settingsPath);

        LauncherSettings defaults = service.Load();
        Assert.False(LauncherSettingsService.DefaultScopeFix302);
        Assert.False(defaults.ScopeFix302);

        defaults.ScopeFix302 = true;
        service.Save(defaults);

        LauncherSettings reloaded = service.Load();
        Assert.True(reloaded.ScopeFix302);
    }

    [Fact]
    public void GameLauncher_SplitHostPort_HandlesDefaultAndCustomPorts()
    {
        Assert.Equal(("au-main.blr-au.com", 9000), GameLauncher.SplitHostPort("au-main.blr-au.com"));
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
