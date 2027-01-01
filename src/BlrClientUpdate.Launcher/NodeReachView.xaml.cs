using System.Windows;
using System.Windows.Controls;

namespace BlrClientUpdate.Launcher;

/// <summary>How players reach the node: an open port, or a connection through their launcher.</summary>
public partial class NodeReachView : UserControl
{
    public NodeReachView() => InitializeComponent();

    /// <summary>The user picked one of the two.</summary>
    public event EventHandler? Picked;

    public bool IsNat
    {
        get => NatOption.IsChecked == true;
        set => (NatOption.IsChecked, PortsOption.IsChecked) = (value, !value);
    }

    public string LocalAddress
    {
        set => LocalAddressText.Text = value;
    }

    /// <param name="note">What the user has to know about NAT traversal here, or empty.</param>
    public void ShowNat(bool available, string note)
    {
        NatOption.IsEnabled = available;
        NatNote.Text = note;
        NatNote.Visibility = note.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnClick(object sender, RoutedEventArgs e) => Picked?.Invoke(this, EventArgs.Empty);
}
