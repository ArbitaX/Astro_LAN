using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace AstroLan.App;

/// <summary>Desktop window around the main view; it stops the network before closing.</summary>
internal sealed class MainWindow : Window
{
    private readonly MainView _view;
    private bool _allowClose;

    public MainWindow(MainView view)
    {
        _view = view;
        Title = "Astro LAN";
        Width = 1120;
        Height = 790;
        MinWidth = 940;
        MinHeight = 660;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        using (Stream icon = AssetLoader.Open(new Uri("avares://AstroLan.App/Assets/astro-symbol.png")))
            Icon = new WindowIcon(new Bitmap(icon));
        Content = view;
        Closing += Window_Closing;
    }

    private async void Window_Closing(object? sender, WindowClosingEventArgs e)
    {
        if (_allowClose || !_view.IsNetworkRunning)
            return;
        e.Cancel = true;
        await _view.StopNetworkAsync();
        _allowClose = true;
        Close();
    }
}
