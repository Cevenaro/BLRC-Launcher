using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using BlrClientUpdate.Cli;
using BlrClientUpdate.Launcher;
using BlrClientUpdate.Protocol;
using BlrClientUpdate.Server.Configuration;
using BlrClientUpdate.Server.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Xunit;

namespace BlrClientUpdate.Tests;

public sealed class EndToEndUpdateTests : IAsyncLifetime
{
    private const string BootstrapCode = "SETUP999";
    private const string OwnerUsername = "admin";
    private const string OwnerPassword = "CorrectHorseBatteryStaple!99";
    private const string StockLiveEnvVar = "BLR_TEST_STOCK_LIVE";

    private readonly string _rootTempDir;
    private readonly string _dataDir;
    private readonly string _cliHomeDir;
    private readonly string _patchSourceDir;
    private readonly string _playerLiveDir;
    private readonly StockExePin _mockStockPin;

    private WebApplication? _serverApp;
    private string _adminBaseUrl = string.Empty;
    private string _publicBaseUrl = string.Empty;

    public EndToEndUpdateTests()
    {
        _rootTempDir = Path.Combine(Path.GetTempPath(), $"blr-cu-e2e-{Guid.NewGuid():N}");
        _dataDir = Path.Combine(_rootTempDir, "server-data");
        _cliHomeDir = Path.Combine(_rootTempDir, "cli-home");
        _patchSourceDir = Path.Combine(_rootTempDir, "patches-live");
        _playerLiveDir = Path.Combine(_rootTempDir, "player-live");

        Directory.CreateDirectory(_dataDir);
        Directory.CreateDirectory(_cliHomeDir);
        Directory.CreateDirectory(_patchSourceDir);
        Directory.CreateDirectory(_playerLiveDir);

        // Seed a small mock BLR.exe in _playerLiveDir\Binaries\Win32\BLR.exe for fast isolated delta-update tests.
        string win32Dir = Path.Combine(_playerLiveDir, "Binaries", "Win32");
        Directory.CreateDirectory(win32Dir);
        byte[] mockExeBytes = Encoding.ASCII.GetBytes("BLR-v140-mock-stock-executable-bytes-for-fast-tests");
        File.WriteAllBytes(Path.Combine(win32Dir, "BLR.exe"), mockExeBytes);
        _mockStockPin = new StockExePin(
            BlrConstants.StockExeRelativePath,
            mockExeBytes.Length,
            Sha256Helper.ComputeHex(mockExeBytes));
    }

    public async Task InitializeAsync()
    {
        string serverProjectDir = ResolveServerProjectDirectory();

        var overrides = new Dictionary<string, string?>
        {
            ["BLR_CU_DATA_DIR"] = _dataDir,
            ["BLR_CU_BIND_HOST"] = "127.0.0.1",
            ["BLR_CU_ADMIN_PORT"] = "0",
            ["BLR_CU_PUBLIC_PORT"] = "0",
            ["BLR_CU_BOOTSTRAP_SETUP_CODE"] = BootstrapCode,
            ["BLR_CU_PUBLIC_RATE_LIMIT_PER_MIN"] = "5000",
            ["BLR_CU_AUTH_RATE_LIMIT_PER_MIN"] = "200"
        };

        _serverApp = Program.BuildServerApp([], overrides, contentRootPath: serverProjectDir);
        await _serverApp.StartAsync();

        var addresses = _serverApp.Services
            .GetRequiredService<IServer>()
            .Features
            .Get<IServerAddressesFeature>()?
            .Addresses
            .ToArray() ?? [];

        Assert.Equal(2, addresses.Length);
        _adminBaseUrl = addresses[0].TrimEnd('/');
        _publicBaseUrl = addresses[1].TrimEnd('/');
        Assert.NotEqual(_adminBaseUrl, _publicBaseUrl);
    }

    public async Task DisposeAsync()
    {
        if (_serverApp is not null)
        {
            try
            {
                await _serverApp.StopAsync();
            }
            finally
            {
                await _serverApp.DisposeAsync();
            }
        }

        if (Directory.Exists(_rootTempDir))
        {
            try
            {
                Directory.Delete(_rootTempDir, recursive: true);
            }
            catch
            {
                // Best-effort temp directory cleanup.
            }
        }
    }

