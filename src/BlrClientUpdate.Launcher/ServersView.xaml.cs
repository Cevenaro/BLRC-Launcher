using System.Globalization;
using System.Windows;
using System.Windows.Controls;

namespace BlrClientUpdate.Launcher;

public partial class ServersView : UserControl
{
    public ServersView()
    {
        InitializeComponent();
    }

    /// <summary>The player saved another list, which is now in <see cref="ParsedServers"/>.</summary>
    public event EventHandler? Saved;

    public void Show(IEnumerable<ServerEntry> currentServers) => PopulateText(currentServers);

    public IReadOnlyList<ServerEntry> ParsedServers { get; private set; } = [];

    private void PopulateText(IEnumerable<ServerEntry> servers)
    {
        ServersTextBox.Text = string.Join(
            Environment.NewLine,
            servers.Select(static s => $"{s.Name} = {s.Host}"));
    }

    private void OnRestoreDefaultsClick(object sender, RoutedEventArgs e)
    {
        PopulateText(LauncherSettingsService.GetDefaultServers());
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        var parsed = new List<ServerEntry>();
        string[] lines = (ServersTextBox.Text ?? string.Empty)
            .Split(["\r\n", "\n"], StringSplitOptions.None);

        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            int eqIdx = line.IndexOf('=');
            if (eqIdx <= 0 || eqIdx == line.Length - 1)
            {
                MessageBox.Show(
                    Window.GetWindow(this)!,
                    $"Line {i + 1} must follow 'name = host' or 'name = host:port':\n\n{line}",
                    "Game Servers",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            string name = line[..eqIdx].Trim();
            string hostSpec = line[(eqIdx + 1)..].Trim();

            if (name.Length == 0 || hostSpec.Length == 0)
            {
                MessageBox.Show(
                    Window.GetWindow(this)!,
                    $"Line {i + 1} has an empty server name or host.",
                    "Game Servers",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            if (hostSpec.Any(char.IsWhiteSpace))
            {
                MessageBox.Show(
                    Window.GetWindow(this)!,
                    $"Line {i + 1} host '{hostSpec}' must not contain spaces.",
                    "Game Servers",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            if (hostSpec.Contains(':'))
            {
                int colonIdx = hostSpec.LastIndexOf(':');
                string hostPart = hostSpec[..colonIdx];
                string portPart = hostSpec[(colonIdx + 1)..];
                if (hostPart.Length == 0 ||
                    hostPart.Contains(':') ||
                    !int.TryParse(portPart, NumberStyles.None, CultureInfo.InvariantCulture, out int port) ||
                    port is < 1 or > 65535)
                {
                    MessageBox.Show(
                        Window.GetWindow(this)!,
                        $"Line {i + 1} has an invalid host:port '{hostSpec}'. Port must be between 1 and 65535.",
                        "Game Servers",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                    return;
                }
            }

            parsed.Add(new ServerEntry(name, hostSpec));
        }

        if (parsed.Count == 0)
        {
            MessageBox.Show(
                Window.GetWindow(this)!,
                "Add at least one game server entry.",
                "Game Servers",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        ParsedServers = parsed;
        SavedText.Text = "Saved.";
        Saved?.Invoke(this, EventArgs.Empty);
    }
}
