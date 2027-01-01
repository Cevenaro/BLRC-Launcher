using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace BlrClientUpdate.Launcher;

internal static class WindowTheme
{
    private const int UseImmersiveDarkMode = 20;

    /// <summary>Windows 10 before version 2004 doesn't know this and keeps its own colour.</summary>
    public static void UseDarkTitleBar(Window window)
    {
        int on = 1;
        _ = DwmSetWindowAttribute(new WindowInteropHelper(window).Handle, UseImmersiveDarkMode, ref on, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);
}
