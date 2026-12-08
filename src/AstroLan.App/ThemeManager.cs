using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;

// Same namespace and API as the Windows ThemeManager, so the shared AppSettings.cs compiles here too.
namespace AstroLan.UI;

/// <summary>Applies the dark or light palette (the same colours as the Windows app's Themes/*.xaml).</summary>
internal static class ThemeManager
{
    public const string Dark = "dark";
    public const string Light = "light";

    public static string Current { get; private set; } = Dark;

    public static string Normalize(string? theme) => theme == Light ? Light : Dark;

    private static readonly Dictionary<string, string> DarkPalette = new()
    {
        ["WindowBackground"] = "#0B1020", ["PanelBackground"] = "#121A2B", ["InputBackground"] = "#0C1424",
        ["InsetBackground"] = "#0D1524", ["LogBackground"] = "#0A101D", ["PrimaryText"] = "#EEF3FF",
        ["MutedText"] = "#91A0BA", ["PlaceholderText"] = "#596985", ["Accent"] = "#6D8DFF", ["AccentHover"] = "#829BFF",
        ["AccentText"] = "#FFFFFF", ["AccentSoftText"] = "#AFC1FF", ["SubtleBorder"] = "#26344D", ["PopupBorder"] = "#34435F",
        ["ItemHighlight"] = "#263B70", ["SecondaryButtonBackground"] = "#273650", ["SecondaryButtonHover"] = "#30416A",
        ["SecondaryButtonText"] = "#EEF3FF", ["StatusPillBackground"] = "#17283A", ["StatusDotIdle"] = "#77839A",
        ["StatusDotOnline"] = "#45D291", ["RingTrack"] = "#29385A", ["PowerDisabledFill"] = "#2B385C",
        ["AvatarBackground"] = "#253A72", ["AvatarBorder"] = "#354873", ["IconBadgeBackground"] = "#1A2741",
        ["BadgeBackground"] = "#202C43", ["OwnBubbleBackground"] = "#253A72", ["ErrorText"] = "#FF8A80"
    };

    private static readonly Dictionary<string, string> LightPalette = new()
    {
        ["WindowBackground"] = "#EEF1F8", ["PanelBackground"] = "#FFFFFF", ["InputBackground"] = "#F5F7FC",
        ["InsetBackground"] = "#F2F5FB", ["LogBackground"] = "#F7F8FC", ["PrimaryText"] = "#151C2E",
        ["MutedText"] = "#5B6882", ["PlaceholderText"] = "#8C96AB", ["Accent"] = "#4F6EF7", ["AccentHover"] = "#6683F8",
        ["AccentText"] = "#FFFFFF", ["AccentSoftText"] = "#3550C9", ["SubtleBorder"] = "#D3DAE8", ["PopupBorder"] = "#C7D0E2",
        ["ItemHighlight"] = "#DFE6FF", ["SecondaryButtonBackground"] = "#E3E8F2", ["SecondaryButtonHover"] = "#D6DDEB",
        ["SecondaryButtonText"] = "#1E2840", ["StatusPillBackground"] = "#E5EAF4", ["StatusDotIdle"] = "#98A3BA",
        ["StatusDotOnline"] = "#22A86B", ["RingTrack"] = "#DCE2EF", ["PowerDisabledFill"] = "#B9C3DA",
        ["AvatarBackground"] = "#D9E1FF", ["AvatarBorder"] = "#C2CEF4", ["IconBadgeBackground"] = "#E3E9FF",
        ["BadgeBackground"] = "#E8EDF8", ["OwnBubbleBackground"] = "#DCE4FF", ["ErrorText"] = "#C62828"
    };

