using AstroLan.UI;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace AstroLan.App;

/// <summary>
/// Picks a colour for the appearance settings: ready-made swatches, "as in the theme" (no own colour) and a box for
/// any #RRGGBB value. Fits a phone screen (the swatches wrap).
/// </summary>
internal sealed class ColorChoice : StackPanel
{
    private readonly TextBox _hexBox;
    private readonly List<(Button Button, string? Value)> _swatches = [];
    private bool _updating;

    public ColorChoice(string label, IEnumerable<string> presets, string? value, string themeDefaultText)
    {
        Spacing = 6;
        Children.Add(new TextBlock { Text = label, Classes = { "muted" }, Margin = new Thickness(0, 8, 0, 0) });

        var swatches = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 8 };
        swatches.Children.Add(CreateSwatch(null, themeDefaultText));
        foreach (string preset in presets)
            swatches.Children.Add(CreateSwatch(preset, preset));
        Children.Add(swatches);

        _hexBox = new TextBox { PlaceholderText = "#RRGGBB", MaxLength = 7, Width = 130, HorizontalAlignment = HorizontalAlignment.Left };
        _hexBox.TextChanged += (_, _) =>
        {
            if (_updating)
                return;
            string text = (_hexBox.Text ?? string.Empty).Trim();
            if (text.Length == 0)
                SetValue(null, updateBox: false);
            else if (AppSettings.IsValidColor(text))
                SetValue(text.ToUpperInvariant(), updateBox: false);
        };
        Children.Add(_hexBox);
        SetValue(AppSettings.IsValidColor(value) ? value : null, updateBox: true);
    }

    /// <summary>The chosen #RRGGBB colour, or null for the theme's own.</summary>
    public string? Value { get; private set; }

    public event Action? ValueChanged;

    public void Reset() => SetValue(null, updateBox: true);

    private Button CreateSwatch(string? value, string tip)
    {
        var button = new Button
        {
            Width = 34,
            Height = 34,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(17),
            BorderThickness = new Thickness(2),
            Background = Brushes.Transparent,
            // The colour is a circle inside the button, so the hover style (which repaints the button) keeps it visible.
            Content = value is null
                ? new TextBlock { Text = "A", FontWeight = FontWeight.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
                : new Border { Width = 26, Height = 26, CornerRadius = new CornerRadius(13), Background = new SolidColorBrush(Color.Parse(value)) }
        };
        ToolTip.SetTip(button, tip);
        button.Click += (_, _) => SetValue(value, updateBox: true);
        _swatches.Add((button, value));
        return button;
    }

    private static IBrush Resource(string key, IBrush fallback) =>
        Application.Current?.Resources.TryGetResource(key, null, out object? brush) == true && brush is IBrush found ? found : fallback;

    private void SetValue(string? value, bool updateBox)
    {
        Value = value;
        foreach ((Button button, string? swatch) in _swatches)
            button.BorderBrush = string.Equals(swatch, value, StringComparison.OrdinalIgnoreCase)
                ? Resource("PrimaryText", Brushes.White)
                : Resource("SubtleBorder", Brushes.Gray);
        if (updateBox)
        {
            _updating = true;
            _hexBox.Text = value ?? string.Empty;
            _updating = false;
        }
        ValueChanged?.Invoke();
    }
}
