using System.Windows;
using System.Windows.Threading;
using BlrClientUpdate.Protocol;

namespace BlrClientUpdate.Launcher;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        if (NodeSetup.GetPipeName(e.Args) is { } pipeName)
        {
            // The administrator part of the Community Node installer: no window, and it ends when the work is done.
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            base.OnStartup(e);
            _ = RunNodeSetupAsync(pipeName);
            return;
        }

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        base.OnStartup(e);
        MainWindow = new MainWindow();
        MainWindow.Show();
    }

    private async Task RunNodeSetupAsync(string pipeName)
    {
        int exitCode = 1;
        try
        {
            exitCode = await Task.Run(() => NodeSetup.ServeAsync(pipeName));
        }
        catch (Exception ex) when (ex is System.IO.IOException or TimeoutException)
        {
            // The window is gone, so there is nobody to tell.
        }

        Shutdown(exitCode);
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show(
            $"An unexpected error occurred:\n\n{e.Exception.Message}",
            BlrConstants.LauncherDisplayTitle,
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }
}
