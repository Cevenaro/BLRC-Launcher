using System.Windows.Media;
using BlrClientUpdate.Protocol;

namespace BlrClientUpdate.Launcher;

/// <summary>
/// Presentation row model for the Files inspection <c>DataGrid</c> in <see cref="MainWindow"/>.
/// </summary>
public sealed class FileRowViewModel
{
    private static readonly SolidColorBrush MatchBg = CreateFrozenBrush(0x06, 0x4E, 0x3B);
    private static readonly SolidColorBrush MatchFg = CreateFrozenBrush(0x34, 0xD3, 0x99);
    private static readonly SolidColorBrush OutdatedBg = CreateFrozenBrush(0x45, 0x1A, 0x03);
    private static readonly SolidColorBrush OutdatedFg = CreateFrozenBrush(0xFB, 0xBF, 0x24);
    private static readonly SolidColorBrush MissingBg = CreateFrozenBrush(0x45, 0x0A, 0x0A);
    private static readonly SolidColorBrush MissingFg = CreateFrozenBrush(0xF8, 0x71, 0x71);

    public FileRowViewModel(FileInspectionItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        Item = item;
        Path = item.Path;
        Size = item.Size;
        FormattedSize = FileSizeFormatter.FormatBytes(item.Size);
        InstallMode = item.InstallMode;
        Sha256 = item.Sha256;

        (StatusText, StatusBackground, StatusForeground) = item.Status switch
        {
            FileInstallStatus.Match => ("match", MatchBg, MatchFg),
            FileInstallStatus.Outdated => ("outdated", OutdatedBg, OutdatedFg),
            _ => ("missing", MissingBg, MissingFg)
        };

        ToolTipText = $"{item.Path}\nStatus: {StatusText} (mode: {item.InstallMode})\nSize: {item.Size:N0} bytes ({FormattedSize})\nSHA-256: {item.Sha256}";
    }

    public FileInspectionItem Item { get; }

    public string StatusText { get; }

    public Brush StatusBackground { get; }

    public Brush StatusForeground { get; }

    public string Path { get; }

    public long Size { get; }

    public string FormattedSize { get; }

    public string InstallMode { get; }

    public string Sha256 { get; }

    public string ToolTipText { get; }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
