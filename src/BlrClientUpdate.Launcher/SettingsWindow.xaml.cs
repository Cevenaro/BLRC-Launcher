using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using BlrClientUpdate.Protocol;

namespace BlrClientUpdate.Launcher;

public partial class SettingsWindow : Window
{
    private static readonly SolidColorBrush ValidKeyBrush = new(Color.FromRgb(0x34, 0xD3, 0x99));
    private static readonly SolidColorBrush CustomKeyBrush = new(Color.FromRgb(0xFB, 0xBF, 0x24));
    private static readonly SolidColorBrush InvalidKeyBrush = new(Color.FromRgb(0xF8, 0x71, 0x71));

    public SettingsWindow(string currentUpdateUrl, string currentPublisherKey)
    {
        InitializeComponent();
        UpdateUrlBox.Text = currentUpdateUrl ?? string.Empty;
        PublisherKeyBox.Text = currentPublisherKey ?? string.Empty;
        RefreshFingerprintPreview();
    }

    public string UpdatedUpdateUrl { get; private set; } = string.Empty;

    public string UpdatedPublisherKey { get; private set; } = string.Empty;

    private void OnResetDefaultUrlClick(object sender, RoutedEventArgs e)
    {
        UpdateUrlBox.Text = LauncherSettingsService.DefaultUpdateUrl;
    }

    private void OnResetDefaultKeyClick(object sender, RoutedEventArgs e)
    {
        PublisherKeyBox.Text = string.Empty;
        RefreshFingerprintPreview();
    }

    private void OnPublisherKeyTextChanged(object sender, TextChangedEventArgs e)
    {
        RefreshFingerprintPreview();
    }

    private void RefreshFingerprintPreview()
    {
        string rawKey = (PublisherKeyBox.Text ?? string.Empty).Trim();
        if (rawKey.Length == 0)
        {
            if (string.IsNullOrWhiteSpace(LauncherSettingsService.DefaultPublisherPublicKey))
            {
                FingerprintStatusText.Foreground = CustomKeyBrush;
                FingerprintStatusText.Text =
                    "No default publisher key baked in. Paste your operator's Base64 Ed25519 public key above, or bake DefaultPublisherPublicKey before building.";
                return;
            }

            string defaultFp = !string.IsNullOrWhiteSpace(LauncherSettingsService.DefaultPublisherKeyFingerprint)
                ? LauncherSettingsService.DefaultPublisherKeyFingerprint
                : Ed25519Signing.ComputeFingerprintFromBase64(LauncherSettingsService.DefaultPublisherPublicKey);
            FingerprintStatusText.Foreground = ValidKeyBrush;
            FingerprintStatusText.Text = $"Default pinned key active · {defaultFp}";
            return;
        }

        if (Ed25519Signing.TryDecodePublicKeyBase64(rawKey, out byte[]? pubBytes, out string? error))
        {
            string fp = Ed25519Signing.ComputeFingerprint(pubBytes);
            FingerprintStatusText.Foreground = CustomKeyBrush;
            FingerprintStatusText.Text = $"Custom override key valid · {fp}";
        }
        else
        {
            FingerprintStatusText.Foreground = InvalidKeyBrush;
            FingerprintStatusText.Text = $"Invalid Ed25519 public key: {error}";
        }
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        string url = (UpdateUrlBox.Text ?? string.Empty).Trim().TrimEnd('/');
        if (url.Length > 0)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? parsedUri) ||
                (parsedUri.Scheme != Uri.UriSchemeHttp && parsedUri.Scheme != Uri.UriSchemeHttps))
            {
                MessageBox.Show(
                    this,
                    "Update Server URL must be a valid http:// or https:// URL (or empty for offline play).",
                    "Update Settings",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                UpdateUrlBox.Focus();
                return;
            }
        }

        string customKey = (PublisherKeyBox.Text ?? string.Empty).Trim();
        if (customKey.Length > 0 &&
            !Ed25519Signing.TryDecodePublicKeyBase64(customKey, out _, out string? keyError))
        {
            MessageBox.Show(
                this,
                $"Publisher Public Key is not a valid 32-byte Base64 Ed25519 public key:\n\n{keyError}",
                "Update Settings",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            PublisherKeyBox.Focus();
            return;
        }

        UpdatedUpdateUrl = url;
        UpdatedPublisherKey = customKey;
        DialogResult = true;
    }
}
