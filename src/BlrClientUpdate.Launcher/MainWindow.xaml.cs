using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using BlrClientUpdate.Protocol;
using Microsoft.Win32;

namespace BlrClientUpdate.Launcher;

public partial class MainWindow : Window
{
    private static readonly SolidColorBrush EmeraldPillBg = CreateFrozenBrush(0x06, 0x4E, 0x3B);
    private static readonly SolidColorBrush EmeraldPillBorder = CreateFrozenBrush(0x05, 0x96, 0x69);
    private static readonly SolidColorBrush EmeraldPillFg = CreateFrozenBrush(0x34, 0xD3, 0x99);

    private static readonly SolidColorBrush OrangePillBg = CreateFrozenBrush(0x43, 0x14, 0x07);
    private static readonly SolidColorBrush OrangePillBorder = CreateFrozenBrush(0xEA, 0x58, 0x0C);
    private static readonly SolidColorBrush OrangePillFg = CreateFrozenBrush(0xFB, 0x92, 0x3C);

    private static readonly SolidColorBrush RosePillBg = CreateFrozenBrush(0x45, 0x0A, 0x0A);
    private static readonly SolidColorBrush RosePillBorder = CreateFrozenBrush(0x99, 0x1B, 0x1B);
    private static readonly SolidColorBrush RosePillFg = CreateFrozenBrush(0xF8, 0x71, 0x71);

    private static readonly SolidColorBrush SlatePillBg = CreateFrozenBrush(0x1E, 0x29, 0x3B);
    private static readonly SolidColorBrush SlatePillBorder = CreateFrozenBrush(0x33, 0x41, 0x55);
    private static readonly SolidColorBrush SlatePillFg = CreateFrozenBrush(0x94, 0xA3, 0xB8);

    private readonly LauncherSettingsService _settingsService = new();
    private readonly ClientPatchService _patchService = new();
    private readonly ObservableCollection<FileRowViewModel> _fileRows = [];

    private LauncherSettings _settings;
    private ClientCheckResult? _lastCheckResult;

    private bool _isStockExeVerified;
    private bool _isVerifyingExe;
    private bool _isCheckingUpdates;
    private bool _isApplyingUpdate;
    private bool _isLaunching;
    private bool _suppressServerSelectionChanged;

    private CancellationTokenSource? _checkCts;
    private CancellationTokenSource? _updateCts;
    private CancellationTokenSource? _serverProbeCts;

    public MainWindow()
    {
        InitializeComponent();
        Title = BlrConstants.LauncherDisplayTitle;
        FilesDataGrid.ItemsSource = _fileRows;

        _settings = _settingsService.Load();
        ApplyInitialSettingsToUi();

        Loaded += OnWindowLoaded;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        _checkCts?.Cancel();
        _updateCts?.Cancel();
        _serverProbeCts?.Cancel();
        _patchService.Dispose();
        base.OnClosing(e);
    }

    private void ApplyInitialSettingsToUi()
    {
        InstallPathBox.Text = _settings.Install;
        OptionsTextBox.Text = _settings.Args;
        AccountTextBox.Text = _settings.Account;

        if (!string.IsNullOrEmpty(_settings.InstalledRelease))
        {
            SetPatchBadge(_settings.InstalledRelease, BadgeStyle.Neutral, string.Empty);
        }
        else
        {
            SetPatchBadge("unverified", BadgeStyle.Neutral, string.Empty);
        }

        PopulateServerCombo();
        RefreshActionStates();
    }

