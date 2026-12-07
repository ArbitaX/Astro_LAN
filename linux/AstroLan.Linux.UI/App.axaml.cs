using AstroLan.UI;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace AstroLan.Linux.UI;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        DesktopIntegration.EnsureRegistered(); // Dock icon for copies run without installing.
        AppSettings settings = AppSettings.Load();
        ThemeManager.Apply(settings.Theme);
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new MainWindow(settings);
        base.OnFrameworkInitializationCompleted();
    }
}