    [Fact]
    public async Task FullLifecycle_PortIsolation_Setup_UnreferencedBlob_CliPush_DeltaUpdate_LockedDll_AndRollback()
    {
        using var publicHttp = new HttpClient { BaseAddress = new Uri(_publicBaseUrl) };
        var cookieContainer = new CookieContainer();
        using var adminHandler = new HttpClientHandler { CookieContainer = cookieContainer };
        using var adminHttp = new HttpClient(adminHandler) { BaseAddress = new Uri(_adminBaseUrl) };

        // =====================================================================
        // 1. Verify strict Public (:public) vs Admin (:admin) port isolation
        // =====================================================================
        using (HttpResponseMessage healthResp = await publicHttp.GetAsync("/v1/health"))
        {
            Assert.Equal(HttpStatusCode.OK, healthResp.StatusCode);
            PublicHealthResponse? health = await healthResp.Content.ReadFromJsonAsync<PublicHealthResponse>(ProtocolJson.Options);
            Assert.NotNull(health);
            Assert.Equal("ok", health.Status);
            Assert.Null(health.ActiveVersion);
        }

        using (HttpResponseMessage preManifestResp = await publicHttp.GetAsync("/v1/manifest"))
        {
            Assert.Equal(HttpStatusCode.NotFound, preManifestResp.StatusCode);
        }

        // Public listener MUST return 404 on /, /index.html, /app.js, and /api/admin/* (even with spoofed Host header)
        foreach (string blockedPublicPath in new[] { "/", "/index.html", "/app.js", "/api/admin/overview", "/api/admin/auth/status" })
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, blockedPublicPath);
            req.Headers.Host = new Uri(_adminBaseUrl).Authority;
            using HttpResponseMessage resp = await publicHttp.SendAsync(req);
            Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        }

        // Meanwhile Admin listener DOES serve the MUM-CP-style Admin Web UI on / and /index.html
        using (HttpResponseMessage adminUiResp = await adminHttp.GetAsync("/"))
        {
            Assert.Equal(HttpStatusCode.OK, adminUiResp.StatusCode);
            string html = await adminUiResp.Content.ReadAsStringAsync();
            Assert.Contains("BLRC Client Update Server", html, StringComparison.Ordinal);
        }

        using (HttpResponseMessage adminIndexResp = await adminHttp.GetAsync("/index.html"))
        {
            Assert.Equal(HttpStatusCode.OK, adminIndexResp.StatusCode);
        }

        using (HttpResponseMessage unauthOverview = await adminHttp.GetAsync("/api/admin/overview"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, unauthOverview.StatusCode);
        }

        // =====================================================================
        // 2. Owner bootstrap, Ed25519 publisher key registration, & CLI token
        // =====================================================================
        using (HttpResponseMessage badSetup = await adminHttp.PostAsJsonAsync(
                   "/api/admin/auth/setup",
                   new SetupOwnerRequest("WRONGCODE", OwnerUsername, OwnerPassword),
                   ProtocolJson.Options))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, badSetup.StatusCode);
        }

        using (HttpResponseMessage okSetup = await adminHttp.PostAsJsonAsync(
                   "/api/admin/auth/setup",
                   new SetupOwnerRequest(BootstrapCode, OwnerUsername, OwnerPassword),
                   ProtocolJson.Options))
        {
            Assert.Equal(HttpStatusCode.OK, okSetup.StatusCode);
            AuthStatusResponse? authStatus = await okSetup.Content.ReadFromJsonAsync<AuthStatusResponse>(ProtocolJson.Options);
            Assert.NotNull(authStatus);
            Assert.False(authStatus.SetupRequired);
            Assert.True(authStatus.Authenticated);
            Assert.Equal(OwnerUsername, authStatus.Username);
        }

        // Generate publisher key via CLI keygen (--home isolated)
        (int keygenExit, string keygenOut, string keygenErr) = await RunCliAsync(["keygen", "--home", _cliHomeDir]);
        Assert.Equal(0, keygenExit);
        Assert.Equal(string.Empty, keygenErr);

        string keyFilePath = Path.Combine(_cliHomeDir, OperatorConfigStore.DefaultKeyFileName);
        PublisherKeyFile publisherKey = Ed25519Signing.LoadKeyFile(keyFilePath);
        Assert.Contains(publisherKey.PublicKey, keygenOut, StringComparison.Ordinal);
        Assert.DoesNotContain(publisherKey.PrivateKey, keygenOut, StringComparison.Ordinal);

        // Register publisher public key on Admin API
        using (HttpResponseMessage pubResp = await adminHttp.PostAsJsonAsync(
                   "/api/admin/publishers",
                   new RegisterPublisherRequest("CI Test Publisher", publisherKey.PublicKey),
                   ProtocolJson.Options))
        {
            Assert.Equal(HttpStatusCode.OK, pubResp.StatusCode);
            PublisherDto? createdPub = await pubResp.Content.ReadFromJsonAsync<PublisherDto>(ProtocolJson.Options);
            Assert.NotNull(createdPub);
            Assert.Equal(publisherKey.Fingerprint, createdPub.Fingerprint);
        }

        // Mint CLI bearer token
        string bearerToken;
        using (HttpResponseMessage tokResp = await adminHttp.PostAsJsonAsync(
                   "/api/admin/tokens",
                   new CreateTokenRequest("cli-push-token", ["publish", "read"], ExpiresInDays: 30),
                   ProtocolJson.Options))
        {
            Assert.Equal(HttpStatusCode.OK, tokResp.StatusCode);
            CreateTokenResponse? createdTok = await tokResp.Content.ReadFromJsonAsync<CreateTokenResponse>(ProtocolJson.Options);
            Assert.NotNull(createdTok);
            Assert.StartsWith("blrcu_", createdTok.Token, StringComparison.Ordinal);
            bearerToken = createdTok.Token;
        }

        // Save server profile in isolated CLI config
        (int addSrvExit, string addSrvOut, string addSrvErr) = await RunCliAsync(
            ["add-server", "local", _adminBaseUrl, "--token", bearerToken, "--default", "--home", _cliHomeDir]);
        Assert.Equal(0, addSrvExit);
        Assert.Equal(string.Empty, addSrvErr);
        Assert.DoesNotContain(bearerToken, addSrvOut, StringComparison.Ordinal);

        // =====================================================================
        // 3. Verify uploaded but UNREFERENCED blob returns 404 on Public API
        // =====================================================================
        using var publisherHttp = new HttpClient();
        var publisherClient = new PublisherClient(publisherHttp, bearerToken, new Uri(_adminBaseUrl));

        byte[] unreferencedBytes = Encoding.UTF8.GetBytes("unreferenced-staged-blob-content");
        string unreferencedSha = Sha256Helper.ComputeHex(unreferencedBytes);
        await using (var unrefStream = new MemoryStream(unreferencedBytes))
        {
            BlobUploadResult uploadRes = await publisherClient.UploadBlobAsync(unreferencedSha, unrefStream, unreferencedBytes.Length);
            Assert.Equal(unreferencedSha, uploadRes.Sha256);
            Assert.False(uploadRes.AlreadyExisted);
        }

        using (HttpResponseMessage unrefGet = await publicHttp.GetAsync($"/v1/blobs/{unreferencedSha}"))
        {
            Assert.Equal(HttpStatusCode.NotFound, unrefGet.StatusCode);
        }

        // =====================================================================
        // 4. Populate patches/live (with refused files) & push v140-build-v1.0.1
        // =====================================================================
        byte[] dinputV1 = Encoding.UTF8.GetBytes("dinput8-proxy-dll-v1.0.1-binary");
        byte[] blrIniSeed = Encoding.UTF8.GetBytes("[Server]\nServerURL=game.example.com\n");
        byte[] bowUpk = Encoding.UTF8.GetBytes("FoxGameContent_DLC_Bow_SF-v1.1.10-package-bytes");
        byte[] bowGuidCache = Encoding.UTF8.GetBytes("GuidCache_WeaponDLC_CompoundBow-bytes");
        byte[] bowInt = Encoding.UTF8.GetBytes("[FoxDamageType_CompoundBow_Light]\nKillString=skewered\n");
        byte[] bowBnk = Encoding.UTF8.GetBytes("BKHD-Wwise-v62-CompoundBow-soundbank");

        byte[] refusedConfigBin = Encoding.UTF8.GetBytes("XXTEA-cooked-config-bin-never-published");
        byte[] refusedBeforeBackup = Encoding.UTF8.GetBytes("old-dinput8-backup-never-published");
        byte[] refusedDlcBackup = Encoding.UTF8.GetBytes("old-bow-upk-before-camo-never-published");

        WritePatchFile("Binaries/Win32/dinput8.dll", dinputV1);
        WritePatchFile("Binaries/Win32/blr.ini", blrIniSeed);
        WritePatchFile("FoxGame/DLC/PCConsole/WeaponDLC_CompoundBow/FoxGameContent_DLC_Bow_SF.upk", bowUpk);
        WritePatchFile("FoxGame/DLC/PCConsole/WeaponDLC_CompoundBow/GuidCache_WeaponDLC_CompoundBow.upk", bowGuidCache);
        WritePatchFile("FoxGame/Localization/INT/FoxGameContent_DLC_Bow.int", bowInt);
        WritePatchFile("FoxGame/CookedPCConsole/SB_DLC_CompoundBow.bnk", bowBnk);

        // Ignored/refused files inside patches/live
        WritePatchFile("FoxGame/Config/PCConsole/Cooked/config.bin", refusedConfigBin);
        WritePatchFile("Binaries/Win32/dinput8.dll.before-offer-index", refusedBeforeBackup);
        WritePatchFile("FoxGame/DLC/PCConsole/WeaponDLC_CompoundBow/FoxGameContent_DLC_Bow_SF.upk.before-camo", refusedDlcBackup);

        (int push1Exit, string push1Out, string push1Err) = await RunCliAsync(
            ["push", "--live", _patchSourceDir, "--no-auto-ini", "--notes", "Initial bow patch", "--home", _cliHomeDir]);
        Assert.Equal(0, push1Exit);
        Assert.Equal(string.Empty, push1Err);
        Assert.Contains("Published version: v140-build-v1.0.1", push1Out, StringComparison.Ordinal);
        Assert.Contains("Skipped 3 refused/non-allowlisted file(s)", push1Out, StringComparison.Ordinal);

        // Verify public /v1/manifest serves v140-build-v1.0.1 with ONLY the 6 allowlisted files
        using (HttpResponseMessage manifestResp1 = await publicHttp.GetAsync("/v1/manifest"))
        {
            Assert.Equal(HttpStatusCode.OK, manifestResp1.StatusCode);
            string envelopeJson1 = await manifestResp1.Content.ReadAsStringAsync();
            (_, ClientReleaseManifest manifest1) = ManifestVerifier.VerifyAndParseJson(envelopeJson1, publisherKey.PublicKey);

            Assert.Equal("v140-build-v1.0.1", manifest1.Version);
            Assert.Equal(6, manifest1.Files.Count);
            Assert.DoesNotContain(manifest1.Files, f => f.Path.Contains("config.bin", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(manifest1.Files, f => f.Path.Contains(".before-", StringComparison.OrdinalIgnoreCase));

            ManifestFileEntry iniEntry = Assert.Single(manifest1.Files, f => f.Path == BlrConstants.BlrIniRelativePath);
            Assert.Equal(BlrConstants.InstallModeIfMissing, iniEntry.InstallMode);
        }

        // Unreferenced blob is STILL 404 because v140-build-v1.0.1 did not reference it, whereas dinput8.dll blob is 200!
        using (HttpResponseMessage stillUnref = await publicHttp.GetAsync($"/v1/blobs/{unreferencedSha}"))
        {
            Assert.Equal(HttpStatusCode.NotFound, stillUnref.StatusCode);
        }

        string dinputV1Sha = Sha256Helper.ComputeHex(dinputV1);
        using (HttpResponseMessage refBlobResp = await publicHttp.GetAsync($"/v1/blobs/{dinputV1Sha}"))
        {
            Assert.Equal(HttpStatusCode.OK, refBlobResp.StatusCode);
            Assert.Equal(dinputV1, await refBlobResp.Content.ReadAsByteArrayAsync());
        }

        // =====================================================================
        // 5. Initial CheckForUpdatesAsync + ApplyDeltaUpdateAsync on Player Live
        // =====================================================================
        using var recordingHandler = new RecordingHttpHandler(new SocketsHttpHandler { AllowAutoRedirect = false });
        using var trackedClientHttp = new HttpClient(recordingHandler);
        using var patchService = new ClientPatchService(trackedClientHttp, _mockStockPin);

        ClientCheckResult check1 = await patchService.CheckForUpdatesAsync(
            _publicBaseUrl,
            _playerLiveDir,
            publisherKey.PublicKey);

        Assert.Equal(ClientCheckStatus.UpdateAvailable, check1.Status);
        Assert.Equal("v140-build-v1.0.1", check1.Version);
        Assert.True(check1.NeedsUpdate);
        Assert.Equal(6, check1.FilesToDownloadCount);
        Assert.All(check1.Items, item => Assert.Equal(FileInstallStatus.Missing, item.Status));

        recordingHandler.Clear();
        var progressReports = new List<UpdateProgressReport>();
        var syncProgress = new SynchronousProgress<UpdateProgressReport>(progressReports.Add);

        ClientCheckResult applied1 = await patchService.ApplyDeltaUpdateAsync(
            _publicBaseUrl,
            _playerLiveDir,
            check1,
            publisherKey.PublicKey,
            syncProgress);

        Assert.Equal(ClientCheckStatus.UpToDate, applied1.Status);
        Assert.False(applied1.NeedsUpdate);
        Assert.Equal(6, recordingHandler.BlobFetchPaths.Count);
        Assert.NotEmpty(progressReports);
        Assert.Equal(dinputV1, await File.ReadAllBytesAsync(Path.Combine(_playerLiveDir, "Binaries", "Win32", "dinput8.dll")));
        Assert.Equal(blrIniSeed, await File.ReadAllBytesAsync(Path.Combine(_playerLiveDir, "Binaries", "Win32", "blr.ini")));

        // =====================================================================
        // 6. Modify local blr.ini, update ONLY dinput8.dll -> v140-build-v1.0.2
        // =====================================================================
        string localBlrIniPath = Path.Combine(_playerLiveDir, "Binaries", "Win32", "blr.ini");
        byte[] customPlayerIni = Encoding.UTF8.GetBytes("[Server]\nServerURL=custom-community.example.org\n");
        await File.WriteAllBytesAsync(localBlrIniPath, customPlayerIni);

        byte[] dinputV2 = Encoding.UTF8.GetBytes("dinput8-proxy-dll-v1.0.2-updated-frame-cap-binary");
        string dinputV2Sha = Sha256Helper.ComputeHex(dinputV2);
        WritePatchFile("Binaries/Win32/dinput8.dll", dinputV2);

        // Verify POST /api/admin/blobs/missing reports ONLY 1 missing blob (dinput8.dll) and 5 present!
        LiveScanResult scanV2 = await LiveTreeScanner.ScanAsync(
            _patchSourceDir,
            new LiveScanOptions { AutoIncludeProxyBlrIni = false });
        Assert.Equal(6, scanV2.Files.Count);
        Assert.Equal(3, scanV2.SkippedFiles.Count);

        MissingBlobsResponse missingV2 = await publisherClient.GetMissingBlobsAsync(
            scanV2.Files.Select(static f => f.Sha256));
        Assert.Single(missingV2.Missing);
        Assert.Equal(dinputV2Sha, missingV2.Missing[0]);
        Assert.Equal(5, missingV2.PresentCount);

        // Push v140-build-v1.0.2 and verify deduplication counts
        PushResult push2 = await publisherClient.PushDirectoryAsync(
            new PushDirectoryOptions(
                LiveDirectory: _patchSourceDir,
                PublisherKey: publisherKey,
                Version: null, // auto-increments to v140-build-v1.0.2
                Notes: "Updated dinput8.dll only",
                Activate: true,
                ScanOptions: new LiveScanOptions { AutoIncludeProxyBlrIni = false }));

        Assert.Equal("v140-build-v1.0.2", push2.Version);
        Assert.Equal(1, push2.UploadedBlobCount);
        Assert.Equal(5, push2.DeduplicatedBlobCount);

        // CheckForUpdatesAsync must mark ONLY dinput8.dll as Outdated and preserve custom local blr.ini
        ClientCheckResult check2 = await patchService.CheckForUpdatesAsync(
            _publicBaseUrl,
            _playerLiveDir,
            publisherKey.PublicKey);

        Assert.Equal(ClientCheckStatus.UpdateAvailable, check2.Status);
        Assert.Equal("v140-build-v1.0.2", check2.Version);
        Assert.Equal(1, check2.FilesToDownloadCount);

        FileInspectionItem dinputItem2 = Assert.Single(check2.Items, i => i.NeedsDownload);
        Assert.Equal(BlrConstants.Dinput8RelativePath, dinputItem2.Path);
        Assert.Equal(FileInstallStatus.Outdated, dinputItem2.Status);

        FileInspectionItem iniItem2 = Assert.Single(check2.Items, i => i.Path == BlrConstants.BlrIniRelativePath);
        Assert.Equal(FileInstallStatus.Match, iniItem2.Status);
        Assert.False(iniItem2.NeedsDownload);

        // ApplyDeltaUpdateAsync must fetch ONLY 1 blob from /v1/blobs/{sha256}!
        recordingHandler.Clear();
        ClientCheckResult applied2 = await patchService.ApplyDeltaUpdateAsync(
            _publicBaseUrl,
            _playerLiveDir,
            check2,
            publisherKey.PublicKey);

        Assert.Equal(ClientCheckStatus.UpToDate, applied2.Status);
        string fetchedBlobPath = Assert.Single(recordingHandler.BlobFetchPaths);
        Assert.Equal($"/v1/blobs/{dinputV2Sha}", fetchedBlobPath);
        Assert.Equal(dinputV2, await File.ReadAllBytesAsync(Path.Combine(_playerLiveDir, "Binaries", "Win32", "dinput8.dll")));
        Assert.Equal(customPlayerIni, await File.ReadAllBytesAsync(localBlrIniPath));

        // =====================================================================
        // 7. Exclusive FileShare.None lock on dinput8.dll -> LockedFileException
        // =====================================================================
        byte[] dinputV3 = Encoding.UTF8.GetBytes("dinput8-proxy-dll-v1.0.3-locked-test-binary");
        WritePatchFile("Binaries/Win32/dinput8.dll", dinputV3);

        PushResult push3 = await publisherClient.PushDirectoryAsync(
            new PushDirectoryOptions(
                LiveDirectory: _patchSourceDir,
                PublisherKey: publisherKey,
                Notes: "Locked DLL test",
                Activate: true,
                ScanOptions: new LiveScanOptions { AutoIncludeProxyBlrIni = false }));
        Assert.Equal("v140-build-v1.0.3", push3.Version);

        ClientCheckResult check3 = await patchService.CheckForUpdatesAsync(
            _publicBaseUrl,
            _playerLiveDir,
            publisherKey.PublicKey);
        Assert.Equal(ClientCheckStatus.UpdateAvailable, check3.Status);

        string liveDinputPath = Path.Combine(_playerLiveDir, "Binaries", "Win32", "dinput8.dll");
        recordingHandler.Clear();
        await using (var runningGameLock = new FileStream(
                         liveDinputPath,
                         FileMode.Open,
                         FileAccess.Read,
                         FileShare.None))
        {
            LockedFileException lockEx = await Assert.ThrowsAsync<LockedFileException>(
                () => patchService.ApplyDeltaUpdateAsync(
                    _publicBaseUrl,
                    _playerLiveDir,
                    check3,
                    publisherKey.PublicKey));

            Assert.Equal(BlrConstants.Dinput8RelativePath, lockEx.RelativePath);
            Assert.Contains("Close Blacklight: Retribution", lockEx.Message, StringComparison.Ordinal);
        }

        // Pre-flight lock check must abort BEFORE downloading any blob or leaving .partial files,
        // and existing dinput8.dll must remain intact at v1.0.2!
        Assert.Empty(recordingHandler.BlobFetchPaths);
        Assert.Equal(dinputV2, await File.ReadAllBytesAsync(liveDinputPath));
        Assert.Empty(Directory.GetFiles(_playerLiveDir, "*.partial", SearchOption.AllDirectories));

        // =====================================================================
        // 8. CLI 'activate v140-build-v1.0.1' rollback & manifest verification
        // =====================================================================
        (int actExit, string actOut, string actErr) = await RunCliAsync(
            ["activate", "v140-build-v1.0.1", "--home", _cliHomeDir]);
        Assert.Equal(0, actExit);
        Assert.Equal(string.Empty, actErr);
        Assert.Contains("Active release: v140-build-v1.0.1", actOut, StringComparison.Ordinal);

        using (HttpResponseMessage rolledManifestResp = await publicHttp.GetAsync("/v1/manifest"))
        {
            Assert.Equal(HttpStatusCode.OK, rolledManifestResp.StatusCode);
            string rolledJson = await rolledManifestResp.Content.ReadAsStringAsync();
            (_, ClientReleaseManifest rolledManifest) = ManifestVerifier.VerifyAndParseJson(rolledJson, publisherKey.PublicKey);
            Assert.Equal("v140-build-v1.0.1", rolledManifest.Version);
        }

        // Also verify CLI 'status' reports v140-build-v1.0.1 active across 3 releases
        (int statusExit, string statusOut, string statusErr) = await RunCliAsync(["status", "--home", _cliHomeDir]);
        Assert.Equal(0, statusExit);
        Assert.Equal(string.Empty, statusErr);
        Assert.Contains("Active version:   v140-build-v1.0.1", statusOut, StringComparison.Ordinal);

        // =====================================================================
        // 9. Closed loopback port returns ServerUnreachable cleanly (offline-safe)
        // =====================================================================
        int closedPort = GetClosedLoopbackPort();
        ClientCheckResult unreachableCheck = await patchService.CheckForUpdatesAsync(
            $"http://127.0.0.1:{closedPort}",
            _playerLiveDir,
            publisherKey.PublicKey);

        Assert.Equal(ClientCheckStatus.ServerUnreachable, unreachableCheck.Status);
        Assert.False(unreachableCheck.NeedsUpdate);
        Assert.Empty(unreachableCheck.Items);

        // Optional real stock depot read-only check with default StockExePin
        string? optionalStockLive = Environment.GetEnvironmentVariable(StockLiveEnvVar);
        if (!string.IsNullOrWhiteSpace(optionalStockLive) &&
            File.Exists(Path.Combine(optionalStockLive, "Binaries", "Win32", "BLR.exe")))
        {
            using var realDepotPatchService = new ClientPatchService();
            ClientCheckResult depotCheck = await realDepotPatchService.CheckForUpdatesAsync(
                _publicBaseUrl,
                optionalStockLive,
                publisherKey.PublicKey);
            Assert.Equal("v140-build-v1.0.1", depotCheck.Version);
            Assert.Equal(6, depotCheck.Items.Count);
        }
    }

    [Fact]
    public async Task AdminWorkflows_ReleasePreview_BlobETag304_PublisherAndTokenRevocation_AndAuditTrail()
    {
        using var publicHttp = new HttpClient { BaseAddress = new Uri(_publicBaseUrl) };
        var cookieContainer = new CookieContainer();
        using var adminHandler = new HttpClientHandler { CookieContainer = cookieContainer };
        using var adminHttp = new HttpClient(adminHandler) { BaseAddress = new Uri(_adminBaseUrl) };

        // Setup owner
        using (HttpResponseMessage setupResp = await adminHttp.PostAsJsonAsync(
                   "/api/admin/auth/setup",
                   new SetupOwnerRequest(BootstrapCode, OwnerUsername, OwnerPassword),
                   ProtocolJson.Options))
        {
            Assert.Equal(HttpStatusCode.OK, setupResp.StatusCode);
        }

        // Register publisher key & token
        PublisherKeyFile keyPair = Ed25519Signing.GenerateKeyPair();
        PublisherDto registeredPub;
        using (HttpResponseMessage pubResp = await adminHttp.PostAsJsonAsync(
                   "/api/admin/publishers",
                   new RegisterPublisherRequest("WebUI Signer", keyPair.PublicKey),
                   ProtocolJson.Options))
        {
            Assert.Equal(HttpStatusCode.OK, pubResp.StatusCode);
            registeredPub = (await pubResp.Content.ReadFromJsonAsync<PublisherDto>(ProtocolJson.Options))!;
        }

        CreateTokenResponse mintedTok;
        using (HttpResponseMessage tokResp = await adminHttp.PostAsJsonAsync(
                   "/api/admin/tokens",
                   new CreateTokenRequest("temp-ci-token", ["publish", "read"]),
                   ProtocolJson.Options))
        {
            Assert.Equal(HttpStatusCode.OK, tokResp.StatusCode);
            mintedTok = (await tokResp.Content.ReadFromJsonAsync<CreateTokenResponse>(ProtocolJson.Options))!;
        }

        using var tokHttp = new HttpClient();
        var pubClient = new PublisherClient(tokHttp, mintedTok.Token, new Uri(_adminBaseUrl));

        // Upload single blob for preview/publish
        byte[] dllBytes = Encoding.UTF8.GetBytes("dinput8-webui-preview-test");
        string dllSha = Sha256Helper.ComputeHex(dllBytes);
        await using (var ms = new MemoryStream(dllBytes))
        {
            await pubClient.UploadBlobAsync(dllSha, ms, dllBytes.Length);
        }

        // Request canonical signed_manifest preview from POST /api/admin/releases/preview
        string canonicalPreview;
        using (HttpResponseMessage previewResp = await adminHttp.PostAsJsonAsync(
                   "/api/admin/releases/preview",
                   new
                   {
                       version = "v140-build-v1.0.1",
                       notes = "Signed via preview endpoint",
                       files = new[]
                       {
                           new ManifestFileEntry(BlrConstants.Dinput8RelativePath, dllBytes.Length, dllSha)
                       }
                   },
                   ProtocolJson.Options))
        {
            Assert.Equal(HttpStatusCode.OK, previewResp.StatusCode);
            using JsonDocument doc = JsonDocument.Parse(await previewResp.Content.ReadAsStringAsync());
            canonicalPreview = doc.RootElement.GetProperty("signed_manifest").GetString()!;
        }

        SignatureBlock sig = Ed25519Signing.SignUtf8(canonicalPreview, keyPair);
        ReleaseSummaryDto published = await pubClient.PublishReleaseAsync(
            new PublishReleaseRequest(canonicalPreview, sig, Activate: true));
        Assert.Equal("v140-build-v1.0.1", published.Version);

        // Verify ETag + 304 Not Modified on public /v1/blobs/{sha256}
        string etag;
        using (HttpResponseMessage blob200 = await publicHttp.GetAsync($"/v1/blobs/{dllSha}"))
        {
            Assert.Equal(HttpStatusCode.OK, blob200.StatusCode);
            etag = blob200.Headers.ETag!.Tag;
        }

        using (var conditionalReq = new HttpRequestMessage(HttpMethod.Get, $"/v1/blobs/{dllSha}"))
        {
            conditionalReq.Headers.TryAddWithoutValidation("If-None-Match", etag);
            using HttpResponseMessage blob304 = await publicHttp.SendAsync(conditionalReq);
            Assert.Equal(HttpStatusCode.NotModified, blob304.StatusCode);
        }

        // Revoke publisher key -> subsequent publish with that key must fail with 400
        using (HttpResponseMessage revokePubResp = await adminHttp.DeleteAsync($"/api/admin/publishers/{registeredPub.Id}"))
        {
            Assert.Equal(HttpStatusCode.OK, revokePubResp.StatusCode);
        }

        SignedReleaseEnvelope blockedEnv = ManifestSerializer.CreateSignedEnvelope(
            "v140-build-v1.0.2",
            [new ManifestFileEntry(BlrConstants.Dinput8RelativePath, dllBytes.Length, dllSha)],
            keyPair,
            "Should be rejected after key revocation");

        PublisherApiException revokedKeyEx = await Assert.ThrowsAsync<PublisherApiException>(
            () => pubClient.PublishReleaseAsync(blockedEnv, activate: true));
        Assert.Equal(HttpStatusCode.BadRequest, revokedKeyEx.StatusCode);

        // Revoke bearer token -> subsequent API call with that token must fail with 401
        using (HttpResponseMessage revokeTokResp = await adminHttp.DeleteAsync($"/api/admin/tokens/{mintedTok.Summary.Id}"))
        {
            Assert.Equal(HttpStatusCode.OK, revokeTokResp.StatusCode);
        }

        PublisherApiException revokedTokEx = await Assert.ThrowsAsync<PublisherApiException>(
            () => pubClient.GetOverviewAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, revokedTokEx.StatusCode);

        // Verify audit trail captured all key events
        using (HttpResponseMessage auditResp = await adminHttp.GetAsync("/api/admin/audit"))
        {
            Assert.Equal(HttpStatusCode.OK, auditResp.StatusCode);
            AuditEntryDto[]? audit = await auditResp.Content.ReadFromJsonAsync<AuditEntryDto[]>(ProtocolJson.Options);
            Assert.NotNull(audit);
            string[] actions = audit.Select(static a => a.Action).ToArray();
            Assert.Contains("setup.owner_created", actions);
            Assert.Contains("publisher.register", actions);
            Assert.Contains("token.create", actions);
            Assert.Contains("release.publish", actions);
            Assert.Contains("publisher.revoke", actions);
            Assert.Contains("token.revoke", actions);
        }
    }

    private void WritePatchFile(string relativeForwardSlashPath, byte[] bytes)
    {
        string fullPath = Path.Combine(
            _patchSourceDir,
            relativeForwardSlashPath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllBytes(fullPath, bytes);
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunCliAsync(string[] args)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        int code = await CliApp.RunAsync(args, stdout, stderr, httpClient: null, getEnvironmentVariable: static _ => null);
        return (code, stdout.ToString(), stderr.ToString());
    }

    private static int GetClosedLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    internal static string ResolveServerProjectDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "src", "BlrClientUpdate.Server");
            if (File.Exists(Path.Combine(candidate, "BlrClientUpdate.Server.csproj")))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate src/BlrClientUpdate.Server from test base directory.");
    }

    private sealed class RecordingHttpHandler(HttpMessageHandler innerHandler) : DelegatingHandler(innerHandler)
    {
        private readonly ConcurrentQueue<string> _blobPaths = new();

        public IReadOnlyCollection<string> BlobFetchPaths => _blobPaths.ToArray();

        public void Clear()
        {
            while (_blobPaths.TryDequeue(out _))
            {
            }
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            string? path = request.RequestUri?.AbsolutePath;
            if (path is not null && path.StartsWith("/v1/blobs/", StringComparison.Ordinal))
            {
                _blobPaths.Enqueue(path);
            }

            return base.SendAsync(request, cancellationToken);
        }
    }

    private sealed class SynchronousProgress<T>(Action<T> callback) : IProgress<T>
    {
        public void Report(T value) => callback(value);
    }
}

