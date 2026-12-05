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

        string path = GetPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporaryPath = path + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(this, JsonOptions));
        File.Move(temporaryPath, path, overwrite: true);
    }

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
