using AvaloniaApp = AstroLan.App.App;
using Avalonia;

namespace AstroLan.Linux.UI;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        AvaloniaApp.Platform = new LinuxPlatform();
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    // Also used by the Avalonia designer.
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<AvaloniaApp>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