    public static void Apply(string? theme)
    {
        theme = Normalize(theme);
        Application app = Application.Current ?? throw new InvalidOperationException("Avalonia is not running.");
        app.RequestedThemeVariant = theme == Light ? ThemeVariant.Light : ThemeVariant.Dark;

        Dictionary<string, string> palette = theme == Light ? LightPalette : DarkPalette;
        foreach ((string key, string value) in palette)
            app.Resources[key] = new SolidColorBrush(Color.Parse(value));
        app.Resources["DialogBackground"] = app.Resources["PanelBackground"];

        // Feed the palette into Fluent's own keys so stock controls (text boxes, combo boxes, check boxes) match.
        Color accent = Color.Parse(palette["Accent"]);
        app.Resources["SystemAccentColor"] = accent;
        app.Resources["SystemAccentColorLight1"] = accent;
        app.Resources["SystemAccentColorDark1"] = accent;
        foreach (string state in new[] { "", "PointerOver", "Focused", "Disabled" })
        {
            app.Resources["TextControlBackground" + state] = app.Resources["InputBackground"];
            app.Resources["TextControlForeground" + state] = app.Resources["PrimaryText"];
        }
        app.Resources["TextControlBorderBrush"] = app.Resources["SubtleBorder"];
        app.Resources["TextControlBorderBrushPointerOver"] = app.Resources["PopupBorder"];
        app.Resources["TextControlBorderBrushFocused"] = app.Resources["Accent"];
        app.Resources["TextControlPlaceholderForeground"] = app.Resources["PlaceholderText"];
        app.Resources["TextControlPlaceholderForegroundPointerOver"] = app.Resources["PlaceholderText"];
        app.Resources["TextControlPlaceholderForegroundFocused"] = app.Resources["PlaceholderText"];
        app.Resources["ComboBoxBackground"] = app.Resources["InputBackground"];
        app.Resources["ComboBoxBackgroundPointerOver"] = app.Resources["InputBackground"];
        app.Resources["ComboBoxBorderBrush"] = app.Resources["SubtleBorder"];
        app.Resources["ComboBoxBorderBrushPointerOver"] = app.Resources["PopupBorder"];
        app.Resources["ComboBoxDropDownBackground"] = app.Resources["PanelBackground"];
        app.Resources["ComboBoxDropDownBorderBrush"] = app.Resources["PopupBorder"];
        // Expander header/content use the card behind them instead of Fluent's grey panels.
        foreach (string key in new[]
                 {
                     "ExpanderHeaderBackground", "ExpanderHeaderBackgroundPointerOver", "ExpanderHeaderBackgroundPressed",
                     "ExpanderHeaderBorderBrush", "ExpanderHeaderBorderBrushPointerOver", "ExpanderHeaderBorderBrushPressed",
                     "ExpanderContentBackground", "ExpanderContentBorderBrush"
                 })
            app.Resources[key] = Brushes.Transparent;
        app.Resources["ExpanderHeaderForeground"] = app.Resources["PrimaryText"];
        app.Resources["ExpanderHeaderForegroundPointerOver"] = app.Resources["PrimaryText"];
        app.Resources["ExpanderChevronForeground"] = app.Resources["AccentSoftText"];
        Current = theme;
    }

    /// <summary>The theme with the user's own colours and wallpaper settings on top.</summary>
    /// <param name="hasWallpaper">Whether a wallpaper is shown; by default, whether the saved one exists.</param>
    public static void Apply(AppSettings settings, bool? hasWallpaper = null)
    {
        Apply(settings.Theme);
        Application app = Application.Current!;
        bool light = Current == Light;

        if (ParseColor(settings.BackgroundColor) is { } background)
            Set(app, "WindowBackground", background);
        if (ParseColor(settings.PanelColor) is { } panel)
            Set(app, "PanelBackground", panel);
        if (ParseColor(settings.AccentColor) is { } accent)
        {
            Color window = BrushColor(app, "WindowBackground");
            Set(app, "Accent", accent);
            Set(app, "AccentHover", Mix(accent, Colors.White, 0.15));
            Set(app, "AccentText", Luminance(accent) > 0.6 ? Color.Parse("#151C2E") : Colors.White);
            Set(app, "AccentSoftText", light ? Mix(accent, Colors.Black, 0.3) : Mix(accent, Colors.White, 0.45));
            Set(app, "OwnBubbleBackground", Mix(window, accent, light ? 0.18 : 0.35));
            Set(app, "AvatarBackground", Mix(window, accent, light ? 0.2 : 0.35));
            Set(app, "ItemHighlight", Mix(window, accent, 0.3));
            app.Resources["SystemAccentColor"] = accent;
            app.Resources["SystemAccentColorLight1"] = accent;
            app.Resources["SystemAccentColorDark1"] = accent;
            app.Resources["TextControlBorderBrushFocused"] = app.Resources["Accent"];
        }
        // Dialogs and drop-downs stay opaque; only the cards let the wallpaper show through.
        app.Resources["DialogBackground"] = app.Resources["PanelBackground"];
        app.Resources["ComboBoxDropDownBackground"] = app.Resources["PanelBackground"];
        if (hasWallpaper ?? (settings.WallpaperPath is { } wallpaper && File.Exists(wallpaper)))
        {
            Color card = BrushColor(app, "PanelBackground");
            Set(app, "PanelBackground", new Color((byte)Math.Round(255 * settings.PanelOpacity / 100.0), card.R, card.G, card.B));
        }
    }

    public static Color? ParseColor(string? value) =>
        AppSettings.IsValidColor(value) && Color.TryParse(value, out Color color) ? color : null;

    private static void Set(Application app, string key, Color color) => app.Resources[key] = new SolidColorBrush(color);

    private static Color BrushColor(Application app, string key) =>
        app.Resources[key] is SolidColorBrush brush ? brush.Color : Colors.Black;

    private static Color Mix(Color from, Color to, double amount) => Color.FromRgb(
        (byte)Math.Round(from.R + (to.R - from.R) * amount),
        (byte)Math.Round(from.G + (to.G - from.G) * amount),
        (byte)Math.Round(from.B + (to.B - from.B) * amount));

    private static double Luminance(Color color) => (0.2126 * color.R + 0.7152 * color.G + 0.0722 * color.B) / 255;
}
