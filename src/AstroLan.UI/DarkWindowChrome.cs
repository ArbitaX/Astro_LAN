using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace AstroLan.UI;

internal static class DarkWindowChrome
{
    private const int UseImmersiveDarkMode = 20;
    private const int UseImmersiveDarkModeLegacy = 19;
    private const int BorderColor = 34;
    private const int DarkBorderColorRef = 0x0020100B;

    public static void Apply(Window window)
    {
        window.SourceInitialized += (_, _) => ApplyToHandle(new WindowInteropHelper(window).Handle);
    }

    private static void ApplyToHandle(IntPtr handle)
    {
        int enabled = 1;
        int result = DwmSetWindowAttribute(handle, UseImmersiveDarkMode, ref enabled, sizeof(int));
        if (result != 0)
            _ = DwmSetWindowAttribute(handle, UseImmersiveDarkModeLegacy, ref enabled, sizeof(int));

        int borderColor = DarkBorderColorRef;
        _ = DwmSetWindowAttribute(handle, BorderColor, ref borderColor, sizeof(int));
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int valueSize);
}