public sealed class AdminAllowlistAndProxyTests
{
    [Fact]
    public void ServerOptions_TryParseNetwork_ParseNetworks_AndIsAdminIpAllowed_EnforcesCidrAndIpv4MappedIpv6()
    {
        // Single IPv4 and IPv6 addresses become /32 and /128 host networks.
        Assert.True(ServerOptions.TryParseNetwork("203.0.113.10", out IPNetwork singleV4));
        Assert.Equal(32, singleV4.PrefixLength);
        Assert.True(singleV4.Contains(IPAddress.Parse("203.0.113.10")));
        Assert.False(singleV4.Contains(IPAddress.Parse("203.0.113.11")));

        // CIDR with non-zero host bits is masked cleanly to its base network.
        Assert.True(ServerOptions.TryParseNetwork("10.66.0.42/24", out IPNetwork cidrV4));
        Assert.Equal(new IPNetwork(IPAddress.Parse("10.66.0.0"), 24), cidrV4);
        Assert.True(cidrV4.Contains(IPAddress.Parse("10.66.0.1")));
        Assert.True(cidrV4.Contains(IPAddress.Parse("10.66.0.254")));
        Assert.False(cidrV4.Contains(IPAddress.Parse("10.66.1.1")));

        // IPv4-mapped IPv6 single IP and CIDR normalize to IPv4.
        Assert.True(ServerOptions.TryParseNetwork("::ffff:203.0.113.10", out IPNetwork mappedSingle));
        Assert.Equal(singleV4, mappedSingle);
        Assert.True(ServerOptions.TryParseNetwork("::ffff:10.66.0.0/120", out IPNetwork mappedCidr));
        Assert.Equal(cidrV4, mappedCidr);

        // Native IPv6 CIDR.
        Assert.True(ServerOptions.TryParseNetwork("2001:db8::/32", out IPNetwork cidrV6));
        Assert.True(cidrV6.Contains(IPAddress.Parse("2001:db8::1")));
        Assert.False(cidrV6.Contains(IPAddress.Parse("2001:db9::1")));

        // Malformed inputs fail cleanly in TryParseNetwork.
        foreach (string? bad in new[] { null, "", "   ", "not-an-ip", "203.0.113.10/33", "203.0.113.10/-1", "10.0.0.1/8/8", "2001:db8::/129" })
        {
            Assert.False(ServerOptions.TryParseNetwork(bad, out _));
        }

        // ParseNetworks throws InvalidOperationException when throwOnInvalid is true (BLR_CU_ADMIN_ALLOWED_IPS behavior).
        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(
            () => ServerOptions.ParseNetworks(
                "203.0.113.10,invalid-cidr/99",
                defaults: null,
                throwOnInvalid: true,
                settingName: "BLR_CU_ADMIN_ALLOWED_IPS"));
        Assert.Contains("BLR_CU_ADMIN_ALLOWED_IPS", ex.Message, StringComparison.Ordinal);

        // Empty allowlist (local dev default) permits all IPs including null.
        ServerOptions openOptions = CreateTestOptions(adminAllowedIps: []);
        Assert.True(openOptions.IsAdminIpAllowed(null));
        Assert.True(openOptions.IsAdminIpAllowed(IPAddress.Parse("198.51.100.7")));

        // Non-empty allowlist matches single IP, CIDR, and IPv4-mapped IPv6, and denies null & unlisted IPs (fail-closed).
        IReadOnlyList<IPNetwork> allowlist = ServerOptions.ParseNetworks(
            "203.0.113.10, 10.66.0.0/24",
            defaults: null,
            throwOnInvalid: true,
            settingName: "BLR_CU_ADMIN_ALLOWED_IPS");
        ServerOptions restrictedOptions = CreateTestOptions(adminAllowedIps: allowlist);

        Assert.True(restrictedOptions.IsAdminIpAllowed(IPAddress.Parse("203.0.113.10")));
        Assert.True(restrictedOptions.IsAdminIpAllowed(IPAddress.Parse("::ffff:203.0.113.10")));
        Assert.True(restrictedOptions.IsAdminIpAllowed(IPAddress.Parse("10.66.0.99")));
        Assert.True(restrictedOptions.IsAdminIpAllowed(IPAddress.Parse("::ffff:10.66.0.99")));
        Assert.False(restrictedOptions.IsAdminIpAllowed(IPAddress.Parse("203.0.113.11")));
        Assert.False(restrictedOptions.IsAdminIpAllowed(IPAddress.Loopback));
        Assert.False(restrictedOptions.IsAdminIpAllowed(null));
    }

