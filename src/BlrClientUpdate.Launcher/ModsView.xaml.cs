using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using BlrClientUpdate.Protocol;
using Microsoft.Win32;

namespace BlrClientUpdate.Launcher;

/// <summary>The login on the community site, and the mods: what the game server has, what is installed, and what the site lists.</summary>
public partial class ModsView : UserControl
{
    private static readonly TimeSpan SignInTimeout = TimeSpan.FromMinutes(10);

    private CommunityService _community = null!;
    private Func<ModService?> _createMods = null!;
    private ModService? _mods;
    private CancellationToken _closed;
    private CancellationTokenSource? _signIn;

    public ModsView()
    {
        InitializeComponent();
        IsVisibleChanged += OnIsVisibleChanged;
    }

    /// <summary>The player logged in or out, or linked a game account.</summary>
    public event EventHandler? MemberChanged;

    /// <summary>A mod is being downloaded, removed or checked, so its files must stay as they are.</summary>
    public bool IsBusy { get; private set; }

    /// <param name="createMods">The mods of the installed game and the selected server, or null without a game.</param>
    public void Initialize(CommunityService community, Func<ModService?> createMods, CancellationToken closed)
    {
        _community = community;
        _createMods = createMods;
        _closed = closed;
        _closed.Register(() => _signIn?.Cancel());
        ShowAccount();
    }

