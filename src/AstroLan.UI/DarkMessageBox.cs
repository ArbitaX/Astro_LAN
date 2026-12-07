using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;

namespace AstroLan.UI;

/// <summary>Dark, app-styled replacement for <see cref="MessageBox"/>.</summary>
internal static class DarkMessageBox
{
    private const double ShadowMargin = 18;

    public static MessageBoxResult Show(Window? owner, string text, string caption,
        MessageBoxButton buttons = MessageBoxButton.OK, MessageBoxImage image = MessageBoxImage.None, string? language = null)
    {
        MessageBoxResult result = buttons is MessageBoxButton.YesNo ? MessageBoxResult.No : MessageBoxResult.OK;

        var window = new Window
        {
            Title = caption,
            Width = 420 + 2 * ShadowMargin,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ShowInTaskbar = owner is null,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
            Foreground = Brush("PrimaryText"),
            Opacity = 0
        };
        TextOptions.SetTextFormattingMode(window, TextFormattingMode.Display);
        window.FontFamily = (FontFamily)Application.Current.FindResource("AppFont");
        if (owner is { IsLoaded: true })
            window.Owner = owner;

        var root = new DockPanel();

        // Title bar
        var titleBar = new Grid { Height = 36 };
        DockPanel.SetDock(titleBar, Dock.Top);
        titleBar.Children.Add(new TextBlock
        {
            Text = caption,
            FontSize = 12,
            Foreground = Brush("MutedText"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(16, 0, 40, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        var closeButton = new Button
        {
            Style = (Style)Application.Current.FindResource("MacWindowButtonStyle"),
            Background = new SolidColorBrush(Color.FromRgb(0xFF, 0x5F, 0x57)),
            Tag = "×",
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0),
            IsCancel = buttons is MessageBoxButton.OK
        };
        closeButton.Click += (_, _) => window.Close();
        titleBar.Children.Add(closeButton);
        root.Children.Add(titleBar);

        // Buttons
        var buttonPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(20, 8, 20, 18)
        };
        DockPanel.SetDock(buttonPanel, Dock.Bottom);
        if (buttons is MessageBoxButton.YesNo)
        {
            buttonPanel.Children.Add(CreateButton(Localization.Get("No", language), secondary: true, isDefault: false, isCancel: true,
                () => { result = MessageBoxResult.No; window.Close(); }));
            buttonPanel.Children.Add(CreateButton(Localization.Get("Yes", language), secondary: false, isDefault: true, isCancel: false,
                () => { result = MessageBoxResult.Yes; window.Close(); }));
        }
        else
        {
            buttonPanel.Children.Add(CreateButton("OK", secondary: false, isDefault: true, isCancel: true,
                () => { result = MessageBoxResult.OK; window.Close(); }));
        }
        root.Children.Add(buttonPanel);

        // Body
        var body = new Grid { Margin = new Thickness(20, 4, 20, 8) };
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        if (CreateIcon(image) is { } icon)
            body.Children.Add(icon);
        var message = new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13,
            LineHeight = 19,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(message, 1);
        body.Children.Add(message);
        root.Children.Add(body);

        var scale = new ScaleTransform(0.94, 0.94);
        window.Content = new Border
        {
            Margin = new Thickness(ShadowMargin),
            CornerRadius = new CornerRadius(12),
            Background = Brush("WindowBackground"),
            BorderBrush = Brush("SubtleBorder"),
            BorderThickness = new Thickness(1),
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = scale,
            Effect = new DropShadowEffect { BlurRadius = 28, ShadowDepth = 6, Opacity = 0.55, Color = (Color)Application.Current.FindResource("ShadowColor") },
            Child = root
        };

        window.Loaded += (_, _) =>
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var pop = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.3 };
            window.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.94, 1, TimeSpan.FromMilliseconds(260)) { EasingFunction = pop });
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.94, 1, TimeSpan.FromMilliseconds(260)) { EasingFunction = pop });
        };

        bool closeAnimationDone = false;
        window.Closing += (_, e) =>
        {
            if (closeAnimationDone)
                return;
            e.Cancel = true;
            closeAnimationDone = true;
            var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
            var duration = TimeSpan.FromMilliseconds(140);
            var fade = new DoubleAnimation(0, duration) { EasingFunction = ease };
            fade.Completed += (_, _) => window.Close();
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.96, duration) { EasingFunction = ease });
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.96, duration) { EasingFunction = ease });
            window.BeginAnimation(UIElement.OpacityProperty, fade);
        };
        window.MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) window.DragMove(); };
        window.ShowDialog();
        return result;
    }

    private static Button CreateButton(string text, bool secondary, bool isDefault, bool isCancel, Action onClick)
    {
        var button = new Button
        {
            Content = text,
            MinWidth = 96,
            Padding = new Thickness(18, 8, 18, 8),
            Margin = new Thickness(8, 0, 0, 0),
            IsDefault = isDefault,
            IsCancel = isCancel
        };
        if (secondary)
            button.Style = (Style)Application.Current.FindResource("SecondaryButtonStyle");
        button.Click += (_, _) => onClick();
        return button;
    }

    private static FrameworkElement? CreateIcon(MessageBoxImage image)
    {
        (string glyph, Color color) = image switch
        {
            MessageBoxImage.Information => ("i", (Color)Application.Current.FindResource("AccentGlowColor")),
            MessageBoxImage.Question => ("?", (Color)Application.Current.FindResource("AccentGlowColor")),
            MessageBoxImage.Warning => ("!", Color.FromRgb(0xF5, 0xB7, 0x4A)),
            MessageBoxImage.Error => ("×", Color.FromRgb(0xFF, 0x5F, 0x57)),
            _ => (string.Empty, Colors.Transparent)
        };
        if (glyph.Length == 0)
            return null;

        var circle = new Border
        {
            Width = 34,
            Height = 34,
            CornerRadius = new CornerRadius(17),
            Background = new SolidColorBrush(Color.FromArgb(0x33, color.R, color.G, color.B)),
            Margin = new Thickness(0, 0, 14, 0),
            VerticalAlignment = VerticalAlignment.Top,
            Child = new TextBlock
            {
                Text = glyph,
                FontSize = 17,
                FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(color),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        return circle;
    }

    private static Brush Brush(string key) => (Brush)Application.Current.FindResource(key);
}
