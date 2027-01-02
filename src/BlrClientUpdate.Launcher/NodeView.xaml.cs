using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.ServiceProcess;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using BlrClientUpdate.P2P;
using BlrClientUpdate.Protocol;

namespace BlrClientUpdate.Launcher;

/// <summary>A line of "This PC is ready".</summary>
public sealed record NodeNeed(string Title, string Detail, Brush Brush);

/// <summary>
/// Installs the BLRC Community Node as a Windows service and helps with its first setup. Everything after that is in the
/// node's own browser app, which this page opens.
/// </summary>
public partial class NodeView : UserControl
{
    private const long ServerCopyBytes = 900_000_000;
    private const long NeededDiskBytes = 1_200_000_000;
    private const double ServerMemoryGb = 0.9;
    private const double WindowsMemoryGb = 4;
    private const int MostServers = 16;
    private const string StunHost = "stun.cloudflare.com";
    private const int StunPort = 3478;
    private static readonly Version FirstNatVersion = new(1, 11, 0);
    private static readonly string[] Regions = ["AU", "US", "EU", "ASIA", "SA"];
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan OnboardingInterval = TimeSpan.FromSeconds(3);

    private readonly NodeInstallation _node = new();
    private readonly NodePackageService _packages = new();
    private readonly ProtectedFile _setupCodeFile = new(ProtectedFile.SharedPath("node-setup.dat"));
    private readonly DispatcherTimer _timer = new() { Interval = PollInterval };
    private readonly string _localAddress = FindLocalAddress();

    private Func<string> _getLiveRoot = static () => string.Empty;
    private Func<ServerEntry> _getServer = static () => LauncherSettingsService.GetDefaultServers()[0];
    private Func<Task> _startServer = static () => Task.CompletedTask;
    private CancellationToken _closed;

    private NodePackage? _package;
    private NodeServiceState _state;
    private NodeHealth? _health;
    private Task? _install;
    private Task? _finish;
    private CancellationTokenSource? _finishCts;
    private int _step;
    private bool _searchedPackage;
    private bool _downloading;
    private bool _changing;
    private bool _polling;
    private bool _copyingMaps;
    private string _mapsProblem = string.Empty;
    private bool _ownerMade;
    private bool _loginOnly;     // the node keeps its settings, only the owner is new
    private bool _onboardingDone;

    public NodeView()
    {
        InitializeComponent();
        foreach (string region in Regions)
        {
            RegionBox.Items.Add(region);
        }

        RegionBox.SelectedIndex = 0;
        for (int i = 1; i <= Math.Max(1, MostServersHere); i++)
        {
            MaxServersBox.Items.Add(i);
        }

        MaxServersBox.SelectedItem = Math.Min(4, MaxServersBox.Items.Count);
        SetupReach.LocalAddress = StatusReach.LocalAddress =
            _localAddress.Length > 0 ? $"This PC is {_localAddress} on your network." : string.Empty;
        StatusReach.Picked += (_, _) =>
        {
            bool changed = StatusReach.IsNat != (_health?.Nat is { Enabled: true });
            ReachLogin.Visibility = changed ? Visibility.Visible : Visibility.Collapsed;
            if (changed)
            {
                ReachLogin.UpdateLayout();
                ReachUsername.Focus();
                _ = Dispatcher.BeginInvoke(ReachLogin.BringIntoView, DispatcherPriority.Background);     // after the focus has scrolled
            }
        };
        IsVisibleChanged += OnIsVisibleChanged;
        _timer.Tick += async (_, _) => await PollAsync();
    }

    /// <summary>The line about the node at the bottom of the launcher changed.</summary>
    public event EventHandler? StateChanged;

    public string StateText { get; private set; } = string.Empty;

    public Brush StateBrush { get; private set; } = Brushes.Transparent;

    private bool IsInstalling => _install is { IsCompleted: false };

    private static double MemoryGb => GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1e9;

    private static int MostServersHere =>
        Math.Clamp((int)((MemoryGb - WindowsMemoryGb) / ServerMemoryGb), 0, MostServers);

    /// <param name="getLiveRoot">The game folder, or empty when there is no verified one.</param>
    /// <param name="getServer">The server under "Play on". Its Main Server is the one the node connects to.</param>
    /// <param name="startServer">Starts that Main Server when it is the one behind Localhost.</param>
    public void Initialize(Func<string> getLiveRoot, Func<ServerEntry> getServer, Func<Task> startServer, CancellationToken closed)
    {
        _getLiveRoot = getLiveRoot;
        _getServer = getServer;
        _startServer = startServer;
        _closed = closed;
        _closed.Register(() =>
        {
            _timer.Stop();
            _packages.Dispose();
        });
        _state = _node.State;
        ShowPage();
        _timer.Start();
        _ = PollAsync();
    }

