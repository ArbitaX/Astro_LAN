using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Fonts;

namespace AstroLan.App;

/// <summary>Makes the embedded Comfortaa font the default for every control (Linux and Android).</summary>
public static class FontSetup
{
    private const string CollectionKey = "fonts:Comfortaa";
    public const string FamilyName = CollectionKey + "#Comfortaa";

    public static AppBuilder WithComfortaaFont(this AppBuilder builder) =>
        builder
            .ConfigureFonts(fontManager => fontManager.AddFontCollection(new EmbeddedFontCollection(
                new Uri(CollectionKey, UriKind.Absolute),
                new Uri("avares://AstroLan.App/Assets/Fonts", UriKind.Absolute))))
            // Glyphs Comfortaa lacks (✦ ➤ ● ⚙) fall back to the system's fonts automatically.
            .With(new FontManagerOptions { DefaultFamilyName = FamilyName });
}
