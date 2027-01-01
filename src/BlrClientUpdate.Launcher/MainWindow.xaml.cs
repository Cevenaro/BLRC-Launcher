using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using BlrClientUpdate.P2P;
using BlrClientUpdate.Protocol;
using Microsoft.Win32;

namespace BlrClientUpdate.Launcher;

public partial class MainWindow : Window
{
    private static readonly SolidColorBrush EmeraldPillBg = CreateFrozenBrush(0x06, 0x4E, 0x3B);
    private static readonly SolidColorBrush EmeraldPillBorder = CreateFrozenBrush(0x05, 0x96, 0x69);
    private static readonly SolidColorBrush EmeraldPillFg = CreateFrozenBrush(0x34, 0xD3, 0x99);

    private static readonly SolidColorBrush OrangePillBg = CreateFrozenBrush(0x43, 0x14, 0x07);
    private static readonly SolidColorBrush OrangePillBorder = CreateFrozenBrush(0xCF, 0x52, 0x16);
    private static readonly SolidColorBrush OrangePillFg = CreateFrozenBrush(0xFF, 0x8A, 0x4F);

    private static readonly SolidColorBrush RosePillBg = CreateFrozenBrush(0x45, 0x0A, 0x0A);
    private static readonly SolidColorBrush RosePillBorder = CreateFrozenBrush(0x99, 0x1B, 0x1B);
    private static readonly SolidColorBrush RosePillFg = CreateFrozenBrush(0xF8, 0x71, 0x71);

    private static readonly SolidColorBrush SlatePillBg = CreateFrozenBrush(0x1B, 0x2A, 0x33);
    private static readonly SolidColorBrush SlatePillBorder = CreateFrozenBrush(0x35, 0x50, 0x5E);
    private static readonly SolidColorBrush SlatePillFg = CreateFrozenBrush(0xA3, 0xB2, 0xB9);

    private static readonly TimeSpan GameLoginTimeout = TimeSpan.FromSeconds(6);

    private readonly LauncherSettingsService _settingsService = new();
    private readonly ClientPatchService _patchService = new();
    private readonly CommunityService _community = new();
    private readonly LauncherUpdateService _launcherUpdateService = new();
    private readonly ObservableCollection<FileRowViewModel> _fileRows = [];

    private static readonly TimeSpan PlayersOnlineInterval = TimeSpan.FromMinutes(1);

    private LauncherSettings _settings;
    private ClientCheckResult? _lastCheckResult;
    private LauncherRelease? _launcherRelease;

    private bool _isStockExeVerified;
    private bool _isVerifyingExe;
    private bool _isCheckingUpdates;
    private bool _isApplyingUpdate;
    private bool _isReplacingLauncher;
    private bool _isLaunching;
    private bool _isGameRunning;
    private bool _isStoppingHostedServer;
    private bool _isSwitchingServices;
    private bool _servicesRun;      // a Main Server answers on this PC, ours or another one
    private bool _isShutdownInProgress;
    private bool _forceClosing;
    private bool _suppressServerSelectionChanged;
    private bool _suppressAutoStopChanged;
    private bool _suppressScopeFixChanged;
    private bool _suppressScopeFixScaleChanged;

    private bool HasActiveHostedServer => _helperClient is { HasActiveHostedMatch: true };

    private readonly CancellationTokenSource _closed = new();
    private CancellationTokenSource? _checkCts;
    private CancellationTokenSource? _updateCts;
    private CancellationTokenSource? _serverProbeCts;
    private CancellationTokenSource? _gameWatchCts;

    private readonly LocalMain _localMain = new();
    private LoginPipeServer? _loginPipe;
    private HelperSessionClient? _helperClient;
    private Process? _gameProcess;

    public MainWindow()
    {
        InitializeComponent();
        Title = BlrConstants.LauncherDisplayTitle;
        LauncherTitleText.Text = BlrConstants.LauncherDisplayTitle;
        if (BlrConstants.Version.IsBeta)
        {
            BetaBar.Visibility = Visibility.Visible;
            Height += 44;
        }

        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);

        FilesDataGrid.ItemsSource = _fileRows;

        _settings = _settingsService.Load();
        ModsPage.Initialize(
            _community, () => _isStockExeVerified ? CreateModService(GetSelectedServer().Host) : null, _closed.Token);
        ModsPage.MemberChanged += (_, _) => ShowCommunityMember();
        ServersPage.Saved += OnServersSaved;
        UpdateAddressPage.Saved += OnUpdateAddressSaved;
        NodePage.StateChanged += (_, _) => ShowNodeState();
        NodePage.Initialize(() => _isStockExeVerified ? _settings.Install : string.Empty, GetSelectedServer, StartServicesAsync, _closed.Token);
        SetP2pBadge("standby", BadgeStyle.Neutral);
        ApplyInitialSettingsToUi();
        ShowNodeState();

