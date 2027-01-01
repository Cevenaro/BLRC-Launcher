using System.ComponentModel;
using System.Diagnostics;
using System.Windows;

namespace BlrClientUpdate.Launcher;

/// <summary>The login on the community site, and the mods that are listed there.</summary>
public partial class CommunityWindow : Window
{
    private static readonly TimeSpan SignInTimeout = TimeSpan.FromMinutes(10);

    private readonly CommunityService _community;
    private readonly CancellationTokenSource _closed = new();
    private CancellationTokenSource? _signIn;

    public CommunityWindow(CommunityService community)
    {
        InitializeComponent();
        _community = community;
        ShowAccount();
        Loaded += OnLoaded;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        _signIn?.Cancel();
        _closed.Cancel();
        base.OnClosing(e);
    }

    private async void OnLoaded(object sender, RoutedEventArgs e) =>
        await Task.WhenAll(LoadModsAsync(), RefreshAccountAsync());

    private async Task LoadModsAsync()
    {
        ModsText.Text = "Loading mods...";
        try
        {
            IReadOnlyList<CommunityMod> mods = await _community.GetModsAsync(_closed.Token);
            ModsGrid.ItemsSource = mods;
            ModsText.Text = mods.Count == 0 ? "There are no mods on the site yet." : string.Empty;
        }
        catch (CommunityException ex)
        {
            ModsText.Text = ex.Message;
        }
        catch (OperationCanceledException)
        {
            // The window closed.
        }
    }

    /// <summary>Asks the site again, because the player may have linked a game account in the browser.</summary>
    private async Task RefreshAccountAsync()
    {
        try
        {
            await _community.RefreshMemberAsync(_closed.Token);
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

    private void ShowAccount(string? problem = null)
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
                _ => "Play takes you straight into the game on the US / AU server."
            });
        LinkButton.Visibility = member is { Linked: false } ? Visibility.Visible : Visibility.Collapsed;
        AccountButton.Content = signingIn ? "Cancel" : member is null ? "Log in with browser" : "Log out";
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
            Activate();
        }
        catch (OperationCanceledException)
        {
            // The player cancelled, closed the window or left the login page open.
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
        if (((FrameworkElement)sender).DataContext is CommunityMod mod && _community.PageAddress(mod.Page) is { } page)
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
