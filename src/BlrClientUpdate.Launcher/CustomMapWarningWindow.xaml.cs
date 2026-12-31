using System.Media;
using System.Windows;

namespace BlrClientUpdate.Launcher;

/// <summary>Asks the player to trust the creator of a map. <c>ShowDialog</c> returns true only for the button that adds the map.</summary>
public partial class CustomMapWarningWindow : Window
{
    public CustomMapWarningWindow(string mapName)
    {
        InitializeComponent();
        MapText.Text = $"Nobody checked the map {mapName}.";
        Loaded += static (_, _) => SystemSounds.Exclamation.Play();
    }

    private void OnAddClick(object sender, RoutedEventArgs e) => DialogResult = true;
}
