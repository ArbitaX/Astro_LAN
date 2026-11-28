using System.IO;
using System.Windows.Media.Imaging;
using System.Globalization;
using System.Windows;
using Microsoft.Win32;

namespace AstroLan.UI;

public partial class SettingsWindow : Window
{
    internal SettingsWindow(AppSettings settings, string? networkId)
    {
        InitializeComponent();
        DarkWindowChrome.Apply(this);
        SignalingAddressBox.Text = settings.SignalingAddress;
        NicknameBox.Text = settings.Nickname;
        PeerIdBox.Text = settings.PeerId.ToString(CultureInfo.InvariantCulture);
        NetworkIdBox.Text = networkId ?? "Join or create a room to assign one.";
        AvatarPngBase64 = settings.AvatarPngBase64;
        UpdateAvatarPreview();
    }

    public string SignalingAddress => SignalingAddressBox.Text.Trim();
    public string Nickname => NicknameBox.Text.Trim();
    public string? AvatarPngBase64 { get; private set; }

    private void ClearAvatarButton_Click(object sender, RoutedEventArgs eventArgs)
    {
        AvatarPngBase64 = null;
        AvatarPreview.Source = null;
    }

    private void ChooseAvatarButton_Click(object sender, RoutedEventArgs eventArgs)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Choose your Astro LAN avatar",
            Filter = "Image files|*.png;*.jpg;*.jpeg;*.bmp|All files|*.*",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) != true)
            return;

        try
        {
            var info = new FileInfo(dialog.FileName);
            if (info.Length is 0 or > 20 * 1024 * 1024)
                throw new InvalidOperationException("Choose an image smaller than 20 MiB.");

            BitmapImage source = new();
            using (FileStream stream = info.OpenRead())
            {
                source.BeginInit();
                source.CacheOption = BitmapCacheOption.OnLoad;
                source.DecodePixelWidth = 96;
                source.DecodePixelHeight = 96;
                source.StreamSource = stream;
                source.EndInit();
            }
            source.Freeze();

            int size = Math.Min(source.PixelWidth, source.PixelHeight);
            var crop = new CroppedBitmap(source, new System.Windows.Int32Rect(
                (source.PixelWidth - size) / 2, (source.PixelHeight - size) / 2, size, size));
            crop.Freeze();
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(crop));
            using var encoded = new MemoryStream();
            encoder.Save(encoded);
            if (encoded.Length is 0 or > 65_536)
                throw new InvalidOperationException("The resized avatar must be no larger than 64 KiB.");
            AvatarPngBase64 = Convert.ToBase64String(encoded.GetBuffer(), 0, checked((int)encoded.Length));
            UpdateAvatarPreview();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException or ArgumentException or FormatException or System.Runtime.InteropServices.COMException)
        {
            MessageBox.Show(this, exception.Message, "Astro LAN avatar", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void SaveButton_Click(object sender, RoutedEventArgs eventArgs)
    {
        if (!AppSettings.IsValidSignalingAddress(SignalingAddress))
        {
            MessageBox.Show(this, "Enter a valid ws:// or wss:// signaling address.", "Astro LAN settings",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!AppSettings.IsValidNickname(Nickname))
        {
            MessageBox.Show(this, "Nickname must contain 1-24 characters and cannot contain control characters.",
                "Astro LAN settings", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        DialogResult = true;
    }

    private void UpdateAvatarPreview()
    {
        if (string.IsNullOrWhiteSpace(AvatarPngBase64))
        {
            AvatarPreview.Source = null;
            return;
        }

        byte[] bytes = Convert.FromBase64String(AvatarPngBase64);
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            AvatarPreview.Source = image;
        }
        finally
        {
            Array.Clear(bytes);
        }
    }
}
