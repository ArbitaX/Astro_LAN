using AstroLan.UI;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace AstroLan.App;

public partial class App : Application
{
    /// <summary>Set by the head project (Linux or Android) before Avalonia starts.</summary>
    public static IAppPlatform Platform { get; set; } = null!;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        Platform.OnAppStarted();
        AppSettings settings = AppSettings.Load();
        ThemeManager.Apply(settings.Theme);
        var view = new MainView(settings, Platform);
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new MainWindow(view);
        else if (ApplicationLifetime is ISingleViewApplicationLifetime singleView)
            singleView.MainView = view;
        base.OnFrameworkInitializationCompleted();
    }
}
