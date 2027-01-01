using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using BlrClientUpdate.Protocol;
using Microsoft.Win32;

namespace BlrClientUpdate.Launcher;

public sealed record ModRow(string Id, string Name, string Version, string Size, string Author, string Modes, string State, string Colour, string? Folder = null);

public partial class ModsWindow : Window
{
    private readonly ModService _mods;
    private readonly CancellationTokenSource _closed = new();

    public ModsWindow(ModService mods)
    {
        InitializeComponent();
        _mods = mods;
        Loaded += async (_, _) => await RunAsync("Checking the installed mods...", RefreshAsync);
        Closed += (_, _) => _closed.Cancel();
    }

    public async Task RefreshAsync()
    {
        string? offline = null;
        try
        {
            await _mods.RefreshAsync(_closed.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidDataException || (ex is OperationCanceledException && !_closed.IsCancellationRequested))
        {
            offline = "The mod list of the server is not available. ";
        }

        IReadOnlyList<string> moved = await _mods.MoveKnownMapsAsync(_closed.Token);
        IReadOnlyList<InstalledMod> installed = await Task.Run(() => _mods.InspectAsync(_closed.Token));
        InstalledGrid.ItemsSource = installed.OrderBy(static m => m.State == ModState.Ready).Select(static m => m.Folder is null
            ? Row(m.Id, m.Mod, m.Text, Colour(m.State)) with { Version = ModRules.IsCustom(m.Id) ? m.Id.Substring(ModRules.CustomPrefix.Length, 8) : m.Mod?.Version ?? "" }
            : Row(string.Empty, m.Mod, m.Text, Colour(m.State)) with { Name = m.Mod?.Name ?? Path.GetFileName(m.Folder), Version = "", Folder = m.Folder }).ToList();
        BrowseGrid.ItemsSource = _mods.Listed.Where(static m => m.Approved)
            .Select(m => Row(m.Mod.Id, m.Mod, installed.FirstOrDefault(i => i.Id == m.Mod.Id) switch
            {
                null => "Available",
                { State: ModState.Ready } => "Installed",
                _ => "Download again"
            }, "#E2E8F0"))
            .ToList();
        StatusText.Text = offline + (moved.Count > 0 ? $"Moved to the mods: {string.Join(", ", moved)}. " : "") +
                          $"{installed.Count(static m => m.State == ModState.Ready)} mods ready.";
    }

    private static string Colour(ModState state) => state switch
    {
        ModState.Ready => "#4ADE80",
        ModState.Refused => "#F87171",
        _ => "#FBBF24"
    };

    private static ModRow Row(string id, ModDescriptor? mod, string state, string colour)
        => new(id, mod?.Name ?? id, mod?.Version ?? "", mod is null ? "" : $"{mod.Size / 1048576.0:0} MB", mod?.Author ?? "",
            mod is null ? "" : string.Join(", ", mod.Maps.SelectMany(static m => m.Modes).Distinct()), state, colour);

    private async void OnRemoveClick(object sender, RoutedEventArgs e)
    {
        if (InstalledGrid.SelectedItem is not ModRow row)
        {
            StatusText.Text = "Select an installed mod first.";
            return;
        }

        await RunAsync($"Removing {row.Name}...", async () =>
        {
            await Task.Run(() =>
            {
                if (row.Folder is null)
                {
                    _mods.Remove(row.Id);
                }
                else
                {
                    _mods.RemoveCustomMap(row.Folder);
                }
            });
            await RefreshAsync();
        });
    }

    private async void OnAddClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Select a custom map",
            Filter = $"Map (*.zip, {ModRules.MapInfoFile})|*.zip;{ModRules.MapInfoFile}"
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        await RunAsync("Checking the map...", async () =>
        {
            ModDescriptor? added = await Task.Run(() => _mods.AddCustomMapAsync(dialog.FileName, mod => Dispatcher.Invoke(() => new CustomMapWarningWindow(mod.Name) { Owner = this }.ShowDialog() == true), _closed.Token));
            await RefreshAsync();
            StatusText.Text = added is null ? "The map was not added." : $"{added.Name} was added. Create a private server in the game to play it.";
        });
    }

    private async void OnInstallClick(object sender, RoutedEventArgs e)
    {
        if (BrowseGrid.SelectedItem is not ModRow row)
        {
            StatusText.Text = "Select a mod in the list first.";
            return;
        }

        var progress = new Progress<double>(p =>
        {
            if (!InstallButton.IsEnabled)
            {
                StatusText.Text = $"Downloading {row.Name}: {p:P0}";
            }
        });
        await RunAsync($"Downloading {row.Name}...", async () =>
        {
            await Task.Run(() => _mods.InstallAsync(row.Id, progress, _closed.Token));
            await RefreshAsync();
        });
    }

    private async Task RunAsync(string status, Func<Task> work)
    {
        InstallButton.IsEnabled = RemoveButton.IsEnabled = AddButton.IsEnabled = false;
        StatusText.Text = status;
        try
        {
            await work();
        }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested)
        {
            // The window is closed.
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
            InstallButton.IsEnabled = RemoveButton.IsEnabled = AddButton.IsEnabled = true;
        }
    }
}
