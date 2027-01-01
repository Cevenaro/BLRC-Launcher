using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using BlrClientUpdate.Protocol;
using Microsoft.Win32;

namespace BlrClientUpdate.Launcher;

/// <summary>Installs, resumes or repairs the full game. Closes with <c>true</c> when the folder holds a complete game.</summary>
public partial class GameInstallWindow : Window
{
    private const string NewFolderName = "Blacklight Retribution";

    private readonly GameInstallService _service;
    private readonly IReadOnlySet<string>? _updateFiles;
    private GameInstallList? _list;
    private CancellationTokenSource? _runCts;
    private bool _closeWhenPaused;

    /// <param name="service">The installer.</param>
    /// <param name="folder">Folder to offer first, or an empty string.</param>
    /// <param name="updateFiles">Paths of the current client update, or <see langword="null"/> when unknown.</param>
    public GameInstallWindow(GameInstallService service, string folder, IReadOnlySet<string>? updateFiles)
    {
        InitializeComponent();
        _service = service;
        _updateFiles = updateFiles;
        ShowFolder(folder.Length > 0
            ? folder
            : Path.Combine(Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\", "Games", NewFolderName));
        Loaded += OnLoaded;
    }

    public string Folder => FolderBox.Text;

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            await LoadListAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is ClientUpdateException or ManifestVerificationException)
        {
            SummaryText.Text = ex.Message;
        }
    }

    private async Task<GameInstallList> LoadListAsync(CancellationToken ct)
    {
        _list ??= await _service.GetListAsync(ct);
        SummaryText.Text =
            $"Download: {FileSizeFormatter.FormatBytes(_list.Files.Sum(static f => f.PackedSize))}. " +
            $"Installed: {FileSizeFormatter.FormatBytes(_list.Files.Sum(static f => f.Size))}. " +
            "You can pause at any time and continue later.";
        return _list;
    }

    private void ShowFolder(string folder)
    {
        GameFolderState state = ExamineFolder(folder);
        if (state == GameFolderState.Other)
        {
            // The player picked something like D:\Games, so use a new folder inside it.
            folder = Path.Combine(folder, NewFolderName);
            state = ExamineFolder(folder);
        }

        FolderBox.Text = folder;
        StartButton.Content = state switch
        {
            GameFolderState.Unfinished => "Resume",
            GameFolderState.Game => "Check and repair",
            _ => "Install"
        };
        StartButton.IsEnabled = state != GameFolderState.Other;
        ProgressText.Text = state switch
        {
            GameFolderState.Other => "This folder holds other files, or can't be read. Choose an empty folder.",
            GameFolderState.Game => "The game is already here. Broken and missing files are downloaded again. Your settings stay as they are.",
            _ => string.Empty
        };
    }

    private static GameFolderState ExamineFolder(string folder)
    {
        try
        {
            return GameInstallFolder.Examine(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return GameFolderState.Other;
        }
    }

    private void OnBrowseClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Choose where to install the game" };
        if (dialog.ShowDialog(this) == true)
        {
            InstallProgressBar.Value = 0;
            ShowFolder(dialog.FolderName);
        }
    }

    private void OnPauseClick(object sender, RoutedEventArgs e) => _runCts?.Cancel();

    private async void OnStartClick(object sender, RoutedEventArgs e)
    {
        if (_runCts is not null)
        {
            return;
        }

        string folder = Folder;
        bool isRepair = ExamineFolder(folder) == GameFolderState.Game;
        using var cts = new CancellationTokenSource();
        _runCts = cts;
        SetRunning(true);
        string result;
        try
        {
            ProgressText.Text = "Loading the file list...";
            GameInstallList list = await LoadListAsync(cts.Token);
            Progress<GameInstallProgress> progress = CreateProgress();
            GameInstallPlan plan = await Task.Run(() => _service.PlanAsync(folder, list, _updateFiles, progress, cts.Token), cts.Token);
            if (isRepair && plan.Downloads.Count > 0 && !ConfirmRepair(plan))
            {
                result = "Nothing was changed.";
            }
            else
            {
                await Task.Run(() => _service.InstallAsync(folder, plan, progress, cts.Token), cts.Token);
                if (isRepair)
                {
                    string leftAlone = plan.LeftAlone.Count > 0 ? $" {plan.LeftAlone.Count} files of client updates were not touched. Check for updates to verify them." : string.Empty;
                    MessageBox.Show(
                        this,
                        (plan.Downloads.Count == 0 ? "All game files are fine." : $"Repaired {plan.Downloads.Count} files.") + leftAlone,
                        Title,
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                }

                _runCts = null;
                DialogResult = true;
                return;
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            result = "Paused. Your progress is kept.";
        }
        catch (Exception ex) when (ex is ClientUpdateException or ManifestVerificationException or StockExeException or IOException or UnauthorizedAccessException)
        {
            result = ex.Message;
        }

        _runCts = null;
        if (_closeWhenPaused)
        {
            Close();
            return;
        }

        SetRunning(false);
        ShowFolder(folder);
        ProgressText.Text = result;
    }

    private bool ConfirmRepair(GameInstallPlan plan)
        => MessageBox.Show(
               this,
               $"{plan.Downloads.Count} files are missing or changed. Download {FileSizeFormatter.FormatBytes(plan.DownloadBytes)} and replace them with the original files?",
               Title,
               MessageBoxButton.YesNo,
               MessageBoxImage.Question) == MessageBoxResult.Yes;

    private Progress<GameInstallProgress> CreateProgress()
    {
        long? startBytes = null;
        var watch = new Stopwatch();
        return new Progress<GameInstallProgress>(p =>
        {
            if (_runCts is null)
            {
                return; // A late report after the run ended.
            }

            InstallProgressBar.Value = p.Fraction * 100;
            string amount = $"{FileSizeFormatter.FormatBytes(p.DoneBytes)} of {FileSizeFormatter.FormatBytes(p.TotalBytes)}";
            if (p.Stage == GameInstallStage.Checking)
            {
                ProgressText.Text = $"Checking files: {amount}\n{p.CurrentPath}";
                return;
            }

            if (startBytes is null)
            {
                startBytes = p.DoneBytes;
                watch.Start();
            }

            double perSecond = Math.Max(0, p.DoneBytes - startBytes.Value) / Math.Max(1, watch.Elapsed.TotalSeconds);
            string speed = perSecond >= 1 ? $" at {FileSizeFormatter.FormatBytes((long)perSecond)}/s" : string.Empty;
            ProgressText.Text = $"Downloading: {amount}{speed}, {p.DoneFiles} of {p.TotalFiles} files\n{p.CurrentPath}";
        });
    }

    private void SetRunning(bool running)
    {
        StartButton.IsEnabled = !running;
        BrowseButton.IsEnabled = !running;
        PauseButton.IsEnabled = running;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_runCts is { } running)
        {
            // Closing pauses. Wait until the files are closed, then close the window.
            e.Cancel = true;
            _closeWhenPaused = true;
            running.Cancel();
        }

        base.OnClosing(e);
    }
}