    /// <summary>Returns whether the launcher may close.</summary>
    public bool ConfirmClose()
    {
        if (!IsInstalling && _finish is not { IsCompleted: false })
        {
            return true;
        }

        string text = _downloading
            ? "The Community Node is still being downloaded. Close the launcher and stop the download?"
            : _onboardingDone || _ownerMade && !IsInstalling
                ? "The Community Node still waits for Main Server. It connects by itself. Close the launcher?"
                : "The Community Node is still being set up. Close the launcher anyway?\n\nYou can finish it later in this tab.";
        return MessageBox.Show(Window.GetWindow(this)!, text, BlrConstants.LauncherDisplayTitle, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
            == MessageBoxResult.Yes;
    }

    // --- State ------------------------------------------------------------------------------------------------------

    private async void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!IsVisible)
        {
            return;
        }

        RefreshRequirements();
        await PollAsync();
        if (_package is null)
        {
            _package = await _packages.FindNewestAsync(_closed);
            _searchedPackage = true;
            ShowPage();
        }
    }

    private async Task PollAsync()
    {
        if (_polling || _changing || IsInstalling)
        {
            return;
        }

        _polling = true;
        try
        {
            NodeServiceState state = await Task.Run(() => _node.State);
            NodeHealth? health = null;
            if (state == NodeServiceState.Running && _node.Page is { } page)
            {
                using var client = new NodePanelClient(page);
                health = await client.GetHealthAsync(_closed);
            }

            // A setup that began meanwhile knows better.
            if (!_changing && !IsInstalling)
            {
                _state = state;
                _health = health;
                ShowPage();
                if (state != NodeServiceState.NotInstalled)
                {
                    _ = CopyMapsAsync(_node.FindUntriedMaps(_getLiveRoot()));
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The launcher is closing.
        }
        finally
        {
            _polling = false;
        }
    }

    private void ShowPage()
    {
        bool setup = _step > 0 || IsInstalling || _install is { IsFaulted: true };
        bool installed = _state != NodeServiceState.NotInstalled;
        SetupPage.Visibility = setup ? Visibility.Visible : Visibility.Collapsed;
        StatusPage.Visibility = !setup && installed ? Visibility.Visible : Visibility.Collapsed;
        IntroPage.Visibility = !setup && !installed ? Visibility.Visible : Visibility.Collapsed;

        if (!setup && !installed)
        {
            RefreshRequirements();
        }
        else if (!setup)
        {
            ShowStatus();
        }

        (StateBrush, StateText) = (setup, _state, _health) switch
        {
            (true, _, _) => (Brush("BusyBrush"), "Setting up the Community Node"),
            (_, NodeServiceState.NotInstalled, _) => (Brush("IdleBrush"), "Community Node is not installed"),
            (_, NodeServiceState.Stopped, _) => (Brush("IdleBrush"), "Community Node is stopped"),
            (_, NodeServiceState.Running, { SetupComplete: false }) => (Brush("BusyBrush"), "Community Node is not set up yet"),
            (_, NodeServiceState.Running, { } h) => (Brush("GoodBrush"), $"Community Node is running, {Count(h.PlayersOnline, "player")}"),
            _ => (Brush("BusyBrush"), "Community Node is starting")
        };
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ShowStatus()
    {
        bool running = _state == NodeServiceState.Running;
        bool needsOwner = running && _health is { SetupComplete: false };
        StatusStateDot.Fill = running && _health is not null && !needsOwner ? Brush("GoodBrush") : running ? Brush("BusyBrush") : Brush("IdleBrush");
        StatusState.Text = _changing ? "Changing" : _state switch
        {
            NodeServiceState.Running when needsOwner => "Not set up yet",
            NodeServiceState.Running when _health is null => "Starting",
            NodeServiceState.Running => "Running",
            NodeServiceState.Stopped => "Stopped",
            _ => "Changing"
        };
        StatusName.Text = needsOwner ? "BLRC Community Node" : _health?.Name ?? (StatusName.Text is { Length: > 0 } last ? last : "BLRC Community Node");
        StatusDetail.Text = (running, _health) switch
        {
            (false, _) => "Your game servers are offline.",
            (_, null) => "The first game server needs about a minute.",
            (_, { SetupComplete: false }) => "Create the owner and name your node to use it.",
            (_, { } h) => (h.ServersRunning == 0 ? "No game server is running. " : $"{Count(h.ServersRunning, "game server")}, {Count(h.PlayersOnline, "player")}. ") +
                          (h.Connected ? "Connected to Main Server."
                              : h.Onboarded ? "Main Server does not answer right now."
                              : "Not approved by Main Server yet.")
        };
        OpenButton.Content = needsOwner ? "Finish the setup" : "Open the node";
        OpenButton.IsEnabled = running && !_changing && _health is not null;
        OpenHint.Text = needsOwner ? "Takes a minute" : "Opens in your browser";
        StartStopButton.Content = _state == NodeServiceState.Stopped ? "Start" : "Stop";
        StartStopButton.IsEnabled = !_changing && _state is NodeServiceState.Running or NodeServiceState.Stopped;
        RestartButton.IsEnabled = !_changing && running;
        ResetLoginButton.IsEnabled = ClearSettingsButton.IsEnabled = !_changing;
        UninstallButton.IsEnabled = !_changing && !_copyingMaps;

        bool update = _package is not null && _node.InstalledVersion is { } installed && _package.Version > installed;
        UpdateNodeButton.Visibility = update ? Visibility.Visible : Visibility.Collapsed;
        UpdateNodeButton.Content = update ? $"Update the node to {VersionText(_package!.Version)}" : null;
        UpdateNodeButton.IsEnabled = !_changing;

        ShowReach();

        IReadOnlyList<NodeMap> maps = _node.FindNewMaps(_getLiveRoot());
        bool showMaps = maps.Count > 0 && (_copyingMaps || _mapsProblem.Length > 0);
        NewMapsPanel.Visibility = showMaps ? Visibility.Visible : Visibility.Collapsed;
        if (showMaps)
        {
            string names = string.Join(", ", maps.Select(static m => m.Name));
            NewMapsText.Text = _copyingMaps
                ? $"Copying to the node: {names}..."
                : $"{(maps.Count == 1 ? "This map is" : "These maps are")} in your game, but could not be copied to the node: {names}. {_mapsProblem} If a server uses an older version of it, stop the node first.";
            CopyMapsButton.Visibility = _copyingMaps ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    private void ShowReach()
    {
        NodeNat? nat = _health?.Nat;
        if (_health is not null && ReachLogin.Visibility != Visibility.Visible)
        {
            StatusReach.IsNat = nat is { Enabled: true };
        }

        StatusReach.IsEnabled = !_changing && _health is { SetupComplete: true };
        StatusReach.ShowNat(
            nat is not null,
            nat switch
            {
                null when _health is not null => "This needs a newer version of the node.",
                { Enabled: true, Error.Length: > 0 } => $"This doesn't work right now: {nat.Error}.",
                { Enabled: true, Supported: false } when _health!.Connected => "This Main Server can't do this yet. Until it can, players need port forwarding.",
                _ => string.Empty
            });
    }

    private void OnReachCancelClick(object sender, RoutedEventArgs e) => CloseReachLogin();

    private void CloseReachLogin()
    {
        ReachLogin.Visibility = Visibility.Collapsed;
        ReachPassword.Clear();
        ReachProblem.Text = string.Empty;
        ShowReach();
    }

    private async void OnReachSaveClick(object sender, RoutedEventArgs e)
    {
        if (_node.Page is not { } page)
        {
            return;
        }

        ReachProblem.Text = string.Empty;
        ReachSaveButton.IsEnabled = false;
        try
        {
            using var client = new NodePanelClient(page);
            await client.LogInAsync(ReachUsername.Text.Trim(), ReachPassword.Password, _closed);
            await client.SetNatAsync(StatusReach.IsNat, _closed);
            _health = await client.GetHealthAsync(_closed);
            CloseReachLogin();
        }
        catch (NodePanelException ex)
        {
            ReachProblem.Text = ex.Message;
        }
        catch (OperationCanceledException)
        {
            // The launcher is closing.
        }
        finally
        {
            ReachSaveButton.IsEnabled = true;
        }
    }

    public void RefreshRequirements()
    {
        if (IntroPage.Visibility != Visibility.Visible)
        {
            return;
        }

        string live = _getLiveRoot();
        long free = FreeDiskBytes();
        int servers = MostServersHere;
        ServerEntry server = _getServer();
        bool ready = live.Length > 0 && free >= NeededDiskBytes;
        NeedsHeading.Text = ready ? "This PC is ready" : "What is missing";
        Brush good = Brush("GoodBrush"), bad = Brush("BadBrush"), busy = Brush("BusyBrush");
        NeedsList.ItemsSource = new[]
        {
            live.Length > 0
                ? new NodeNeed("Blacklight: Retribution v1.40 found", live, good)
                : new NodeNeed("Your game is not found yet", "Click Find BLR.exe on the Play tab first.", bad),
            free >= NeededDiskBytes
                ? new NodeNeed("Enough disk space", $"The node makes its own {ServerCopyBytes / 1e9:0.0} GB server copy of the game.", good)
                : new NodeNeed("Not enough disk space", $"{NeededDiskBytes / 1e9:0.0} GB are needed on {Path.GetPathRoot(_node.Home)}", bad),
            servers > 0
                ? new NodeNeed($"Enough memory for {Count(servers, "game server")}", "Each one uses about 0.9 GB while it runs.", good)
                : new NodeNeed("Little memory", "A game server uses about 0.9 GB while it runs.", busy),
            new NodeNeed($"Connects to {server.Name}", "The Main Server you picked on the Play tab.", good)
        };
        InstallButton.IsEnabled = ready && _package is not null;
        IntroNote.Text =
            _package is not null ? $"Version {VersionText(_package.Version)}, {FileSizeFormatter.FormatBytes(_package.File.Size)} to download." :
            _searchedPackage ? "The Community Node can't be downloaded right now. Try again later." :
            "Looking for the newest version...";
    }

    // --- Install, update, uninstall ---------------------------------------------------------------------------------

    private void OnInstallClick(object sender, RoutedEventArgs e)
    {
        // A node that was here before keeps its owner and settings.
        bool again = File.Exists(Path.Combine(_node.Home, "config.toml"));
        StartInstall(again ? "Installing the node again" : string.Empty, "Your owner login, settings and approval are still here.");
    }

    private void OnUpdateNodeClick(object sender, RoutedEventArgs e) =>
        StartInstall("Updating the node", "Its game servers are offline until this is done.");

    private void OnRetryInstallClick(object sender, RoutedEventArgs e) => StartInstall(WaitHeading.Text, WaitText.Text);

    /// <param name="waitHeading">Empty for a first setup, which shows the steps while the files are copied.</param>
    private void StartInstall(string waitHeading, string waitText)
    {
        if (IsInstalling || _package is null)
        {
            return;
        }

        bool nat = _package.Version >= FirstNatVersion;
        SetupReach.ShowNat(nat, nat ? string.Empty : "This needs a newer version of the node.");
        WaitHeading.Text = waitHeading;
        WaitText.Text = waitText;
        if (_step == 0 && waitHeading.Length == 0)
        {
            _step = 1;
        }

        _install = InstallAsync(_package);
        ShowStep();
        ShowPage();
    }

    private async Task InstallAsync(NodePackage package)
    {
        string folder = Path.Combine(Path.GetTempPath(), $"blrc-node-{Guid.NewGuid():N}");
        RetryInstallButton.Visibility = Visibility.Collapsed;
        try
        {
            Directory.CreateDirectory(folder);
            string zip = Path.Combine(folder, "node.zip");
            _downloading = true;
            ShowProgress("Downloading the node", WhileCopying, 0);
            await _packages.DownloadAsync(package, zip, new Progress<double>(f => InstallProgress.Value = f * 20), _closed);
            _downloading = false;

            ShowProgress("Waiting for Windows", "Windows asks for permission once.", 20);
            string code = ReadSetupCode() ?? NewSetupCode();
            await NodeSetup.RunAsync(
                new NodeSetupRequest(
                    Uninstall: false, zip, package.File.Sha256, _getLiveRoot(), MainAddress(_getServer().Host), code, NodeSetup.CurrentUserSid),
                new Progress<NodeSetupEvent>(ShowInstallEvent));
            _state = NodeServiceState.Running;
            ShowProgress("The node is running", "It starts with Windows from now on.", 100);
            await AfterInstallAsync();
        }
        catch (Exception ex) when (ex is NodeSetupException or ClientUpdateException or IOException or UnauthorizedAccessException)
        {
            ShowProgress("The node was not installed", ex.Message, 0);
            RetryInstallButton.Visibility = Visibility.Visible;
            if (WaitHeading.Text.Length > 0)
            {
                // Nothing to fill in, so go back to where the button is and say what happened there.
                _step = 0;
                _ = Dispatcher.BeginInvoke(() =>
                {
                    _install = null;
                    ShowPage();
                    (_state == NodeServiceState.NotInstalled ? IntroNote : ServiceProblem).Text = ex.Message;
                });
                return;
            }

            throw;
        }
        finally
        {
            _downloading = false;
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Windows clears the temp folder.
            }
        }
    }

    /// <summary>Skips the steps when the node already has an owner.</summary>
    private async Task AfterInstallAsync()
    {
        if (_node.Page is not { } page)
        {
            return;
        }

        using var client = new NodePanelClient(page);
        _health = await client.GetHealthAsync(_closed);
        if (_health is { SetupComplete: true })
        {
            _setupCodeFile.Delete();
            _step = 0;
        }
        else if (_step == 0)
        {
            WaitHeading.Text = string.Empty;
            _step = 1;
            _loginOnly = _health?.Onboarded == true;
        }

        _ = Dispatcher.BeginInvoke(() =>
        {
            ShowStep();
            ShowPage();
        });
    }

    private void ShowInstallEvent(NodeSetupEvent item)
    {
        (string title, string detail, double value) = item.Step switch
        {
            "unpack" => ("Unpacking the node", WhileCopying, 25),
            "copy" when item.Total > 0 => (
                "Copying server files",
                $"{item.Done / 1e9:0.0} of {item.Total / 1e9:0.0} GB",
                30 + (60.0 * item.Done / item.Total)),
            "service" => ("Making the Windows service", "Almost done.", 92),
            "start" => ("Starting the node", "Almost done.", 95),
            _ => (ProgressTitle.Text, ProgressDetail.Text, InstallProgress.Value)
        };
        ShowProgress(title, detail, value);
    }

    private string WhileCopying => _step > 0 ? "This runs while you fill this in." : string.Empty;

    private void ShowProgress(string title, string detail, double value)
    {
        ProgressTitle.Text = title;
        ProgressDetail.Text = detail;
        InstallProgress.Value = value;
    }

    private void OnUninstallClick(object sender, RoutedEventArgs e)
    {
        KeepSettingsCheckBox.IsChecked = false;
        UninstallPanel.Visibility = Visibility.Visible;
        UninstallPanel.UpdateLayout();
        UninstallPanel.BringIntoView();
    }

    private void OnUninstallCancelClick(object sender, RoutedEventArgs e) => UninstallPanel.Visibility = Visibility.Collapsed;

    private async void OnUninstallConfirmClick(object sender, RoutedEventArgs e)
    {
        bool clear = KeepSettingsCheckBox.IsChecked != true;
        UninstallPanel.Visibility = Visibility.Collapsed;
        await ChangeAsync(() => NodeSetup.RunAsync(new NodeSetupRequest(Uninstall: true, DeleteData: clear), null));
        if (_state == NodeServiceState.NotInstalled)
        {
            ForgetSetup();
            if (clear)
            {
                _setupCodeFile.Delete();
            }

            ShowPage();
        }
    }

    private async void OnResetLoginClick(object sender, RoutedEventArgs e) => await ResetAsync(
        NodeReset.Login,
        "Make a new owner login for the node?\n\nIts settings, game servers and approval stay. The game servers restart.");

    private async void OnClearSettingsClick(object sender, RoutedEventArgs e) => await ResetAsync(
        NodeReset.Everything,
        "Clear the node's login, settings, game servers and approval?\n\n" +
        "You set it up again, and Main Server has to approve it again. Maps stay. This can't be undone.");

    private async Task ResetAsync(NodeReset reset, string question)
    {
        if (MessageBox.Show(
                Window.GetWindow(this)!, question, BlrConstants.LauncherDisplayTitle, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
            != MessageBoxResult.Yes)
        {
            return;
        }

        bool done = false;
        await ChangeAsync(async () =>
        {
            await NodeSetup.RunAsync(
                new NodeSetupRequest(
                    Uninstall: false, MainServer: MainAddress(_getServer().Host), SetupCode: NewSetupCode(), UserSid: NodeSetup.CurrentUserSid, Reset: reset),
                null);
            done = true;
        });
        if (done)
        {
            ForgetSetup();
            StartOwnerStep(loginOnly: reset == NodeReset.Login);
        }
    }

    /// <summary>What was typed in an earlier setup belongs to a login that is gone.</summary>
    private void ForgetSetup()
    {
        _install = null;
        _ownerMade = _onboardingDone = _loginOnly = false;
        UsernameBox.Clear();
        PasswordInput.Clear();
        ConfirmInput.Clear();
        NodeNameBox.Clear();
    }

    private void StartOwnerStep(bool loginOnly)
    {
        _loginOnly = loginOnly;
        _step = 1;
        ShowProgress("The node is running", "It starts with Windows from now on.", 100);
        ShowStep();
        ShowPage();
    }

    // --- The running node -------------------------------------------------------------------------------------------

    private void OnOpenClick(object sender, RoutedEventArgs e)
    {
        if (_health is { SetupComplete: false })
        {
            if (ReadSetupCode() is not null)
            {
                // An approved node has its name and settings, so only the login is missing.
                StartOwnerStep(loginOnly: _health.Onboarded);
            }
            else
            {
                // Another Windows user installed it, or the code is lost: installing again sets a new one.
                StartInstall(string.Empty, string.Empty);
            }

            return;
        }

        if (_node.Page is { } page)
        {
            try
            {
                Process.Start(new ProcessStartInfo(page.AbsoluteUri) { UseShellExecute = true })?.Dispose();
            }
            catch (Win32Exception ex)
            {
                ServiceProblem.Text = ex.Message;
            }
        }
    }

    private async void OnRestartClick(object sender, RoutedEventArgs e) => await ChangeAsync(NodeInstallation.RestartAsync);

    private async void OnStartStopClick(object sender, RoutedEventArgs e) =>
        await ChangeAsync(_state == NodeServiceState.Stopped ? NodeInstallation.StartAsync : NodeInstallation.StopAsync);

    private async void OnCopyMapsClick(object sender, RoutedEventArgs e) => await CopyMapsAsync(_node.FindNewMaps(_getLiveRoot()));

    /// <summary>The maps that the player installed also belong on the node, whose browser app then lists them.</summary>
    private async Task CopyMapsAsync(IReadOnlyList<NodeMap> maps)
    {
        if (_copyingMaps || maps.Count == 0)
        {
            return;
        }

        _copyingMaps = true;
        ShowPage();
        try
        {
            string problem = await _node.TryCopyMapsAsync(maps, _closed);
            if (problem.Length > 0)
            {
                _mapsProblem = problem;
            }
        }
        catch (OperationCanceledException)
        {
            return;     // the launcher is closing
        }
        finally
        {
            _copyingMaps = false;
        }

        ShowPage();
    }

    private async Task ChangeAsync(Func<Task> change)
    {
        if (_changing)
        {
            return;
        }

        _changing = true;
        ServiceProblem.Text = string.Empty;
        ShowPage();
        try
        {
            await change();
        }
        catch (Exception ex) when (ex is NodeSetupException or InvalidOperationException or Win32Exception or
                                       System.ServiceProcess.TimeoutException or IOException or UnauthorizedAccessException)
        {
            ServiceProblem.Text = (ex.InnerException as Win32Exception)?.Message ?? ex.Message;
        }
        catch (OperationCanceledException)
        {
            // The launcher is closing.
        }
        finally
        {
            _changing = false;
        }

        await PollAsync();
    }

    // --- The steps of the first setup -------------------------------------------------------------------------------

    private void ShowStep()
    {
        bool steps = _step > 0;
        SetupButtons.Visibility = steps ? Visibility.Visible : Visibility.Collapsed;
        StepList.Visibility = steps && !_loginOnly ? Visibility.Visible : Visibility.Collapsed;
        WaitStep.Visibility = steps ? Visibility.Collapsed : Visibility.Visible;
        OwnerStep.Visibility = _step == 1 ? Visibility.Visible : Visibility.Collapsed;
        DetailsStep.Visibility = _step == 2 ? Visibility.Visible : Visibility.Collapsed;
        OnboardingStep.Visibility = _step == 3 ? Visibility.Visible : Visibility.Collapsed;
        Mark(1, Step1Box, Step1Number, Step1Text);
        Mark(2, Step2Box, Step2Number, Step2Text);
        Mark(3, Step3Box, Step3Number, Step3Text);
        SetupProblem.Text = string.Empty;
        BackButton.Visibility = _step is 2 or 3 && !_ownerMade ? Visibility.Visible : Visibility.Hidden;
        NextButton.Content = _step switch { 1 => "Create owner", 2 => "Continue", _ => "Finish" };
        NextButton.IsEnabled = _step is 1 or 2;

        void Mark(int number, Border box, TextBlock numberText, TextBlock name)
        {
            bool done = number < _step, here = number == _step;
            box.Background = new SolidColorBrush(here ? Color.FromRgb(0xB8, 0x48, 0x0F) : done ? Color.FromRgb(0x1D, 0x52, 0x6B) : Color.FromRgb(0x0B, 0x0F, 0x11));
            box.BorderBrush = new SolidColorBrush(here ? Color.FromRgb(0xE2, 0x74, 0x3C) : Color.FromRgb(0x3C, 0x60, 0x75));
            numberText.Text = done ? "\u2713" : number.ToString();
            numberText.FontFamily = done ? new FontFamily("Segoe UI Symbol") : (FontFamily)FindResource("HeadingFont");
            numberText.Foreground = Brushes.White;
            name.Foreground = here ? Brushes.White : Brush("TextLabelBrush");
        }
    }

    private void OnBackClick(object sender, RoutedEventArgs e)
    {
        _finishCts?.Cancel();
        _step--;
        ShowStep();
    }

    private async void OnNextClick(object sender, RoutedEventArgs e)
    {
        switch (_step)
        {
            case 1:
                if (OwnerProblem(UsernameBox.Text.Trim(), PasswordInput.Password, ConfirmInput.Password) is { } ownerProblem)
                {
                    SetupProblem.Text = ownerProblem;
                    return;
                }

                if (_loginOnly)
                {
                    await CreateLoginAsync();
                    return;
                }

                if (NodeNameBox.Text.Length == 0)
                {
                    NodeNameBox.Text = $"{UsernameBox.Text.Trim()}'s Node";
                }

                _step = 2;
                ShowStep();
                await FillPublicHostAsync();
                break;
            case 2:
                if (DetailsProblem(NodeNameBox.Text.Trim(), PublicHostBox.Text.Trim()) is { } detailsProblem)
                {
                    SetupProblem.Text = detailsProblem;
                    return;
                }

                _step = 3;
                ShowStep();
                StartFinish();
                break;
            case 3 when _onboardingDone:
                _step = 0;
                _install = null;
                PasswordInput.Clear();
                ConfirmInput.Clear();
                ShowPage();
                await PollAsync();
                break;
            case 3:
                StartFinish();
                break;
        }
    }

    private async Task CreateLoginAsync()
    {
        SetupProblem.Text = string.Empty;
        NextButton.IsEnabled = false;
        try
        {
            using var client = new NodePanelClient(_node.Page ?? throw new NodePanelException("The node is not installed."));
            await client.CreateOwnerAsync(ReadSetupCode() ?? string.Empty, UsernameBox.Text.Trim(), PasswordInput.Password, _closed);
            _setupCodeFile.Delete();
            ForgetSetup();
            _step = 0;
            ShowPage();
            await PollAsync();
        }
        catch (NodePanelException ex)
        {
            SetupProblem.Text = ex.Message;
            NextButton.IsEnabled = true;
        }
        catch (OperationCanceledException)
        {
            // The launcher is closing.
        }
    }

    internal static string? OwnerProblem(string username, string password, string confirm) =>
        !Regex.IsMatch(username, @"\A[A-Za-z0-9_-]{1,32}\z") ? "The username can have letters, numbers, _ and -." :
        password.Length < 8 ? "The password needs at least 8 characters." :
        password != confirm ? "The two passwords are not the same." :
        null;

    internal static string? DetailsProblem(string name, string publicHost) =>
        name.Length == 0 ? "Give your node a name." :
        Uri.CheckHostName(publicHost) is not (UriHostNameType.Dns or UriHostNameType.IPv4)
            ? "The public host is an address such as 203.0.113.10 or a domain, without http:// or a port."
            : null;

    private async Task FillPublicHostAsync()
    {
        if (PublicHostBox.Text.Length > 0)
        {
            return;
        }

        try
        {
            IPAddress? address = await StunClient.GetPublicAddressAsync(StunHost, StunPort, _closed);
            if (PublicHostBox.Text.Length == 0 && address is not null)
            {
                PublicHostBox.Text = address.ToString();
            }
        }
        catch (OperationCanceledException)
        {
            // The launcher is closing.
        }
    }

    private void StartFinish()
    {
        _finishCts?.Cancel();
        _finishCts = CancellationTokenSource.CreateLinkedTokenSource(_closed);
        _finish = FinishAsync(_finishCts.Token);
    }

    /// <summary>Hands the two forms to the node as soon as it runs, then waits for Main Server.</summary>
    private async Task FinishAsync(CancellationToken ct)
    {
        NextButton.Content = "Finish";
        NextButton.IsEnabled = false;
        SetupProblem.Text = string.Empty;
        ShowOnboarding("BusyBrush", "Waiting for the node", "It starts when its server files are copied.", null);
        try
        {
            if (_install is not null)
            {
                await _install.WaitAsync(ct);
            }

            using var client = new NodePanelClient(_node.Page ?? throw new NodePanelException("The node is not installed."));
            if (!_ownerMade)
            {
                await client.CreateOwnerAsync(ReadSetupCode() ?? string.Empty, UsernameBox.Text.Trim(), PasswordInput.Password, ct);
                _ownerMade = true;
                _setupCodeFile.Delete();
                BackButton.Visibility = Visibility.Hidden;
            }
            else
            {
                await client.LogInAsync(UsernameBox.Text.Trim(), PasswordInput.Password, ct);
            }

            await _startServer();
            await client.SaveSettingsAsync(
                new NodeSettings(NodeNameBox.Text.Trim(), (string)RegionBox.SelectedItem, PublicHostBox.Text.Trim(), (int)MaxServersBox.SelectedItem, SetupReach.IsNat), ct);
            NodeOnboarding onboarding = await client.GetOnboardingAsync(ct);
            if (onboarding is { Locked: false, State: not ("waiting" or "approved") })
            {
                onboarding = await client.RequestOnboardingAsync(ct);
            }

            // The rest happens in the node, with or without this page.
            _onboardingDone = true;
            NextButton.IsEnabled = true;
            while (true)
            {
                string server = _getServer().Name;
                switch (onboarding.State)
                {
                    case "approved":
                        ShowOnboarding("GoodBrush", "Approved", $"{NodeNameBox.Text.Trim()} can show its game servers on {server}.", onboarding.Code);
                        return;
                    case "error":
                        ShowOnboarding("BadBrush", "Main Server did not answer", "You can ask again in the node, under Onboarding." + (string.IsNullOrWhiteSpace(onboarding.Error) ? "" : $" ({onboarding.Error})"), onboarding.Code);
                        return;
                    default:
                        ShowOnboarding("BusyBrush", "Waiting for approval", $"{server} has to approve this code.", onboarding.Code);
                        break;
                }

                await Task.Delay(OnboardingInterval, ct);
                onboarding = await client.GetOnboardingAsync(ct);
            }
        }
        catch (OperationCanceledException)
        {
            // Back, or the launcher is closing.
        }
        catch (Exception ex) when (ex is NodePanelException or NodeSetupException or ClientUpdateException or IOException or UnauthorizedAccessException)
        {
            ShowOnboarding("BadBrush", "Not done yet", ex.Message, null);
            NextButton.Content = _onboardingDone ? "Finish" : "Try again";
            NextButton.IsEnabled = true;
        }
    }

    private void ShowOnboarding(string brush, string state, string text, string? code)
    {
        OnboardingDot.Fill = Brush(brush);
        OnboardingState.Text = state;
        OnboardingText.Text = text;
        OnboardingCode.Text = code ?? string.Empty;
        OnboardingCodeBox.Visibility = string.IsNullOrEmpty(code) ? Visibility.Collapsed : Visibility.Visible;
        (string fill, string border) = brush switch
        {
            "GoodBrush" => ("#12231F", "#2C7A5B"),
            "BadBrush" => ("#2A1513", "#8A3A30"),
            _ => ("#1B2A33", "#4F6672")
        };
        OnboardingBox.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(fill));
        OnboardingBox.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(border));
    }

    // --- Helpers ----------------------------------------------------------------------------------------------------

    /// <summary>
    /// Where a Main Server takes nodes: <c>wss://host/node</c> behind its TLS front, and the plain port 9010 on this PC.
    /// The player-hosted matches use the same rule (<see cref="HelperSessionClient.BuildHelperWebSocketUri"/>).
    /// </summary>
    internal static string MainAddress(string serverHost)
    {
        (string host, _) = GameLauncher.SplitHostPort(serverHost);
        return new Uri(HelperSessionClient.BuildHelperWebSocketUri(host), "/node").AbsoluteUri;
    }

    /// <summary>
    /// The node asks for this code before it accepts its owner, so that no other program on this PC is faster. It is
    /// kept until then, encrypted for this Windows user, because the launcher can be closed in between.
    /// </summary>
    private string NewSetupCode()
    {
        string code = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        _setupCodeFile.Write(Encoding.ASCII.GetBytes(code));
        return code;
    }

    private string? ReadSetupCode() => _setupCodeFile.Read() is { Length: > 0 } code ? Encoding.ASCII.GetString(code) : null;

    private long FreeDiskBytes()
    {
        try
        {
            return new DriveInfo(Path.GetPathRoot(_node.Home)!).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return 0;
        }
    }

    /// <summary>The address a router knows this PC by. Connecting a UDP socket sends nothing.</summary>
    private static string FindLocalAddress()
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Connect(IPAddress.Parse("192.0.2.1"), 9);
            return ((IPEndPoint)socket.LocalEndPoint!).Address.ToString();
        }
        catch (SocketException)
        {
            return string.Empty;
        }
    }

    private SolidColorBrush Brush(string key) => (SolidColorBrush)FindResource(key);

    private static string Count(int number, string what) => number == 1 ? $"1 {what}" : $"{number} {what}s";

    private static string VersionText(Version version) =>
        version.Build > 0 ? $"v{version.Major}.{version.Minor}.{version.Build}" : $"v{version.Major}.{version.Minor}";
}
