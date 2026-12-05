using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace AstroLan.UI;

/// <summary>Matches the native window frame (dark mode flag and border colour) to the current theme.</summary>
internal static class DarkWindowChrome
{
    private const int UseImmersiveDarkMode = 20;
    private const int UseImmersiveDarkModeLegacy = 19;
    private const int BorderColor = 34;
    private const int DarkBorderColorRef = 0x0020100B;
    private const int LightBorderColorRef = 0x00E8DCD3; // COLORREF is 0x00BBGGRR

    public static void Apply(Window window)
    {
        window.SourceInitialized += (_, _) => Refresh(window);
    }

    public static void Refresh(Window window)
    {
        IntPtr handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero)
            return;

        int enabled = ThemeManager.IsDark ? 1 : 0;
        int result = DwmSetWindowAttribute(handle, UseImmersiveDarkMode, ref enabled, sizeof(int));
        if (result != 0)
            _ = DwmSetWindowAttribute(handle, UseImmersiveDarkModeLegacy, ref enabled, sizeof(int));

        int borderColor = ThemeManager.IsDark ? DarkBorderColorRef : LightBorderColorRef;
        _ = DwmSetWindowAttribute(handle, BorderColor, ref borderColor, sizeof(int));
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int valueSize);
}
