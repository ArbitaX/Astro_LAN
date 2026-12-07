using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace AstroLan.App;

/// <summary>
/// Themed message box drawn over the main view. Android has no separate windows, so dialogs are a layer of the view
/// on every platform.
/// </summary>
internal static class MessageOverlay
{
    public static Task ShowAsync(Panel layer, string title, string message) =>
        ShowCoreAsync(layer, title, message, yesNo: false, yesText: "OK", noText: null);

    public static Task<bool> AskAsync(Panel layer, string title, string message, string yesText, string noText) =>
        ShowCoreAsync(layer, title, message, yesNo: true, yesText, noText);

    /// <summary>Shows any content (such as the settings) on the layer until <paramref name="done"/> completes.</summary>
    public static async Task<T> ShowContentAsync<T>(Panel layer, Control content, Task<T> done)
    {
        layer.Children.Add(content);
        layer.IsVisible = true;
        try
        {
            return await done;
        }
        finally
        {
            layer.Children.Remove(content);
            layer.IsVisible = layer.Children.Count > 0;
        }
    }

    private static Task<bool> ShowCoreAsync(Panel layer, string title, string message, bool yesNo, string yesText, string? noText)
    {
        var result = new TaskCompletionSource<bool>();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        if (yesNo && noText is not null)
        {
            var no = new Button { Content = noText, MinWidth = 96 };
            no.Classes.Add("secondary");
            no.Click += (_, _) => result.TrySetResult(false);
            buttons.Children.Add(no);
        }
        var yes = new Button { Content = yesText, MinWidth = 96, IsDefault = true };
        yes.Classes.Add("accent");
        yes.Click += (_, _) => result.TrySetResult(true);
        buttons.Children.Add(yes);

        var card = new Border
        {
            MaxWidth = 440,
            Margin = new Thickness(16),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new StackPanel
            {
                Spacing = 18,
                Children =
                {
                    new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeight.SemiBold },
                    new SelectableTextBlock { Text = message, TextWrapping = TextWrapping.Wrap, FontSize = 13 },
                    buttons
                }
            }
        };
        card.Classes.Add("card");
        card.Classes.Add("dialog");
        return ShowContentAsync(layer, card, result.Task);
    }
}
