using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace AstroLan.UI;

internal sealed class AppSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly byte[] PngSignature = [137, 80, 78, 71, 13, 10, 26, 10];

    public string SignalingAddress { get; set; } = "ws://localhost:5080/signal";
    public ulong PeerId { get; set; }
    public string Nickname { get; set; } = "Player";
    public string Language { get; set; } = "en";
    public string Theme { get; set; } = ThemeManager.Dark;
    public string? AvatarPngBase64 { get; set; }
    public bool TrustNewRoomMembers { get; set; } = true;
    public bool UseInviteCodes { get; set; }
    public bool AutoVirtualAddresses { get; set; } = true;

    // Appearance (Linux and Android app). Null colours use the theme's own; the wallpaper is a file beside the settings.
    public string? AccentColor { get; set; }
    public string? BackgroundColor { get; set; }
    public string? PanelColor { get; set; }
    public string? WallpaperFile { get; set; }
    /// <summary>How much the wallpaper is darkened, 0-80 %.</summary>
    public int WallpaperDim { get; set; } = 35;
    /// <summary>Card opacity over a wallpaper, 40-100 %.</summary>
    public int PanelOpacity { get; set; } = 85;

    /// <summary>The folder of settings.json, where the avatar and wallpaper files are kept too.</summary>
    public static string SettingsDirectory => Path.GetDirectoryName(GetPath())!;

    /// <summary>Full path of the wallpaper, or null when there is none.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? WallpaperPath =>
        string.IsNullOrEmpty(WallpaperFile) ? null : Path.Combine(SettingsDirectory, Path.GetFileName(WallpaperFile));

    public static bool IsValidColor(string? value) =>
        value is { Length: 7 } && value[0] == '#' && value.Skip(1).All(Uri.IsHexDigit);

    public static AppSettings Load()
    {
        string path = GetPath();
        try
        {
            if (File.Exists(path))
            {
                AppSettings? settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), JsonOptions);
                if (settings is not null && IsValidSignalingAddress(settings.SignalingAddress) && settings.PeerId != 0)
                {
                    if (!IsValidNickname(settings.Nickname))
                        settings.Nickname = "Player";
                    settings.Language = Localization.Normalize(settings.Language);
                    settings.Theme = ThemeManager.Normalize(settings.Theme);
                    settings.NormalizeAppearance();
                    return settings;
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            // Invalid or inaccessible settings are replaced with safe local defaults.
        }

        var defaults = new AppSettings { PeerId = CreatePeerId() };
        defaults.Save();
        return defaults;
    }

    public void Save()
    {
        if (!IsValidSignalingAddress(SignalingAddress))
            throw new InvalidOperationException("Signaling address must use ws:// or wss://.");
        if (PeerId == 0)
            throw new InvalidOperationException("Peer ID cannot be zero.");
        if (!IsValidNickname(Nickname))
            throw new InvalidOperationException("Nickname must contain 1-24 characters and cannot contain control characters.");
        Language = Localization.Normalize(Language);
        Theme = ThemeManager.Normalize(Theme);
        NormalizeAppearance();

        string path = GetPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporaryPath = path + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(this, JsonOptions));
        File.Move(temporaryPath, path, overwrite: true);
    }

    private void NormalizeAppearance()
    {
        AccentColor = IsValidColor(AccentColor) ? AccentColor : null;
        BackgroundColor = IsValidColor(BackgroundColor) ? BackgroundColor : null;
        PanelColor = IsValidColor(PanelColor) ? PanelColor : null;
        WallpaperFile = string.IsNullOrWhiteSpace(WallpaperFile) ? null : Path.GetFileName(WallpaperFile);
        WallpaperDim = Math.Clamp(WallpaperDim, 0, 80);
        PanelOpacity = Math.Clamp(PanelOpacity, 40, 100);
    }

    /// <summary>A copy for previewing changes before they are saved.</summary>
    public AppSettings Clone() => (AppSettings)MemberwiseClone();

    public static string? WriteAvatarFile(string? encodedAvatar)
    {
        if (string.IsNullOrWhiteSpace(encodedAvatar))
            return null;
        byte[] bytes = Convert.FromBase64String(encodedAvatar);
        try
        {
            if (bytes.Length is 0 or > 65_536 || !bytes.AsSpan().StartsWith(PngSignature))
                throw new InvalidOperationException("Saved avatar must be a PNG image no larger than 64 KiB.");
            string path = Path.Combine(Path.GetDirectoryName(GetPath())!, "avatar.png");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
            return path;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    public static bool IsValidSignalingAddress(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) && uri.Scheme is "ws" or "wss" &&
        !string.IsNullOrWhiteSpace(uri.Host);

    public static bool IsValidNickname(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 24 && !value.Any(char.IsControl);

    private static ulong CreatePeerId()
    {
        Span<byte> bytes = stackalloc byte[sizeof(ulong)];
        RandomNumberGenerator.Fill(bytes);
        ulong peerId = BinaryPrimitives.ReadUInt64LittleEndian(bytes);
        CryptographicOperations.ZeroMemory(bytes);
        return peerId == 0 ? 1 : peerId;
    }

    private static string GetPath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AstroLan", "settings.json");
}