    [Fact]
    public void BuildServerApp_MalformedAdminAllowedIps_ThrowsInvalidOperationException()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"blr-cu-bad-allowlist-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var overrides = new Dictionary<string, string?>
            {
                ["BLR_CU_DATA_DIR"] = tempDir,
                ["BLR_CU_BIND_HOST"] = "127.0.0.1",
                ["BLR_CU_ADMIN_PORT"] = "0",
                ["BLR_CU_PUBLIC_PORT"] = "0",
                ["BLR_CU_ADMIN_ALLOWED_IPS"] = "203.0.113.10/32,not-a-valid-cidr"
            };

            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(
                () => Program.BuildServerApp([], overrides, contentRootPath: EndToEndUpdateTests.ResolveServerProjectDirectory()));
            Assert.Contains("BLR_CU_ADMIN_ALLOWED_IPS", ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task DualPortKestrel_AdminAllowlistBlocksLoopbackEvenWithSpoofedHeaders_WhilePublicHealthReturns200()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"blr-cu-allowlist-deny-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        WebApplication? app = null;

        try
        {
            var overrides = new Dictionary<string, string?>
            {
                ["BLR_CU_DATA_DIR"] = tempDir,
                ["BLR_CU_BIND_HOST"] = "127.0.0.1",
                ["BLR_CU_ADMIN_PORT"] = "0",
                ["BLR_CU_PUBLIC_PORT"] = "0",
                ["BLR_CU_ADMIN_ALLOWED_IPS"] = "203.0.113.10/32",
                ["BLR_CU_TRUSTED_PROXIES"] = "127.0.0.1/32,::1/128,172.16.0.0/12"
            };

            app = Program.BuildServerApp([], overrides, contentRootPath: EndToEndUpdateTests.ResolveServerProjectDirectory());
            await app.StartAsync();

            string[] addresses = app.Services
                .GetRequiredService<IServer>()
                .Features
                .Get<IServerAddressesFeature>()?
                .Addresses
                .ToArray() ?? [];
            Assert.Equal(2, addresses.Length);

            using var adminHttp = new HttpClient { BaseAddress = new Uri(addresses[0].TrimEnd('/')) };
            using var publicHttp = new HttpClient { BaseAddress = new Uri(addresses[1].TrimEnd('/')) };

            // Both Admin / and /api/admin/auth/status must return 403 {"error":"forbidden"},
            // even when CF-Connecting-IP and X-Forwarded-For are spoofed to the allowed IP.
            foreach (string path in new[] { "/", "/api/admin/auth/status" })
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, path);
                req.Headers.TryAddWithoutValidation("CF-Connecting-IP", "203.0.113.10");
                req.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.10");
                req.Headers.TryAddWithoutValidation("X-Real-IP", "203.0.113.10");

                using HttpResponseMessage resp = await adminHttp.SendAsync(req);
                Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
                string body = await resp.Content.ReadAsStringAsync();
                using JsonDocument doc = JsonDocument.Parse(body);
                Assert.Equal("forbidden", doc.RootElement.GetProperty("error").GetString());
            }

