using Avalonia.Platform;

namespace AstroLan.Linux.UI;

/// <summary>
/// GNOME and KDE show a window's icon in the dock only through a .desktop file whose StartupWMClass matches the
/// window ("astrolan"). install.sh and the .deb install one; a copy that was not installed (a build run from the
/// IDE, an unpacked tarball) has none and shows a generic icon. Such a copy registers a hidden per-user entry
/// for itself, and removes it again once a real installation is present.
/// </summary>
internal static class DesktopIntegration
{
    private const string InstalledEntry = "astrolan.desktop";
    private const string FallbackEntry = "astrolan-local.desktop";

    public static void EnsureRegistered()
    {
        if (!OperatingSystem.IsLinux() || Environment.ProcessPath is not { } executable)
            return;
        try
        {
            string userData = Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } dataHome
                ? dataHome
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
            string fallbackPath = Path.Combine(userData, "applications", FallbackEntry);
            if (IsInstalled(userData))
            {
                File.Delete(fallbackPath);
                return;
            }

            string iconPath = Path.Combine(userData, "icons", "hicolor", "512x512", "apps", "astrolan.png");
            if (!File.Exists(iconPath))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(iconPath)!);
                using Stream icon = AssetLoader.Open(new Uri("avares://AstroLan.App/Assets/astro-symbol.png"));
                using FileStream file = File.Create(iconPath);
                icon.CopyTo(file);
            }

            string entry = $"""
                [Desktop Entry]
                Type=Application
                Name=Astro LAN
                Comment=Not installed copy: {executable}
                Exec="{executable}"
                Icon=astrolan
                Terminal=false
                NoDisplay=true
                StartupWMClass=astrolan

                """;
            if (!File.Exists(fallbackPath) || File.ReadAllText(fallbackPath) != entry)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(fallbackPath)!);
                File.WriteAllText(fallbackPath, entry);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Only the dock icon depends on this.
        }
    }

    private static bool IsInstalled(string userData)
    {
        string dataDirs = Environment.GetEnvironmentVariable("XDG_DATA_DIRS") is { Length: > 0 } dirs ? dirs : "/usr/local/share:/usr/share";
        return new[] { userData }.Concat(dataDirs.Split(':', StringSplitOptions.RemoveEmptyEntries))
            .Any(directory => File.Exists(Path.Combine(directory, "applications", InstalledEntry)));
    }
}
