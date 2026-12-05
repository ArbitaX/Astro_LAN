using System.Collections.ObjectModel;
using System.Windows;

namespace AstroLan.UI;

/// <summary>Switches the colour dictionary (Themes/Dark.xaml or Themes/Light.xaml) used through DynamicResource.</summary>
internal static class ThemeManager
{
    public const string Dark = "dark";
    public const string Light = "light";

    public static string Current { get; private set; } = Dark;

    public static bool IsDark => Current == Dark;

    public static string Normalize(string? theme) => theme == Light ? Light : Dark;

    public static void Apply(string? theme)
    {
        theme = Normalize(theme);
        Collection<ResourceDictionary> dictionaries = Application.Current.Resources.MergedDictionaries;
        var replacement = new ResourceDictionary { Source = new Uri($"Themes/{(theme == Light ? "Light" : "Dark")}.xaml", UriKind.Relative) };
        int index = -1;
        for (int i = 0; i < dictionaries.Count; i++)
        {
            if (dictionaries[i].Source?.OriginalString.StartsWith("Themes/", StringComparison.OrdinalIgnoreCase) == true)
            {
                index = i;
                break;
            }
        }
        if (index >= 0)
            dictionaries[index] = replacement;
        else
            dictionaries.Insert(0, replacement);

        Current = theme;
        foreach (Window window in Application.Current.Windows)
            DarkWindowChrome.Refresh(window);
    }
}
