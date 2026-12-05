using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace AstroLan.UI;

/// <summary>
/// Handles Print Screen inside the app. When Astro LAN runs as administrator (needed for Wintun), Windows does not
/// deliver keystrokes from its elevated windows to normal-integrity screenshot tools, so Print Screen seems to do
/// nothing. The app receives the key itself, so it captures the screen (or, with Alt, its own window), copies the
/// image to the clipboard and saves a PNG under Pictures\Astro LAN.
/// </summary>
internal static class ScreenCapture
{
    private static bool _registered;

    /// <summary>Raised with the saved file path, or null if saving failed but the clipboard copy worked.</summary>
    public static event Action<string?>? Captured;

    public static void Register()
    {
        if (_registered)
            return;
        _registered = true;
        EventManager.RegisterClassHandler(typeof(Window), UIElement.PreviewKeyUpEvent, new KeyEventHandler(OnPreviewKeyUp), true);
    }

    private static void OnPreviewKeyUp(object sender, KeyEventArgs eventArgs)
    {
        bool printScreen = eventArgs.Key == Key.Snapshot || eventArgs.Key == Key.System && eventArgs.SystemKey == Key.Snapshot;
        if (!printScreen || sender is not Window window)
            return;
        eventArgs.Handled = true;

        bool windowOnly = eventArgs.Key == Key.System || (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
        int x, y, width, height;
        if (windowOnly && GetWindowRect(new WindowInteropHelper(window).Handle, out Rect32 bounds))
        {
            (x, y, width, height) = (bounds.Left, bounds.Top, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top);
        }
        else
        {
            (x, y, width, height) = (GetSystemMetrics(76), GetSystemMetrics(77), GetSystemMetrics(78), GetSystemMetrics(79));
        }
        if (width <= 0 || height <= 0)
            return;

        BitmapSource? image = Capture(x, y, width, height);
        if (image is null)
            return;

        try { Clipboard.SetImage(image); }
        catch (COMException) { }

        string? path = null;
        try
        {
            string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Astro LAN");
            Directory.CreateDirectory(folder);
            path = Path.Combine(folder, $"AstroLAN_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.png");
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using FileStream stream = File.Create(path);
            encoder.Save(stream);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            path = null;
        }
        Captured?.Invoke(path);
    }

    private static BitmapSource? Capture(int x, int y, int width, int height)
    {
        IntPtr screenDc = GetDC(IntPtr.Zero);
        IntPtr memoryDc = CreateCompatibleDC(screenDc);
        IntPtr bitmap = CreateCompatibleBitmap(screenDc, width, height);
        IntPtr previous = SelectObject(memoryDc, bitmap);
        try
        {
            const int SrcCopy = 0x00CC0020, CaptureBlt = 0x40000000;
            if (!BitBlt(memoryDc, 0, 0, width, height, screenDc, x, y, SrcCopy | CaptureBlt))
                return null;
            SelectObject(memoryDc, previous);
            BitmapSource source = Imaging.CreateBitmapSourceFromHBitmap(bitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        finally
        {
            SelectObject(memoryDc, previous);
            DeleteObject(bitmap);
            DeleteDC(memoryDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect32 { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out Rect32 rect);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int width, int height);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dest, int x, int y, int width, int height, IntPtr src, int srcX, int srcY, int rop);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
}