    private async void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        _ = ProbeSelectedServerAsync();
        await VerifyConfiguredInstallAndCheckAsync();
    }

    private async Task VerifyConfiguredInstallAndCheckAsync()
    {
        string configuredInstall = (_settings.Install ?? string.Empty).Trim();
        if (configuredInstall.Length == 0)
        {
            _isStockExeVerified = false;
            SetFileRows([], "Locate stock v1.40 BLR.exe (Live\\Binaries\\Win32\\BLR.exe) to enable updates and play.");
            SetPatchBadge("locate BLR.exe", BadgeStyle.Neutral, string.Empty);
            StatusTextBlock.Text = "Click 'Locate BLR.exe' and select your stock v1.40 Binaries\\Win32\\BLR.exe.";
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

    private async void OnSettingsClick(object sender, RoutedEventArgs e)
    {
        if (_isApplyingUpdate || _isLaunching)
        {
            return;
        }

        var settingsDialog = new SettingsWindow(_settings.UpdateUrl, _settings.PublisherKey)
        {
            Owner = this
        };

        if (settingsDialog.ShowDialog() != true)
        {
            return;
        }

        _settings.UpdateUrl = settingsDialog.UpdatedUpdateUrl;
        _settings.PublisherKey = settingsDialog.UpdatedPublisherKey;
        SaveCurrentUiFieldsToSettings();

        if (_isStockExeVerified)
        {
            await RunUpdateCheckAsync();
        }
        else
        {
            StatusTextBlock.Text = "Update settings saved. Locate stock BLR.exe to check for updates.";
        }
    }

    private async void OnCheckClick(object sender, RoutedEventArgs e)
    {
        if (!_isStockExeVerified || _isApplyingUpdate || _isLaunching)
        {
            return;
        }

        await RunUpdateCheckAsync();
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
                    "No Update Server URL configured. Open Settings... to connect to a Client Update Server, or click PLAY to start offline.");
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
                _settings.UpdateUrl,
                _settings.Install,
                targetCheck,
                _settings.EffectivePublisherKey,
                progress,
                cts.Token);

            _lastCheckResult = updated;
            _settings.InstalledRelease = updated.Version;
            SaveCurrentUiFieldsToSettings();

            UpdateProgressBar.Value = 100;
            SetPatchBadge(updated.Version, BadgeStyle.Success, "updated");
            SetFileRows(updated.Items, "No files tracked in this release.");
            StatusTextBlock.Text = updated.Message;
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

        ServerEntry target = GetSelectedServer();
        (_, int port) = GameLauncher.SplitHostPort(target.Host);
        SetServerReachabilityBadge($"checking :{port}", BadgeStyle.Neutral);

        try
        {
            bool online = await GameLauncher.CheckServerOnlineAsync(
                target.Host,
                TimeSpan.FromSeconds(2),
                cts.Token);

            if (cts.IsCancellationRequested)
            {
                return;
            }

            SetServerReachabilityBadge(
                online ? $"online :{port}" : $"offline :{port}",
                online ? BadgeStyle.Success : BadgeStyle.Error);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // Superseded by newer server selection.
        }
    }

    private void OnServersClick(object sender, RoutedEventArgs e)
    {
        if (_isApplyingUpdate || _isLaunching)
        {
            return;
        }

        var editor = new ServersWindow(_settings.Servers)
        {
            Owner = this
        };

        if (editor.ShowDialog() != true)
        {
            return;
        }

        string previouslySelected = GetSelectedServer().Name;
        _settings.Servers = editor.ParsedServers.ToList();
        _settings.Selected = _settings.Servers.Any(s => string.Equals(s.Name, previouslySelected, StringComparison.Ordinal))
            ? previouslySelected
            : _settings.Servers[0].Name;

        SaveCurrentUiFieldsToSettings();
        PopulateServerCombo();
        _ = ProbeSelectedServerAsync();
    }

    private async void OnPlayClick(object sender, RoutedEventArgs e)
    {
        if (!_isStockExeVerified || _isApplyingUpdate || _isLaunching)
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
            bool online = await GameLauncher.CheckServerOnlineAsync(server.Host, TimeSpan.FromSeconds(1.8));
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

            string account = (AccountTextBox.Text ?? string.Empty).Trim();
            string password = AccountPasswordBox.Password;

            GameLauncher.LaunchGame(
                _settings.Install,
                server.Host,
                server.Name,
                cleanedArgs,
                account,
                password);

            Close();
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

    private void SaveCurrentUiFieldsToSettings()
    {
        _settings.Args = LauncherSettingsService.StripCredentialTokens(OptionsTextBox.Text);
        _settings.Account = (AccountTextBox.Text ?? string.Empty).Trim();
        _settings.Selected = GetSelectedServer().Name;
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
        bool busyWithWriteOrLaunch = _isApplyingUpdate || _isLaunching;

        LocateButton.IsEnabled = !busyWithWriteOrLaunch && !_isVerifyingExe;
        SettingsButton.IsEnabled = !busyWithWriteOrLaunch;
        ServersButton.IsEnabled = !busyWithWriteOrLaunch;
        ServerComboBox.IsEnabled = !busyWithWriteOrLaunch;

        CheckButton.IsEnabled =
            _isStockExeVerified &&
            !_isVerifyingExe &&
            !_isCheckingUpdates &&
            !busyWithWriteOrLaunch;

        UpdateButton.IsEnabled =
            _isStockExeVerified &&
            !_isVerifyingExe &&
            !_isCheckingUpdates &&
            !busyWithWriteOrLaunch &&
            (_lastCheckResult?.NeedsUpdate == true);

        // PLAY stays enabled whenever stock BLR.exe is verified and no active download/write is running,
        // even if the update server is offline or unconfigured.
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
    }

    private void SetServerReachabilityBadge(string text, BadgeStyle style)
    {
        (Brush bg, Brush border, Brush fg) = GetBadgeBrushes(style);
        ServerReachabilityBorder.Background = bg;
        ServerReachabilityBorder.BorderBrush = border;
        ServerReachabilityDot.Fill = fg;
        ServerReachabilityText.Foreground = fg;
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