            // Public listener remains unaffected by BLR_CU_ADMIN_ALLOWED_IPS.
            using HttpResponseMessage healthResp = await publicHttp.GetAsync("/v1/health");
            Assert.Equal(HttpStatusCode.OK, healthResp.StatusCode);
            PublicHealthResponse? health = await healthResp.Content.ReadFromJsonAsync<PublicHealthResponse>(ProtocolJson.Options);
            Assert.NotNull(health);
            Assert.Equal("ok", health.Status);
        }
        finally
        {
            if (app is not null)
            {
                try
                {
                    await app.StopAsync();
                }
                finally
                {
                    await app.DisposeAsync();
                }
            }

            if (Directory.Exists(tempDir))
            {
                try
                {
                    Directory.Delete(tempDir, recursive: true);
                }
                catch
                {
                    // Best-effort cleanup.
                }
            }
        }
    }

    [Fact]
    public async Task DualPortKestrel_AdminAllowlistPermitsLoopbackCidr_Returns200OnAdminRoot()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"blr-cu-allowlist-allow-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        WebApplication? app = null;

        try
        {
            var overrides = new Dictionary<string, string?>
            {
                ["BLR_CU_DATA_DIR"] = tempDir,
                ["BLR_CU_BIND_HOST"] = "127.0.0.1",
                ["BLR_CU_ADMIN_PORT"] = "0",
                ["BLR_CU_PUBLIC_PORT"] = "0",
                ["BLR_CU_ADMIN_ALLOWED_IPS"] = "127.0.0.0/8"
            };

            app = Program.BuildServerApp([], overrides, contentRootPath: EndToEndUpdateTests.ResolveServerProjectDirectory());
            await app.StartAsync();

            string[] addresses = app.Services
                .GetRequiredService<IServer>()
                .Features
                .Get<IServerAddressesFeature>()?
                .Addresses
                .ToArray() ?? [];
            Assert.Equal(2, addresses.Length);

            using var adminHttp = new HttpClient { BaseAddress = new Uri(addresses[0].TrimEnd('/')) };

            using (HttpResponseMessage rootResp = await adminHttp.GetAsync("/"))
            {
                Assert.Equal(HttpStatusCode.OK, rootResp.StatusCode);
                string html = await rootResp.Content.ReadAsStringAsync();
                Assert.Contains("BLRC Client Update Server", html, StringComparison.Ordinal);
            }

            using (HttpResponseMessage authStatusResp = await adminHttp.GetAsync("/api/admin/auth/status"))
            {
                Assert.Equal(HttpStatusCode.OK, authStatusResp.StatusCode);
            }
        }
        finally
        {
            if (app is not null)
            {
                try
                {
                    await app.StopAsync();
                }
                finally
                {
                    await app.DisposeAsync();
                }
            }

            if (Directory.Exists(tempDir))
            {
                try
                {
                    Directory.Delete(tempDir, recursive: true);
                }
                catch
                {
                    // Best-effort cleanup.
                }
            }
        }
    }

    [Fact]
    public void SlidingRateLimiter_ResolveClientIp_HonorsCidrTrustedProxies_AndIgnoresSpoofedHeadersFromUntrustedRemotes()
    {
        IReadOnlyList<IPNetwork> trustedProxies = ServerOptions.ParseNetworks(
            "172.16.0.0/12",
            defaults: [new IPNetwork(IPAddress.Loopback, 32), new IPNetwork(IPAddress.IPv6Loopback, 128)],
            throwOnInvalid: false);

        // 1. Trusted Docker bridge cloudflared container (172.18.0.2 in 172.16.0.0/12) -> honors CF-Connecting-IP.
        var trustedContext = new DefaultHttpContext();
        trustedContext.Connection.RemoteIpAddress = IPAddress.Parse("172.18.0.2");
        trustedContext.Request.Headers["CF-Connecting-IP"] = "198.51.100.42";
        trustedContext.Request.Headers["X-Forwarded-For"] = "203.0.113.5, 172.18.0.2";
        Assert.Equal("198.51.100.42", SlidingRateLimiter.ResolveClientIp(trustedContext, trustedProxies));

        // 2. Trusted proxy arriving as IPv4-mapped IPv6 (::ffff:172.18.0.2) -> also honors CF-Connecting-IP.
        var mappedTrustedContext = new DefaultHttpContext();
        mappedTrustedContext.Connection.RemoteIpAddress = IPAddress.Parse("::ffff:172.18.0.2");
        mappedTrustedContext.Request.Headers["CF-Connecting-IP"] = "198.51.100.88";
        Assert.Equal("198.51.100.88", SlidingRateLimiter.ResolveClientIp(mappedTrustedContext, trustedProxies));

        // 3. Trusted proxy without CF-Connecting-IP walks X-Forwarded-For right-to-left, skipping trusted proxies.
        var xffContext = new DefaultHttpContext();
        xffContext.Connection.RemoteIpAddress = IPAddress.Parse("172.20.1.5");
        xffContext.Request.Headers["X-Forwarded-For"] = "198.51.100.1, 203.0.113.77, 172.20.1.5, 127.0.0.1";
        Assert.Equal("203.0.113.77", SlidingRateLimiter.ResolveClientIp(xffContext, trustedProxies));

        // 4. All-trusted X-Forwarded-For hops fall back to the direct remote address.
        var allTrustedXff = new DefaultHttpContext();
        allTrustedXff.Connection.RemoteIpAddress = IPAddress.Parse("172.20.1.5");
        allTrustedXff.Request.Headers["X-Forwarded-For"] = "127.0.0.1, 172.18.0.9";
        Assert.Equal("172.20.1.5", SlidingRateLimiter.ResolveClientIp(allTrustedXff, trustedProxies));

        // 5. Malformed hop to the right aborts X-Forwarded-For walk instead of trusting spoofed leftmost IP.
        var malformedXff = new DefaultHttpContext();
        malformedXff.Connection.RemoteIpAddress = IPAddress.Parse("172.20.1.5");
        malformedXff.Request.Headers["X-Forwarded-For"] = "198.51.100.1, not-an-ip, 172.18.0.9";
        Assert.Equal("172.20.1.5", SlidingRateLimiter.ResolveClientIp(malformedXff, trustedProxies));

        // 6. Untrusted direct remote (198.51.100.7) -> ignores spoofed CF-Connecting-IP / X-Real-IP / X-Forwarded-For.
        var untrustedContext = new DefaultHttpContext();
        untrustedContext.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.7");
        untrustedContext.Request.Headers["CF-Connecting-IP"] = "203.0.113.99";
        untrustedContext.Request.Headers["X-Real-IP"] = "203.0.113.98";
        untrustedContext.Request.Headers["X-Forwarded-For"] = "203.0.113.97";
        Assert.Equal("198.51.100.7", SlidingRateLimiter.ResolveClientIp(untrustedContext, trustedProxies));
    }

    [Fact]
    public void SlidingRateLimiter_EnforcesMaxBucketsCap_UnderRotatingIpFlood()
    {
        var limiter = new SlidingRateLimiter(TimeSpan.FromMinutes(1), maxBuckets: 10);

        for (int i = 1; i <= 50; i++)
        {
            bool allowed = limiter.TryAcquire("public", $"198.51.100.{i}", maxRequestsPerWindow: 5, out _);
            Assert.True(allowed);
            Assert.InRange(limiter.BucketCount, 1, 10);
        }

        Assert.InRange(limiter.BucketCount, 1, 10);
    }

    [Fact]
    public void ServerOptions_DefaultsBindHostToLoopback_WhenUnset()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"blr-cu-opts-default-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string? priorEnvBindHost = Environment.GetEnvironmentVariable("BLR_CU_BIND_HOST");
        try
        {
            Environment.SetEnvironmentVariable("BLR_CU_BIND_HOST", null);
            IConfiguration emptyConfig = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["BLR_CU_DATA_DIR"] = tempDir
                })
                .Build();

            var fakeEnv = new StubWebHostEnvironment(tempDir);
            ServerOptions options = ServerOptions.FromConfiguration(emptyConfig, fakeEnv);

            Assert.Equal("127.0.0.1", options.BindHost);
            Assert.Equal(IPAddress.Loopback, options.ResolveBindAddress());
        }
        finally
        {
            Environment.SetEnvironmentVariable("BLR_CU_BIND_HOST", priorEnvBindHost);
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task DualPortKestrel_AdminSurface_IgnoresSpoofedForwardedHeadersOnAuthRateLimitAndAudit_AndEmitsCsp()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"blr-cu-admin-hardening-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        WebApplication? app = null;

        try
        {
            var overrides = new Dictionary<string, string?>
            {
                ["BLR_CU_DATA_DIR"] = tempDir,
                ["BLR_CU_BIND_HOST"] = "127.0.0.1",
                ["BLR_CU_ADMIN_PORT"] = "0",
                ["BLR_CU_PUBLIC_PORT"] = "0",
                ["BLR_CU_BOOTSTRAP_SETUP_CODE"] = "HARDEN99",
                ["BLR_CU_AUTH_RATE_LIMIT_PER_MIN"] = "3",
                ["BLR_CU_TRUSTED_PROXIES"] = "127.0.0.1/32,::1/128"
            };

            app = Program.BuildServerApp([], overrides, contentRootPath: EndToEndUpdateTests.ResolveServerProjectDirectory());
            await app.StartAsync();

            string[] addresses = app.Services
                .GetRequiredService<IServer>()
                .Features
                .Get<IServerAddressesFeature>()?
                .Addresses
                .ToArray() ?? [];
            Assert.Equal(2, addresses.Length);

            var cookieContainer = new CookieContainer();
            using var adminHandler = new HttpClientHandler { CookieContainer = cookieContainer };
            using var adminHttp = new HttpClient(adminHandler) { BaseAddress = new Uri(addresses[0].TrimEnd('/')) };

            // 1. Admin root emits strict Content-Security-Policy header and ignores X-Test-Surface on real dual-port Kestrel.
            using (var rootReq = new HttpRequestMessage(HttpMethod.Get, "/"))
            {
                rootReq.Headers.TryAddWithoutValidation(ServerOptions.TestSurfaceHeaderName, "public");
                using HttpResponseMessage rootResp = await adminHttp.SendAsync(rootReq);
                Assert.Equal(HttpStatusCode.OK, rootResp.StatusCode);
                Assert.True(rootResp.Headers.TryGetValues("Content-Security-Policy", out IEnumerable<string>? cspValues));
                string csp = string.Join("; ", cspValues);
                Assert.Contains("default-src 'self'", csp, StringComparison.Ordinal);
                Assert.Contains("script-src 'self'", csp, StringComparison.Ordinal);
                Assert.Contains("frame-ancestors 'none'", csp, StringComparison.Ordinal);
                Assert.Contains("base-uri 'none'", csp, StringComparison.Ordinal);
            }

            // 2. Complete owner setup with spoofed forwarding headers -> audit log MUST record raw 127.0.0.1.
            using (var setupReq = new HttpRequestMessage(HttpMethod.Post, "/api/admin/auth/setup")
            {
                Content = JsonContent.Create(
                    new SetupOwnerRequest("HARDEN99", "owner", "CorrectHorseBatteryStaple!99"),
                    options: ProtocolJson.Options)
            })
            {
                setupReq.Headers.TryAddWithoutValidation("CF-Connecting-IP", "198.51.100.11");
                setupReq.Headers.TryAddWithoutValidation("X-Real-IP", "198.51.100.12");
                setupReq.Headers.TryAddWithoutValidation("X-Forwarded-For", "198.51.100.13");
                using HttpResponseMessage setupResp = await adminHttp.SendAsync(setupReq);
                Assert.Equal(HttpStatusCode.OK, setupResp.StatusCode);
            }

            using (HttpResponseMessage auditResp = await adminHttp.GetAsync("/api/admin/audit"))
            {
                Assert.Equal(HttpStatusCode.OK, auditResp.StatusCode);
                AuditEntryDto[]? entries = await auditResp.Content.ReadFromJsonAsync<AuditEntryDto[]>(ProtocolJson.Options);
                Assert.NotNull(entries);
                AuditEntryDto setupAudit = Assert.Single(entries, static e => e.Action == "setup.owner_created");
                Assert.Equal("127.0.0.1", setupAudit.IpAddress);
            }

            // 3. Burn remaining 2 auth rate-limit attempts with rotating spoofed IPs -> 4th attempt MUST be 429!
            for (int attempt = 1; attempt <= 2; attempt++)
            {
                using var loginReq = new HttpRequestMessage(HttpMethod.Post, "/api/admin/auth/login")
                {
                    Content = JsonContent.Create(
                        new LoginRequest("owner", "wrong-password-attempt"),
                        options: ProtocolJson.Options)
                };
                loginReq.Headers.TryAddWithoutValidation("CF-Connecting-IP", $"198.51.100.{20 + attempt}");
                loginReq.Headers.TryAddWithoutValidation("X-Forwarded-For", $"203.0.113.{20 + attempt}");
                using HttpResponseMessage resp = await adminHttp.SendAsync(loginReq);
                Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
            }

            using (var throttledReq = new HttpRequestMessage(HttpMethod.Post, "/api/admin/auth/login")
            {
                Content = JsonContent.Create(
                    new LoginRequest("owner", "wrong-password-attempt"),
                    options: ProtocolJson.Options)
            })
            {
                throttledReq.Headers.TryAddWithoutValidation("CF-Connecting-IP", "198.51.100.99");
                throttledReq.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.99");
                using HttpResponseMessage throttledResp = await adminHttp.SendAsync(throttledReq);
                Assert.Equal(HttpStatusCode.TooManyRequests, throttledResp.StatusCode);
            }
        }
        finally
        {
            if (app is not null)
            {
                try
                {
                    await app.StopAsync();
                }
                finally
                {
                    await app.DisposeAsync();
                }
            }

            if (Directory.Exists(tempDir))
            {
                try
                {
                    Directory.Delete(tempDir, recursive: true);
                }
                catch
                {
                    // Best-effort cleanup.
                }
            }
        }
    }

    private sealed class StubWebHostEnvironment(string contentRootPath) : IWebHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Production";
        public string ApplicationName { get; set; } = "BlrClientUpdate.Server";
        public string WebRootPath { get; set; } = Path.Combine(contentRootPath, "wwwroot");
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = contentRootPath;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static ServerOptions CreateTestOptions(IReadOnlyList<IPNetwork> adminAllowedIps) =>
        new()
        {
            DataDir = Path.GetTempPath(),
            AdminPort = BlrConstants.DefaultAdminPort,
            PublicPort = BlrConstants.DefaultPublicPort,
            BindHost = "127.0.0.1",
            SinglePortTestMode = false,
            BootstrapSetupCode = null,
            PublicRateLimitPerMinute = 600,
            AuthRateLimitPerMinute = 20,
            TrustedProxies = [],
            AdminAllowedIps = adminAllowedIps
        };
}