        Loaded += OnWindowLoaded;
        SourceInitialized += (_, _) => WindowTheme.UseDarkTitleBar(this);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_isShutdownInProgress || _isReplacingLauncher)
        {
            e.Cancel = true;
            return;
        }

        if (!_forceClosing && _helperClient is { HasActiveHostedMatch: true })
        {
            MessageBoxResult confirm = MessageBox.Show(
                this,
                "Server still running, are you sure you want to close?\n\nClosing the launcher will shut down your hosted server.",
                "BLRC Launcher",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);

            if (confirm != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }

            e.Cancel = true;
            _isShutdownInProgress = true;
            _forceClosing = true;
            _ = ShutdownHostedServerAndCloseAsync();
            return;
        }

        if (!_forceClosing && _isGameRunning && _localMain.CanStop && LocalMain.IsLocal(GetSelectedServer().Host) &&
            MessageBox.Show(
                this,
                "You are still playing on Localhost, are you sure you want to close?\n\nClosing the launcher stops the local server.",
                BlrConstants.LauncherDisplayTitle,
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            e.Cancel = true;
            return;
        }

        if (!_forceClosing && !NodePage.ConfirmClose())
        {
            e.Cancel = true;
            return;
        }

        _checkCts?.Cancel();
        _updateCts?.Cancel();
        _serverProbeCts?.Cancel();
        _gameWatchCts?.Cancel();
        _closed.Cancel();
        TeardownP2pSessionSync();
        _localMain.Stop();
        _patchService.Dispose();
        _community.Dispose();
        _launcherUpdateService.Dispose();
        base.OnClosing(e);
    }

    private async Task ShutdownHostedServerAndCloseAsync()
    {
        try
        {
            _checkCts?.Cancel();
            _updateCts?.Cancel();
            _serverProbeCts?.Cancel();
            _gameWatchCts?.Cancel();

            StopHostedServerButton.IsEnabled = false;
            PlayButton.IsEnabled = false;
            StatusTextBlock.Text = "Shutting down hosted server before closing...";

            Task shutdownTask = Task.Run(async () =>
            {
                HelperSessionClient? helper = _helperClient;
                if (helper is not null)
                {
                    try
                    {
                        await Task.WhenAny(
                            helper.StopHostedMatchAsync(),
                            Task.Delay(TimeSpan.FromSeconds(3))).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Best-effort graceful stop; teardown below will force-dispose.
                    }
                }

                await TeardownP2pSessionAsync().ConfigureAwait(false);
            });

            await Task.WhenAny(shutdownTask, Task.Delay(TimeSpan.FromSeconds(5)));
        }
        catch
        {
            // Best-effort cleanup; kill-on-close Job Object terminates headless BLR.exe on process exit.
        }
        finally
        {
            _isShutdownInProgress = false;
            await Dispatcher.InvokeAsync(Close);
        }
    }

    private void ApplyInitialSettingsToUi()
    {
        InstallPathBox.Text = _settings.Install;
        OptionsTextBox.Text = _settings.Args;

        _suppressScopeFixChanged = true;
        try
        {
            ScopeFixCheckBox.IsChecked = _settings.ScopeFix302;
        }
        finally
        {
            _suppressScopeFixChanged = false;
        }

        _suppressScopeFixScaleChanged = true;
        try
        {
            ScopeFixScaleSlider.Value = LauncherSettingsService.NormalizeScopeFixScale(_settings.ScopeFixScale);
            ScopeFixScaleText.Text = ScopeFixScaleSlider.Value.ToString("0.00", CultureInfo.InvariantCulture);
        }
        finally
        {
            _suppressScopeFixScaleChanged = false;
        }

        _suppressAutoStopChanged = true;
        try
        {
            AutoStopOnLeaveCheckBox.IsChecked = _settings.AutoStopHostedServerOnLeave;
        }
        finally
        {
            _suppressAutoStopChanged = false;
        }

        if (!string.IsNullOrEmpty(_settings.InstalledRelease))
        {
            SetPatchBadge(_settings.InstalledRelease, BadgeStyle.Neutral, string.Empty);
        }
        else
        {
            SetPatchBadge("unverified", BadgeStyle.Neutral, string.Empty);
        }

        PopulateServerCombo();
        ServersPage.Show(_settings.Servers);
        UpdateAddressPage.Show(_settings.UpdateUrl, _settings.PublisherKey);
        RefreshActionStates();
    }

    private async void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        LauncherSwap.ReportStarted(Environment.GetCommandLineArgs());
        if (LauncherSwap.GetProgramPath() is string program)
        {
            _ = LauncherSwap.CleanUpAsync(program);
        }

        _ = CheckForLauncherUpdateAsync();
        _ = ProbeSelectedServerAsync();
        _ = RefreshCommunityMemberAsync();
        await VerifyConfiguredInstallAndCheckAsync();
    }

    private async Task RefreshCommunityMemberAsync()
    {
        try
        {
            await _community.RefreshMemberAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is CommunityException or OperationCanceledException or ObjectDisposedException)
        {
            // The launcher works without the site. The player stays signed in as last seen.
        }

        ModsPage.ShowAccount();
    }

    private void ShowCommunityMember()
    {
        CommunityMember? member = _community.Member;
        string server = GetSelectedServer().Host;
        SignInText.Text = member switch
        {
            _ when LocalMain.IsLocal(server) => "Only on this PC, without an account. PLAY starts the server, then log in with any name and password.",
            _ when !CommunityService.IsGameServer(server) => "Press PLAY and sign in inside the game.",
            null => "Log in with your browser to go straight into the game, or press PLAY and sign in inside the game.",
            { Linked: false } => $"Logged in as {member.Name}. Link your game account to go straight into the game.",
            _ when !GameLauncher.CanSkipLoginScreen(_settings.Install) =>
                $"Logged in as {member.Name}. Your game files can't skip the login screen yet. PLAY fills in your login, then click LOGIN.",
            _ => $"Logged in as {member.Name}. PLAY takes you straight into the game on the US / AU server."
        };
        AccountNameText.Text = member?.Name ?? "Log in";
        AccountStateText.Text = member is null ? "Not logged in" : "Logged in";
    }

    private void OnAccountClick(object sender, RoutedEventArgs e) => ModsTab.IsChecked = true;

    private void ShowNodeState()
    {
        NodeDot.Fill = NodePage.StateBrush;
        NodeStateText.Text = NodePage.StateText;
    }

    /// <summary>Returns whether the game can log in by itself on this server.</summary>
    private async Task<bool> PrepareGameLoginAsync(string serverHost)
    {
        if (!CommunityService.IsGameServer(serverHost) ||
            !GameLauncher.HasProxyDll(_settings.Install))
        {
            return false;
        }

        using var timeout = new CancellationTokenSource(GameLoginTimeout);
        return await _community.PrepareGameLoginAsync(timeout.Token);
    }

    private async Task VerifyConfiguredInstallAndCheckAsync()
    {
        string configuredInstall = (_settings.Install ?? string.Empty).Trim();
        if (configuredInstall.Length == 0)
        {
            _isStockExeVerified = false;
            SetFileRows([], "Find stock v1.40 BLR.exe (Live\\Binaries\\Win32\\BLR.exe) to enable updates and play.");
            SetPatchBadge("game not found", BadgeStyle.Neutral, string.Empty);
            StatusTextBlock.Text = "Click Find BLR.exe and select your stock v1.40 Binaries\\Win32\\BLR.exe.";
            UpdateProgressBar.Value = 0;
            RefreshActionStates();
            return;
        }

        _isVerifyingExe = true;
        StatusTextBlock.Text = "Verifying stock v1.40 BLR.exe...";
        RefreshActionStates();

        try
        {
            string verifiedLive = await StockExeVerifier.VerifyStockExeAsync(configuredInstall);
            _isStockExeVerified = true;
            _settings.Install = verifiedLive;
            InstallPathBox.Text = verifiedLive;
        }
        catch (StockExeException ex)
        {
            _isStockExeVerified = false;
            SetPatchBadge("exe rejected", BadgeStyle.Error, string.Empty);
            SetFileRows([], ex.Message);
            StatusTextBlock.Text = ex.Message;
            UpdateProgressBar.Value = 0;
            return;
        }
        finally
        {
            _isVerifyingExe = false;
            RefreshActionStates();
        }

        await RunUpdateCheckAsync();
    }

    private async void OnLocateExeClick(object sender, RoutedEventArgs e)
    {
        if (_isApplyingUpdate || _isLaunching)
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = "Locate stock v1.40 BLR.exe",
            Filter = "BLR.exe|BLR.exe|Executable Files (*.exe)|*.exe",
            CheckFileExists = true,
            CheckPathExists = true
        };

        string existingInstall = (InstallPathBox.Text ?? string.Empty).Trim();
        if (existingInstall.Length > 0)
        {
            string win32Candidate = Path.Combine(existingInstall, "Binaries", "Win32");
            if (Directory.Exists(win32Candidate))
            {
                dialog.InitialDirectory = win32Candidate;
            }
            else if (Directory.Exists(existingInstall))
            {
                dialog.InitialDirectory = existingInstall;
            }
        }

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        _isVerifyingExe = true;
        StatusTextBlock.Text = "Verifying selected BLR.exe SHA-256...";
        RefreshActionStates();

        string verifiedLiveRoot;
        try
        {
            // Hashes and validates BLR.exe BEFORE touching launcher.json.
            verifiedLiveRoot = await _settingsService.VerifyAndSaveInstallAsync(dialog.FileName, _settings);
        }
        catch (StockExeException ex)
        {
            _isVerifyingExe = false;
            RefreshActionStates();
            StatusTextBlock.Text = _isStockExeVerified
                ? "Kept previous verified Live directory."
                : ex.Message;

            MessageBox.Show(
                this,
                ex.Message,
                BlrConstants.LauncherDisplayTitle,
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            return;
        }
        finally
        {
            _isVerifyingExe = false;
        }

        _isStockExeVerified = true;
        InstallPathBox.Text = verifiedLiveRoot;
        RefreshActionStates();

        await RunUpdateCheckAsync();
    }

    private async void OnUpdateAddressSaved(object? sender, EventArgs e)
    {
        _settings.UpdateUrl = UpdateAddressPage.UpdatedUpdateUrl;
        _settings.PublisherKey = UpdateAddressPage.UpdatedPublisherKey;
        SaveCurrentUiFieldsToSettings();

        if (_isStockExeVerified)
        {
            await RunUpdateCheckAsync();
        }
        else
        {
            StatusTextBlock.Text = "Update settings saved. Find stock BLR.exe to check for updates.";
        }
    }

    private async void OnCheckClick(object sender, RoutedEventArgs e)
    {
        if (!_isStockExeVerified || _isApplyingUpdate || _isLaunching)
        {
            return;
        }

        _ = CheckForLauncherUpdateAsync();
        await RunUpdateCheckAsync();
    }

    private async Task CheckForLauncherUpdateAsync()
    {
        if (LauncherSwap.GetProgramPath() is null)
        {
            return;
        }

        _launcherRelease = await _launcherUpdateService.CheckAsync();
        if (_launcherRelease is not null)
        {
            LauncherUpdateText.Text =
                $"Launcher {_launcherRelease.Version.DisplayText} is available " +
                $"({FileSizeFormatter.FormatBytes(_launcherRelease.Size)}).";
        }

        LauncherUpdateBar.Visibility = _launcherRelease is null ? Visibility.Collapsed : Visibility.Visible;
        RefreshActionStates();
    }

    private async void OnLauncherUpdateClick(object sender, RoutedEventArgs e)
    {
        if (_launcherRelease is not { } release ||
            LauncherSwap.GetProgramPath() is not string program ||
            _isApplyingUpdate || _isLaunching || _isGameRunning || HasActiveHostedServer)
        {
            return;
        }

        _checkCts?.Cancel();
        _updateCts?.Cancel();
        _updateCts?.Dispose();
        var cts = new CancellationTokenSource();
        _updateCts = cts;
        _isApplyingUpdate = true;
        RefreshActionStates();

        string versionText = release.Version.DisplayText;
        var progress = new Progress<double>(fraction =>
        {
            UpdateProgressBar.Value = fraction * 100.0;
            StatusTextBlock.Text = $"Downloading launcher {versionText} ({fraction:P0})...";
        });

        try
        {
            string download = LauncherSwap.GetDownloadPath(program);
            await _launcherUpdateService.DownloadAsync(release, download, progress, cts.Token);

            StatusTextBlock.Text = $"Starting launcher {versionText}...";
            SaveCurrentUiFieldsToSettings();
            _isReplacingLauncher = true;
            await LauncherSwap.InstallAndStartAsync(program, download);

            // The new launcher is open now.
            _isReplacingLauncher = false;
            Close();
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // The window is closing.
        }
        catch (Exception ex) when (ex is ClientUpdateException or IOException or UnauthorizedAccessException)
        {
            UpdateProgressBar.Value = 0;
            StatusTextBlock.Text = "The launcher was not updated.";
            MessageBox.Show(
                this,
                $"The launcher was not updated.\n\n{ex.Message}",
                BlrConstants.LauncherDisplayTitle,
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        finally
        {
            _isReplacingLauncher = false;
            _isApplyingUpdate = false;
            RefreshActionStates();
        }
    }

    private async Task RunUpdateCheckAsync()
    {
        if (!_isStockExeVerified || _isApplyingUpdate)
        {
            return;
        }

        _checkCts?.Cancel();
        _checkCts?.Dispose();
        var cts = new CancellationTokenSource();
        _checkCts = cts;

        _isCheckingUpdates = true;
        _lastCheckResult = null;
        UpdateProgressBar.Value = 0;
        StatusTextBlock.Text = "Checking update server...";
        RefreshActionStates();

        try
        {
            ClientCheckResult result = await _patchService.CheckForUpdatesAsync(
                _settings.UpdateUrl,
                _settings.Install,
                _settings.EffectivePublisherKey,
                BlrConstants.Version.IsBeta ? ReleaseTrack.Beta : ReleaseTrack.Live,
                cts.Token);

            if (cts.IsCancellationRequested)
            {
                return;
            }

            ApplyCheckResultToUi(result);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // Superseded by a newer check or window close.
        }
        catch (Exception ex)
        {
            _lastCheckResult = null;
            UpdateProgressBar.Value = 0;
            SetPatchBadge(
                string.IsNullOrEmpty(_settings.InstalledRelease) ? "update error" : _settings.InstalledRelease,
                BadgeStyle.Error,
                string.Empty);
            SetFileRows([], ex.Message);
            StatusTextBlock.Text = ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_checkCts, cts))
            {
                _isCheckingUpdates = false;
                RefreshActionStates();
            }
        }
    }

    private void ApplyCheckResultToUi(ClientCheckResult result)
    {
        _lastCheckResult = result;

        switch (result.Status)
        {
            case ClientCheckStatus.NoServerConfigured:
                UpdateProgressBar.Value = 0;
                SetPatchBadge(
                    string.IsNullOrEmpty(_settings.InstalledRelease) ? "offline / local" : _settings.InstalledRelease,
                    BadgeStyle.Neutral,
                    string.Empty);
                SetFileRows(
                    [],
                    "No Update Server URL configured. Set one under Update address, or click PLAY to start offline.");
                StatusTextBlock.Text = result.Message;
                break;

            case ClientCheckStatus.ServerUnreachable:
                UpdateProgressBar.Value = 0;
                SetPatchBadge(
                    string.IsNullOrEmpty(_settings.InstalledRelease) ? "server offline" : _settings.InstalledRelease,
                    BadgeStyle.Neutral,
                    "offline");
                if (_fileRows.Count == 0)
                {
                    SetFileRows([], "Update server is unreachable. Verified stock BLR.exe is ready to launch.");
                }
                StatusTextBlock.Text = result.Message;
                break;

            case ClientCheckStatus.NoReleasePublished:
                UpdateProgressBar.Value = 0;
                SetPatchBadge("no release", BadgeStyle.Neutral, string.Empty);
                SetFileRows([], result.Message);
                StatusTextBlock.Text = result.Message;
                break;

            case ClientCheckStatus.UpToDate:
                UpdateProgressBar.Value = 100;
                _settings.InstalledRelease = result.Version;
                SaveCurrentUiFieldsToSettings();
                SetPatchBadge(result.Version, BadgeStyle.Success, "verified");
                SetFileRows(result.Items, "No files tracked in this release.");
                StatusTextBlock.Text = string.IsNullOrWhiteSpace(result.Notes)
                    ? result.Message
                    : $"{result.Message} — {result.Notes}";
                break;

            case ClientCheckStatus.UpdateAvailable:
                UpdateProgressBar.Value = 0;
                SetPatchBadge("update available", BadgeStyle.Warning, result.Version);
                SetFileRows(result.Items, string.Empty);
                StatusTextBlock.Text = string.IsNullOrWhiteSpace(result.Notes)
                    ? $"{result.Version}: {result.Message}"
                    : $"{result.Version}: {result.Message} — {result.Notes}";
                break;
        }
    }

    private async void OnUpdateClick(object sender, RoutedEventArgs e)
    {
        if (!_isStockExeVerified ||
            _isApplyingUpdate ||
            _isLaunching ||
            _lastCheckResult is not { NeedsUpdate: true } targetCheck)
        {
            return;
        }

        await ApplyUpdateAsync(targetCheck, _settings.UpdateUrl, _settings.EffectivePublisherKey);
    }

    /// <summary>Puts the files of the live release back, so launcher v1.0.7 finds the game as it left it.</summary>
    private async void OnBackToLiveClick(object sender, RoutedEventArgs e)
    {
        if (!_isStockExeVerified || _isApplyingUpdate || _isCheckingUpdates || _isLaunching || _isGameRunning || HasActiveHostedServer)
        {
            return;
        }

        ClientCheckResult live;
        _isCheckingUpdates = true;
        StatusTextBlock.Text = "Checking the live files...";
        RefreshActionStates();
        try
        {
            live = await _patchService.CheckForUpdatesAsync(
                LauncherSettingsService.V107UpdateUrl,
                _settings.Install,
                LauncherSettingsService.DefaultPublisherPublicKey,
                ReleaseTrack.Live);
        }
        catch (Exception ex)
        {
            StatusTextBlock.Text = ex.Message;
            return;
        }
        finally
        {
            _isCheckingUpdates = false;
            RefreshActionStates();
        }

        if (live.Manifest is null)
        {
            StatusTextBlock.Text = live.Message;
            return;
        }

        if (live.NeedsUpdate)
        {
            MessageBoxResult confirm = MessageBox.Show(
                this,
                $"Put the live files ({live.Version}) back?\n\n" +
                $"Download: {live.FilesToDownloadCount} file(s), {FileSizeFormatter.FormatBytes(live.TotalBytesToDownload)}\n" +
                $"Beta files to remove: {live.LeftoverBetaFiles.Count}\n\n" +
                "To test the beta again later, click Check again and then Update.",
                BlrConstants.LauncherDisplayTitle,
                MessageBoxButton.OKCancel,
                MessageBoxImage.Question);
            if (confirm != MessageBoxResult.OK ||
                !await ApplyUpdateAsync(live, LauncherSettingsService.V107UpdateUrl, LauncherSettingsService.DefaultPublisherPublicKey))
            {
                StatusTextBlock.Text = "The live files were not put back.";
                return;
            }
        }

        // The Update button belongs to the beta release, so it needs a new check first.
        _lastCheckResult = null;
        _settings.InstalledRelease = live.Version;
        SaveCurrentUiFieldsToSettings();
        SetPatchBadge(live.Version, BadgeStyle.Success, "live files");
        StatusTextBlock.Text = $"The live files ({live.Version}) are back. You can close the beta and play with the live launcher.";
        RefreshActionStates();
    }

    private async Task<bool> ApplyUpdateAsync(ClientCheckResult targetCheck, string updateUrl, string publisherKey)
    {
        _checkCts?.Cancel();
        _updateCts?.Cancel();
        _updateCts?.Dispose();
        var cts = new CancellationTokenSource();
        _updateCts = cts;

        _isApplyingUpdate = true;
        UpdateProgressBar.Value = 0;
        SetPatchBadge("updating...", BadgeStyle.Warning, targetCheck.Version);
        StatusTextBlock.Text = $"Preparing delta update for {targetCheck.Version}...";
        RefreshActionStates();

        var progress = new Progress<UpdateProgressReport>(report =>
        {
            UpdateProgressBar.Value = report.Fraction * 100.0;
            if (!string.IsNullOrEmpty(report.StatusText))
            {
                StatusTextBlock.Text = report.StatusText;
            }
        });

        try
        {
            ClientCheckResult updated = await _patchService.ApplyDeltaUpdateAsync(
                updateUrl,
                _settings.Install,
                targetCheck,
                publisherKey,
                progress,
                cts.Token);

            _lastCheckResult = updated;
            _settings.InstalledRelease = updated.Version;
            SaveCurrentUiFieldsToSettings();

            UpdateProgressBar.Value = 100;
            SetPatchBadge(updated.Version, BadgeStyle.Success, "updated");
            SetFileRows(updated.Items, "No files tracked in this release.");
            StatusTextBlock.Text = updated.Message;
            return true;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            UpdateProgressBar.Value = 0;
            StatusTextBlock.Text = "Update cancelled.";
        }
        catch (StockExeException ex)
        {
            _isStockExeVerified = false;
            UpdateProgressBar.Value = 0;
            SetPatchBadge("exe rejected", BadgeStyle.Error, string.Empty);
            StatusTextBlock.Text = ex.Message;
            MessageBox.Show(
                this,
                ex.Message,
                BlrConstants.LauncherDisplayTitle,
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        catch (LockedFileException ex)
        {
            UpdateProgressBar.Value = 0;
            SetPatchBadge("update available", BadgeStyle.Warning, targetCheck.Version);
            StatusTextBlock.Text = ex.Message;
            MessageBox.Show(
                this,
                ex.Message,
                BlrConstants.LauncherDisplayTitle,
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            UpdateProgressBar.Value = 0;
            SetPatchBadge("update available", BadgeStyle.Warning, targetCheck.Version);
            StatusTextBlock.Text = ex.Message;
            MessageBox.Show(
                this,
                ex.Message,
                BlrConstants.LauncherDisplayTitle,
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            _isApplyingUpdate = false;
            RefreshActionStates();
        }

        return false;
    }

    private void PopulateServerCombo()
    {
        _suppressServerSelectionChanged = true;
        try
        {
            ServerComboBox.ItemsSource = null;
            ServerComboBox.ItemsSource = _settings.Servers;

            int selectedIndex = _settings.Servers.FindIndex(
                s => string.Equals(s.Name, _settings.Selected, StringComparison.Ordinal));
            ServerComboBox.SelectedIndex = selectedIndex >= 0 ? selectedIndex : 0;
        }
        finally
        {
            _suppressServerSelectionChanged = false;
        }
    }

    private ServerEntry GetSelectedServer()
    {
        if (ServerComboBox.SelectedItem is ServerEntry selected)
        {
            return selected;
        }

        return _settings.Servers.Count > 0
            ? _settings.Servers[0]
            : LauncherSettingsService.GetDefaultServers()[0];
    }

    private void OnServerSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressServerSelectionChanged)
        {
            return;
        }

        ServerEntry selected = GetSelectedServer();
        _settings.Selected = selected.Name;
        _ = ProbeSelectedServerAsync();
    }

    private async Task ProbeSelectedServerAsync()
    {
        _serverProbeCts?.Cancel();
        _serverProbeCts?.Dispose();
        var cts = new CancellationTokenSource();
        _serverProbeCts = cts;
        CancellationToken ct = cts.Token;

        ServerEntry target = GetSelectedServer();
        (_, int port) = GameLauncher.SplitHostPort(target.Host);
        bool local = LocalMain.IsLocal(target.Host);
        ShowCommunityMember();
        RefreshServiceButtons();
        SetServerReachabilityBadge("Checking", BadgeStyle.Neutral);
        PlayersOnlineBox.Visibility = Visibility.Collapsed;

        try
        {
            string? gameHost = local ? await _localMain.FindAsync(target.Host, ct) : target.Host;
            ct.ThrowIfCancellationRequested();
            if (gameHost is null)
            {
                ShowServicesStopped();
                return;
            }

            bool online = await GameLauncher.CheckServerOnlineAsync(
                gameHost,
                TimeSpan.FromSeconds(2),
                ct);

            if (cts.IsCancellationRequested)
            {
                return;
            }

            _servicesRun = local && online;
            RefreshServiceButtons();
            SetServerReachabilityBadge(
                online && gameHost == LocalMain.GameHost ? "Online, any name and password works"
                    : online ? "Online" : $"Offline (port {port} does not answer)",
                online ? BadgeStyle.Success : BadgeStyle.Error);

            while (online)
            {
                int? players = await PlayersOnline.ReadAsync(target.Host, ct);
                ct.ThrowIfCancellationRequested();
                PlayersOnlineText.Text = players is { } count ? PlayersOnline.Describe(count) : string.Empty;
                PlayersOnlineBox.Visibility = players is null ? Visibility.Collapsed : Visibility.Visible;
                await Task.Delay(PlayersOnlineInterval, ct);
                if (local && await _localMain.FindAsync(target.Host, ct) is null)
                {
                    ct.ThrowIfCancellationRequested();
                    ShowServicesStopped();
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // Superseded by newer server selection, or the window is closing.
        }
    }

    private void ShowServicesStopped()
    {
        _servicesRun = false;
        RefreshServiceButtons();
        PlayersOnlineBox.Visibility = Visibility.Collapsed;
        SetServerReachabilityBadge("Stopped. PLAY starts it", BadgeStyle.Neutral);
    }

    private void RefreshServiceButtons()
    {
        LocalServicesRow.Visibility = LocalMain.IsLocal(GetSelectedServer().Host) ? Visibility.Visible : Visibility.Collapsed;
        StartServicesButton.IsEnabled = !_servicesRun && !_isSwitchingServices && !_isLaunching;
        StopServicesButton.IsEnabled =
            _localMain.CanStop && !_isSwitchingServices && !_isLaunching && !_isGameRunning && !HasActiveHostedServer;
    }

    private async void OnStartServicesClick(object sender, RoutedEventArgs e) => await StartServicesAsync();

    private async Task StartServicesAsync()
    {
        try
        {
            await GetGameHostAsync(GetSelectedServer());
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or IOException or UnauthorizedAccessException)
        {
            StatusTextBlock.Text = ex.Message;
        }
    }

    /// <summary>The address for the game. On Localhost this starts the local Main Server when none runs.</summary>
    private async Task<string> GetGameHostAsync(ServerEntry server)
    {
        if (!LocalMain.IsLocal(server.Host))
        {
            return server.Host;
        }

        _serverProbeCts?.Cancel();
        _isSwitchingServices = true;
        RefreshServiceButtons();
        SetServerReachabilityBadge("Starting", BadgeStyle.Neutral);
        try
        {
            string gameHost = await _localMain.StartAsync(server.Host);
            _ = ProbeSelectedServerAsync();
            return gameHost;
        }
        catch
        {
            _servicesRun = false;
            SetServerReachabilityBadge("Could not start", BadgeStyle.Error);
            throw;
        }
        finally
        {
            _isSwitchingServices = false;
            RefreshServiceButtons();
        }
    }

    private async void OnStopServicesClick(object sender, RoutedEventArgs e)
    {
        _isSwitchingServices = true;
        RefreshServiceButtons();
        SetServerReachabilityBadge("Stopping", BadgeStyle.Neutral);
        await Task.Run(_localMain.Stop);
        _isSwitchingServices = false;
        _ = ProbeSelectedServerAsync();
    }

    private void OnServersSaved(object? sender, EventArgs e)
    {
        string previouslySelected = GetSelectedServer().Name;
        _settings.Servers = ServersPage.ParsedServers.ToList();
        _settings.Selected = _settings.Servers.Any(s => string.Equals(s.Name, previouslySelected, StringComparison.Ordinal))
            ? previouslySelected
            : _settings.Servers[0].Name;

        SaveCurrentUiFieldsToSettings();
        PopulateServerCombo();
        _ = ProbeSelectedServerAsync();
    }

    private ModService CreateModService(string serverHost) => new(_settings.Install, serverHost, _settings.EffectivePublisherKey);

    private async Task MoveKnownMapsAsync(ModService mods)
    {
        if (ModsPage.IsBusy)
        {
            return;     // The Mods tab is changing the same folders.
        }

        try
        {
            await mods.RefreshAsync();
            await Task.Run(() => mods.MoveKnownMapsAsync());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException or OperationCanceledException or JsonException or InvalidDataException)
        {
            // The maps stay where they are, and the Mods screen shows the reason.
        }
    }

    private static LoginPipeServer CreateLoginPipe(HelperSessionClient helper, ModService mods)
    {
        var pipe = new LoginPipeServer();
        pipe.TokenReceived += tokenMsg => helper.UpdateToken(tokenMsg.Token, tokenMsg.UserId, tokenMsg.Account);
        pipe.LogoutReceived += helper.OnExplicitLogout;
        pipe.CheckMods = ids =>
        {
            helper.ModsSupported = true;
            return ids.Count == 0 ? [] : mods.FindProblemsAsync(ids).GetAwaiter().GetResult();
        };
        helper.OpenMods = mods.OpenAsync;
        pipe.ListMenuMods = () =>
        {
            IReadOnlyList<ModDescriptor> menu = mods.ListForMenuAsync().GetAwaiter().GetResult();
            helper.SetMenuModsAsync([.. menu.Select(MenuMod.Of)]).GetAwaiter().GetResult();
            return ModService.MenuLines(menu);
        };
        pipe.Start();
        return pipe;
    }

    private async void OnPlayClick(object sender, RoutedEventArgs e)
    {
        if (!_isStockExeVerified || _isApplyingUpdate || _isLaunching || _isGameRunning)
        {
            return;
        }

        string cleanedArgs = LauncherSettingsService.StripCredentialTokens(OptionsTextBox.Text);
        if (!string.Equals(OptionsTextBox.Text, cleanedArgs, StringComparison.Ordinal))
        {
            OptionsTextBox.Text = cleanedArgs;
        }

        ServerEntry server = GetSelectedServer();
        SaveCurrentUiFieldsToSettings();

        _isLaunching = true;
        RefreshActionStates();

        try
        {
            string gameHost = await GetGameHostAsync(server);
            bool online = await GameLauncher.CheckServerOnlineAsync(gameHost, TimeSpan.FromSeconds(1.8));
            if (!online)
            {
                (_, int port) = GameLauncher.SplitHostPort(server.Host);
                MessageBoxResult confirm = MessageBox.Show(
                    this,
                    $"{server.Name} ({server.Host}:{port}) is not responding.\n\nStart Blacklight: Retribution anyway?",
                    BlrConstants.LauncherDisplayTitle,
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);

                if (confirm != MessageBoxResult.Yes)
                {
                    return;
                }
            }

            bool autoLogin = await PrepareGameLoginAsync(server.Host);
            ModService mods = CreateModService(server.Host);
            await MoveKnownMapsAsync(mods);
            (string? pipeName, bool reusedExistingHost) = await StartP2pSessionAsync(server.Host, mods);

            int pid;
            try
            {
                pid = GameLauncher.LaunchGame(
                    _settings.Install,
                    gameHost,
                    server.Name,
                    cleanedArgs,
                    pipeName,
                    _settings.ScopeFix302,
                    _settings.ScopeFixScale,
                    autoLogin,
                    LocalMain.IsLocal(server.Host));

                string verifiedExePath = StockExeVerifier.GetExpectedExePath(_settings.Install);
                _loginPipe?.SetExpectedClient(pid, verifiedExePath);
            }
            catch
            {
                if (reusedExistingHost)
                {
                    await DisposeLoginPipeOnlyAsync();
                }
                else
                {
                    await TeardownP2pSessionAsync();
                }
                throw;
            }

            _isGameRunning = true;
            PlayButton.Content = "RUNNING";
            StatusTextBlock.Text = reusedExistingHost
                ? $"Blacklight: Retribution is running (PID {pid}). Reattached to your active hosted server."
                : gameHost == LocalMain.GameHost
                    ? "Blacklight: Retribution is running on this PC only. Log in with any name and password."
                    : $"Blacklight: Retribution is running (PID {pid}). Keep launcher open for P2P hosting & joining.";
            RefreshActionStates();

            _ = MonitorGameProcessAsync(pid);
        }
        catch (StockExeException ex)
        {
            _isStockExeVerified = false;
            SetPatchBadge("exe rejected", BadgeStyle.Error, string.Empty);
            StatusTextBlock.Text = ex.Message;
            MessageBox.Show(
                this,
                ex.Message,
                BlrConstants.LauncherDisplayTitle,
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        catch (Exception ex)
        {
            StatusTextBlock.Text = ex.Message;
            MessageBox.Show(
                this,
                ex.Message,
                BlrConstants.LauncherDisplayTitle,
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            _isLaunching = false;
            if (IsLoaded)
            {
                RefreshActionStates();
            }
        }
    }

    private async Task<(string? PipeName, bool ReusedExistingHost)> StartP2pSessionAsync(string serverHost, ModService mods)
    {
        bool hasProxy = GameLauncher.HasProxyDll(_settings.Install);
        Uri targetUri = HelperSessionClient.BuildHelperWebSocketUri(serverHost);

        HelperSessionClient? existing = _helperClient;
        if (existing is not null && existing.HasActiveHostedMatch && existing.HelperUri == targetUri)
        {
            // Keep the active hosted server and /helper WebSocket running across BLR.exe relaunches.
            existing.AutoStopOnLeave = _settings.AutoStopHostedServerOnLeave;
            await DisposeLoginPipeOnlyAsync();

            string? reusedPipeName = null;
            if (hasProxy)
            {
                _loginPipe = CreateLoginPipe(existing, mods);
                reusedPipeName = _loginPipe.PipeName;
            }

            ApplyP2pStatusToUi(existing.CurrentStatus);
            return (reusedPipeName, true);
        }

        await TeardownP2pSessionAsync();

        string exePath = StockExeVerifier.GetExpectedExePath(_settings.Install);

        var helper = new HelperSessionClient(serverHost, exePath)
        {
            AutoStopOnLeave = _settings.AutoStopHostedServerOnLeave
        };
        helper.StatusChanged += status => Dispatcher.BeginInvoke(() =>
        {
            if (ReferenceEquals(_helperClient, helper))
            {
                ApplyP2pStatusToUi(status);
            }
        });
        _helperClient = helper;

        string? pipeName = null;
        if (hasProxy)
        {
            _loginPipe = CreateLoginPipe(helper, mods);
            pipeName = _loginPipe.PipeName;
        }

        helper.Start();
        ApplyP2pStatusToUi(helper.CurrentStatus);

        return (pipeName, false);
    }

    private async Task MonitorGameProcessAsync(int pid)
    {
        _gameWatchCts?.Cancel();
        _gameWatchCts?.Dispose();
        var cts = new CancellationTokenSource();
        _gameWatchCts = cts;

        try
        {
            Process proc = Process.GetProcessById(pid);
            _gameProcess = proc;
            await proc.WaitForExitAsync(cts.Token);
        }
        catch (ArgumentException)
        {
            // Process already exited.
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch
        {
            // Process handle unavailable.
        }
        finally
        {
            _gameProcess?.Dispose();
            _gameProcess = null;
        }

        if (cts.IsCancellationRequested)
        {
            return;
        }

        if (_helperClient is { HasActiveHostedMatch: true })
        {
            if (_settings.AutoStopHostedServerOnLeave)
            {
                await _helperClient.StopHostedMatchAsync();
            }
            else
            {
                // Player closed BLR.exe while hosting: keep the headless server and /helper WebSocket alive
                // until the host clicks Stop Hosted Server, deletes the server in-game, or closes the launcher.
                await DisposeLoginPipeOnlyAsync();

                await Dispatcher.InvokeAsync(() =>
                {
                    _isGameRunning = false;
                    PlayButton.Content = "PLAY";
                    StatusTextBlock.Text = "Game exited. Hosted server is still running — click PLAY to relaunch or Stop Hosted Server to shut it down.";
                    if (_helperClient is not null)
                    {
                        ApplyP2pStatusToUi(_helperClient.CurrentStatus);
                    }
                    RefreshActionStates();
                });
                return;
            }
        }

        await TeardownP2pSessionAsync();

        await Dispatcher.InvokeAsync(() =>
        {
            _isGameRunning = false;
            PlayButton.Content = "PLAY";
            StatusTextBlock.Text = "Game exited. P2P helper stopped cleanly.";
            ResetP2pUiToStandby();
            RefreshActionStates();
        });
    }

    private async void OnStopHostedServerClick(object sender, RoutedEventArgs e)
    {
        HelperSessionClient? helper = _helperClient;
        if (helper is null || _isStoppingHostedServer)
        {
            return;
        }

        _isStoppingHostedServer = true;
        StopHostedServerButton.IsEnabled = false;
        try
        {
            await helper.StopHostedMatchAsync();

            if (!_isGameRunning && !_isLaunching && !helper.HasActiveHostedMatch)
            {
                await TeardownP2pSessionAsync();
                StatusTextBlock.Text = "Hosted server stopped cleanly.";
                ResetP2pUiToStandby();
            }
        }
        finally
        {
            _isStoppingHostedServer = false;
            StopHostedServerButton.IsEnabled = true;
            RefreshActionStates();
        }
    }

    private async Task DisposeLoginPipeOnlyAsync()
    {
        LoginPipeServer? pipe = _loginPipe;
        _loginPipe = null;
        if (pipe is not null)
        {
            await pipe.DisposeAsync();
        }
    }

    private async Task TeardownP2pSessionAsync()
    {
        await DisposeLoginPipeOnlyAsync();

        HelperSessionClient? helper = _helperClient;
        _helperClient = null;
        if (helper is not null)
        {
            await helper.DisposeAsync();
        }
    }

    private async Task TeardownIdleHelperIfStoppedAsync()
    {
        if (_isGameRunning || _isLaunching || _isStoppingHostedServer || HasActiveHostedServer || _helperClient is null)
        {
            return;
        }

        await TeardownP2pSessionAsync();
        await Dispatcher.InvokeAsync(() =>
        {
            if (!_isGameRunning && !HasActiveHostedServer)
            {
                StatusTextBlock.Text = "Hosted server stopped cleanly.";
                ResetP2pUiToStandby();
                RefreshActionStates();
            }
        });
    }

    private void ResetP2pUiToStandby()
    {
        SetP2pBadge("standby", BadgeStyle.Neutral);
        P2pStatusText.Text = "Starts automatically on PLAY and connects after in-game sign-in.";
        StopHostedServerButton.Visibility = Visibility.Collapsed;
    }

    private void TeardownP2pSessionSync()
    {
        try
        {
            Task.Run(TeardownP2pSessionAsync).Wait(TimeSpan.FromSeconds(3));
        }
        catch
        {
            // Best-effort cleanup on window close.
        }
    }

    private void ApplyP2pStatusToUi(HelperStatusSnapshot status)
    {
        if (_helperClient is null || _isShutdownInProgress)
        {
            return;
        }

        (string badgeText, BadgeStyle style) = status.State switch
        {
            HelperConnectionState.WaitingForLogin => ("awaiting login", BadgeStyle.Neutral),
            HelperConnectionState.Connecting => ("connecting", BadgeStyle.Warning),
            HelperConnectionState.Connected => ("connected", BadgeStyle.Success),
            HelperConnectionState.Hosting => ("hosting", BadgeStyle.Warning),
            HelperConnectionState.Error => ("error", BadgeStyle.Error),
            _ => ("standby", BadgeStyle.Neutral)
        };

        SetP2pBadge(badgeText, style);

        if (status.HostedMatchId is not null)
        {
            string relayPart = !string.IsNullOrEmpty(status.RelayHost) && status.RelayRttMs is not null
                ? $" · {status.RelayHost} ({status.RelayRttMs.Value:0} ms)"
                : string.Empty;
            P2pStatusText.Text =
                $"Hosting \"{status.HostedMatchTitle}\" ({status.HostedPlayerCount}/{status.HostedMaxPlayers} players){relayPart}";
            StopHostedServerButton.Visibility = Visibility.Visible;
            StopHostedServerButton.IsEnabled = !_isStoppingHostedServer;
        }
        else
        {
            P2pStatusText.Text = status.Message;
            StopHostedServerButton.Visibility = Visibility.Collapsed;
            if (!_isGameRunning && !_isLaunching && !_isStoppingHostedServer)
            {
                _ = TeardownIdleHelperIfStoppedAsync();
            }
        }

        RefreshActionStates();
    }

    private void SetP2pBadge(string text, BadgeStyle style)
    {
        (Brush bg, Brush border, Brush fg) = GetBadgeBrushes(style);
        P2pBadgeBorder.Background = bg;
        P2pBadgeBorder.BorderBrush = border;
        P2pBadgeText.Foreground = fg;
        P2pBadgeText.Text = text;
    }

    private void OnAutoStopOnLeaveChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressAutoStopChanged)
        {
            return;
        }

        bool enabled = AutoStopOnLeaveCheckBox.IsChecked == true;
        _settings.AutoStopHostedServerOnLeave = enabled;
        if (_helperClient is not null)
        {
            _helperClient.AutoStopOnLeave = enabled;
        }

        SaveCurrentUiFieldsToSettings();
    }

    private void OnScopeFixChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressScopeFixChanged || _settings is null)
        {
            return;
        }

        _settings.ScopeFix302 = ScopeFixCheckBox.IsChecked == true;
        SaveCurrentUiFieldsToSettings();
    }

    private void OnScopeFixScaleChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        double scale = LauncherSettingsService.NormalizeScopeFixScale(e.NewValue);
        if (ScopeFixScaleText is not null)
        {
            ScopeFixScaleText.Text = scale.ToString("0.00", CultureInfo.InvariantCulture);
        }

        if (_suppressScopeFixScaleChanged || _settings is null)
        {
            return;
        }

        _settings.ScopeFixScale = scale;
        SaveCurrentUiFieldsToSettings();
    }

    private void SaveCurrentUiFieldsToSettings()
    {
        _settings.Args = LauncherSettingsService.StripCredentialTokens(OptionsTextBox.Text);
        _settings.Selected = GetSelectedServer().Name;
        _settings.AutoStopHostedServerOnLeave = AutoStopOnLeaveCheckBox.IsChecked == true;
        _settingsService.Save(_settings);
    }

    private void SetFileRows(IReadOnlyList<FileInspectionItem> items, string emptyMessage)
    {
        _fileRows.Clear();
        foreach (FileInspectionItem item in items)
        {
            _fileRows.Add(new FileRowViewModel(item));
        }

        if (_fileRows.Count == 0)
        {
            EmptyFilesOverlay.Visibility = Visibility.Visible;
            EmptyFilesTextBlock.Text = emptyMessage;
            FilesSummaryTextBlock.Text = string.Empty;
        }
        else
        {
            EmptyFilesOverlay.Visibility = Visibility.Collapsed;
            int pendingCount = items.Count(static i => i.NeedsDownload);
            int matchedCount = items.Count - pendingCount;
            FilesSummaryTextBlock.Text = pendingCount > 0
                ? $"{matchedCount}/{items.Count} match · {pendingCount} pending"
                : $"{items.Count}/{items.Count} match";
        }
    }

    private void RefreshActionStates()
    {
        bool hostingActive = HasActiveHostedServer;
        bool busyWithWriteOrLaunch = _isApplyingUpdate || _isLaunching || _isGameRunning;
        bool busyWithInstallOrServer = busyWithWriteOrLaunch || hostingActive;

        // Updates, another install folder and PLAY can change whether the game can skip its login screen.
        ShowCommunityMember();
        ModsPage.IsEnabled = !_isLaunching && !_isApplyingUpdate;
        LocateButton.IsEnabled = !busyWithInstallOrServer && !_isVerifyingExe;
        FindGameButton.IsEnabled = LocateButton.IsEnabled;
        FindGameButton.Visibility = _isStockExeVerified || _isVerifyingExe ? Visibility.Collapsed : Visibility.Visible;
        UpdateAddressPage.IsEnabled = !busyWithInstallOrServer;
        ServersPage.IsEnabled = !busyWithInstallOrServer;
        ServerComboBox.IsEnabled = !busyWithInstallOrServer;

        CheckButton.IsEnabled =
            _isStockExeVerified &&
            !_isVerifyingExe &&
            !_isCheckingUpdates &&
            !busyWithInstallOrServer;

        UpdateButton.IsEnabled =
            _isStockExeVerified &&
            !_isVerifyingExe &&
            !_isCheckingUpdates &&
            !busyWithInstallOrServer &&
            (_lastCheckResult?.NeedsUpdate == true);

        bool patchWaits = _lastCheckResult?.NeedsUpdate == true;
        UpdateButton.Visibility = patchWaits ? Visibility.Visible : Visibility.Collapsed;
        PlayHeading.Text =
            _isGameRunning ? "Game is running" :
            _isApplyingUpdate ? "Updating" :
            _isVerifyingExe ? "Checking your game" :
            !_isStockExeVerified ? "Find your game" :
            patchWaits ? "Update available" :
            "Ready to play";
        NodePage.RefreshRequirements();
        RefreshServiceButtons();

        BackToLiveButton.IsEnabled = CheckButton.IsEnabled;
        LauncherUpdateButton.IsEnabled = !_isVerifyingExe && !busyWithInstallOrServer;

        // PLAY stays enabled whenever stock BLR.exe is verified and no active download/write/game is running,
        // even if a hosted server is running in the background or the update server is offline.
        PlayButton.IsEnabled =
            _isStockExeVerified &&
            !_isVerifyingExe &&
            !busyWithWriteOrLaunch;
    }

    private void SetPatchBadge(string badgeText, BadgeStyle style, string subText)
    {
        (Brush bg, Brush border, Brush fg) = GetBadgeBrushes(style);
        PatchBadgeBorder.Background = bg;
        PatchBadgeBorder.BorderBrush = border;
        PatchBadgeText.Foreground = fg;
        PatchBadgeText.Text = badgeText;
        PatchVersionSubText.Text = subText;

        (GameFilesDot.Fill, GameFilesText.Text) = style switch
        {
            BadgeStyle.Success => (fg, "Game files are up to date"),
            BadgeStyle.Warning => (fg, _isApplyingUpdate ? "Updating the game files" : "A patch is available"),
            BadgeStyle.Error => (fg, "Game files need attention"),
            _ => (fg, "Game files are not checked")
        };
    }

    private void SetServerReachabilityBadge(string text, BadgeStyle style)
    {
        ServerReachabilityDot.Fill = GetBadgeBrushes(style).Fg;
        ServerReachabilityText.Text = text;
    }

    private static (Brush Bg, Brush Border, Brush Fg) GetBadgeBrushes(BadgeStyle style) =>
        style switch
        {
            BadgeStyle.Success => (EmeraldPillBg, EmeraldPillBorder, EmeraldPillFg),
            BadgeStyle.Warning => (OrangePillBg, OrangePillBorder, OrangePillFg),
            BadgeStyle.Error => (RosePillBg, RosePillBorder, RosePillFg),
            _ => (SlatePillBg, SlatePillBorder, SlatePillFg)
        };

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private enum BadgeStyle
    {
        Neutral,
        Success,
        Warning,
        Error
    }
}
