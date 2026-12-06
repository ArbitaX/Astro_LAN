using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace AstroLan.Linux.UI;

/// <summary>Small themed replacement for a message box (Avalonia has none built in).</summary>
internal static class MessageDialog
{
    public static Task ShowAsync(Window owner, string title, string message) =>
        ShowCoreAsync(owner, title, message, yesNo: false, yesText: "OK", noText: null);

    public static Task<bool> AskAsync(Window owner, string title, string message, string yesText, string noText) =>
        ShowCoreAsync(owner, title, message, yesNo: true, yesText, noText);

    private static async Task<bool> ShowCoreAsync(Window owner, string title, string message, bool yesNo, string yesText, string? noText)
    {
        bool result = false;
        var dialog = new Window
        {
            Title = title,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false
        };

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        if (yesNo && noText is not null)
        {
            var no = new Button { Content = noText, MinWidth = 96 };
            no.Classes.Add("secondary");
            no.Click += (_, _) => dialog.Close();
            buttons.Children.Add(no);
        }
        var yes = new Button { Content = yesText, MinWidth = 96, IsDefault = true };
        yes.Classes.Add("accent");
        yes.Click += (_, _) => { result = true; dialog.Close(); };
        buttons.Children.Add(yes);

        dialog.Content = new StackPanel
        {
            Margin = new Thickness(22),
            Spacing = 18,
            Children =
            {
                new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeight.SemiBold },
                new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, FontSize = 13 },
                buttons
            }
        };
        await dialog.ShowDialog(owner);
        return result;
    }
}