    private async void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible && _community is not null)
        {
            await Task.WhenAll(LoadModsAsync(), RefreshAccountAsync());
        }
    }

    private Task LoadModsAsync() => RunAsync("Checking the mods...", async () =>
    {
        _mods = _createMods();
        await ShowModsAsync();
    });

    private async Task ShowModsAsync()
    {
        var notes = new List<string>();
        ModService? mods = _mods;
        Task<IReadOnlyList<CommunityMod>> siteTask = ReadSiteAsync(notes);
        IReadOnlyList<InstalledMod> installed = [];
        bool listLoaded = false;
        if (mods is null)
        {
            notes.Add("Select your game in Settings to download mods.");
        }
        else
        {
            try
            {
                await mods.RefreshAsync(_closed);
                listLoaded = true;
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidDataException ||
                                       (ex is OperationCanceledException && !_closed.IsCancellationRequested))
            {
                notes.Add("The mod list of the selected server is not available, so nothing can be downloaded now.");
            }

            IReadOnlyList<string> moved = await Task.Run(() => mods.MoveKnownMapsAsync(_closed));
            if (moved.Count > 0)
            {
                notes.Add($"These maps were copied by hand and are now under Mods: {string.Join(", ", moved)}.");
            }

            installed = await Task.Run(() => mods.InspectAsync(_closed));
        }

        IReadOnlyList<ModRow> rows = ModRow.Build(await siteTask, mods?.Listed ?? [], installed, listLoaded);
        ModsGrid.ItemsSource = rows;
        ModsText.Text = rows.Count == 0 ? "There are no mods yet." : string.Empty;
        StatusText.Text = string.Join(" ", notes);
    }

    private async Task<IReadOnlyList<CommunityMod>> ReadSiteAsync(List<string> notes)
    {
        try
        {
            return await _community.GetModsAsync(_closed);
        }
        catch (CommunityException ex)
        {
            notes.Add(ex.Message);
            return [];
        }
    }

    private async void OnActionClick(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is ModRow { CanAct: true } row && _mods is { } mods)
        {
            await (row.Installed ? UninstallAsync(row, mods) : DownloadAsync(row, mods));
        }
    }

    private async Task DownloadAsync(ModRow row, ModService mods)
    {
        bool downloading = true;
        var progress = new Progress<double>(p =>
        {
            if (downloading)
            {
                StatusText.Text = $"Downloading {row.Name}: {p:P0}";
            }
        });
        await RunAsync($"Downloading {row.Name}...", async () =>
        {
            try
            {
                await Task.Run(() => mods.InstallAsync(row.Id, progress, _closed));
            }
            finally
            {
                downloading = false;
            }

            await ShowModsAsync();
        });
    }

    private async void OnAddMapClick(object sender, RoutedEventArgs e)
    {
        if (_mods is not { } mods)
        {
            StatusText.Text = "Select your game in Settings to add a map.";
            return;
        }

        Window owner = Window.GetWindow(this)!;
        var dialog = new OpenFileDialog
        {
            Title = "Select a custom map",
            Filter = $"Map (*.zip, {ModRules.MapInfoFile})|*.zip;{ModRules.MapInfoFile}"
        };
        if (dialog.ShowDialog(owner) != true)
        {
            return;
        }

        bool Trusts(ModDescriptor map) =>
            Dispatcher.Invoke(() => new CustomMapWarningWindow(map.Name) { Owner = owner }.ShowDialog() == true);
        await RunAsync("Checking the map...", async () =>
        {
            ModDescriptor? added = await Task.Run(() => mods.AddCustomMapAsync(dialog.FileName, Trusts, _closed));
            await ShowModsAsync();
            StatusText.Text = added is null
                ? "The map was not added."
                : $"{added.Name} was added. Create a private match in the game to play it.";
        });
    }

    private Task UninstallAsync(ModRow row, ModService mods) =>
        RunAsync($"Uninstalling {row.Name}...", async () =>
        {
            await Task.Run(() =>
            {
                if (row.Folder.Length == 0)
                {
                    mods.Remove(row.Id);
                }
                else
                {
                    mods.RemoveCustomMap(row.Folder);
                }
            });
            await ShowModsAsync();
        });

    /// <summary>One change at a time. The status line shows what runs, and then what went wrong.</summary>
    private async Task RunAsync(string status, Func<Task> work)
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        ModsGrid.IsEnabled = AddMapButton.IsEnabled = false;
        StatusText.Text = status;
        try
        {
            await work();
        }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested)
        {
            // The window closed.
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "The download stopped. Try again.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText.Text = $"The files cannot be changed. Close the game and try again. ({ex.Message})";
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or ManifestVerificationException)
        {
            StatusText.Text = ex.Message;
        }
        finally
        {
            IsBusy = false;
            ModsGrid.IsEnabled = AddMapButton.IsEnabled = true;
        }
    }

    /// <summary>Asks the site again, because the player may have linked a game account in the browser.</summary>
    private async Task RefreshAccountAsync()
    {
        try
        {
            await _community.RefreshMemberAsync(_closed);
            ShowAccount();
        }
        catch (CommunityException ex)
        {
            ShowAccount(ex.Message);
        }
        catch (OperationCanceledException)
        {
            // The window closed.
        }
    }

    public void ShowAccount(string? problem = null)
    {
        CommunityMember? member = _community.Member;
        bool signingIn = _signIn is not null;
        AccountText.Text = member?.Name ?? "Not logged in";
        AccountHintText.Text = problem ?? (signingIn
            ? "Finish the login in your browser, then come back here."
            : member switch
            {
                null => "Log in with your browser to go straight into the game when you press Play.",
                { Linked: false } => "Link your game account on the site to go straight into the game when you press Play.",
                _ => "Your game account is linked."
            });
        LinkButton.Visibility = member is { Linked: false } ? Visibility.Visible : Visibility.Collapsed;
        AccountButton.Content = signingIn ? "Cancel" : member is null ? "Log in with browser" : "Log out";
        MemberChanged?.Invoke(this, EventArgs.Empty);
    }

    private async void OnAccountClick(object sender, RoutedEventArgs e)
    {
        if (_signIn is not null)
        {
            _signIn.Cancel();
        }
        else if (_community.Member is null)
        {
            await SignInAsync();
        }
        else
        {
            await SignOutAsync();
        }
    }

    private async Task SignInAsync()
    {
        string? problem = null;
        using var signIn = new CancellationTokenSource(SignInTimeout);
        _signIn = signIn;
        ShowAccount();
        try
        {
            await _community.SignInAsync(OpenInBrowser, signIn.Token);
            Window.GetWindow(this)?.Activate();
        }
        catch (OperationCanceledException)
        {
            // The player cancelled, closed the launcher or left the login page open.
        }
        catch (Exception ex) when (ex is CommunityException or Win32Exception)
        {
            problem = ex.Message;
        }
        finally
        {
            _signIn = null;
        }

        ShowAccount(problem);
    }

    private async Task SignOutAsync()
    {
        string? problem = null;
        AccountButton.IsEnabled = false;
        try
        {
            await _community.SignOutAsync();
        }
        catch (CommunityException ex)
        {
            problem = ex.Message;
        }

        AccountButton.IsEnabled = true;
        ShowAccount(problem);
    }

    private void OnLinkClick(object sender, RoutedEventArgs e) => TryOpenInBrowser(_community.AccountPage);

    private void OnOpenModClick(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is ModRow row && _community.PageAddress(row.Page) is { } page)
        {
            TryOpenInBrowser(page);
        }
    }

    private void TryOpenInBrowser(Uri page)
    {
        try
        {
            OpenInBrowser(page);
        }
        catch (Win32Exception ex)
        {
            ShowAccount(ex.Message);
        }
    }

    private static void OpenInBrowser(Uri page) =>
        Process.Start(new ProcessStartInfo(page.AbsoluteUri) { UseShellExecute = true })?.Dispose();
}
