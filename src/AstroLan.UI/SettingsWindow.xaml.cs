using System.IO;
using System.Windows.Media.Imaging;
using System.Globalization;
using System.Windows;
using Microsoft.Win32;

namespace AstroLan.UI;

public partial class SettingsWindow : Window
{
    private readonly string? _networkId;

    internal SettingsWindow(AppSettings settings, string? networkId)
    {
        InitializeComponent();
        DarkWindowChrome.Apply(this);
        _networkId = networkId;
        SignalingAddressBox.Text = settings.SignalingAddress;
        TrustRoomMembersCheckBox.IsChecked = settings.TrustNewRoomMembers;
        UseInviteCodesCheckBox.IsChecked = settings.UseInviteCodes;
        UpdateServerFieldsState();
        NicknameBox.Text = settings.Nickname;
        PeerIdBox.Text = settings.PeerId.ToString(CultureInfo.InvariantCulture);
        LanguageBox.SelectedValue = Localization.Normalize(settings.Language);
        ThemeBox.SelectedValue = ThemeManager.Normalize(settings.Theme);
        ApplyLocalization(SelectedLanguage);
        AvatarPngBase64 = settings.AvatarPngBase64;
        UpdateAvatarPreview();
    }

    public string SignalingAddress => SignalingAddressBox.Text.Trim();
    public string Nickname => NicknameBox.Text.Trim();
    public string SelectedLanguage => Localization.Normalize(LanguageBox.SelectedValue as string);
    public string SelectedTheme => ThemeManager.Normalize(ThemeBox.SelectedValue as string);

    // Live preview; MainWindow re-applies the saved theme if the dialog is cancelled.
    private void ThemeBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs eventArgs)
    {
        if (IsInitialized && ThemeBox.SelectedValue is string theme)
            ThemeManager.Apply(theme);
    }
    public string? AvatarPngBase64 { get; private set; }
    public bool TrustNewRoomMembers => TrustRoomMembersCheckBox.IsChecked == true;
    public bool UseInviteCodes => UseInviteCodesCheckBox.IsChecked == true;

    private void UseInviteCodesCheckBox_Changed(object sender, RoutedEventArgs eventArgs) => UpdateServerFieldsState();

    private void UpdateServerFieldsState()
    {
        bool serverUsed = UseInviteCodesCheckBox.IsChecked != true;
        SignalingAddressBox.IsEnabled = serverUsed;
        TrustRoomMembersCheckBox.IsEnabled = serverUsed;
    }

    private void LanguageBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs eventArgs)
    {
        if (IsInitialized && LanguageBox.SelectedValue is string language)
            ApplyLocalization(language);
    }

    private void CloseWindowButton_Click(object sender, RoutedEventArgs eventArgs) => Close();

    private void ApplyLocalization(string language)
    {
        string L(string key) => Localization.Get(key, language);
        Title = L("WindowTitle");
        SettingsTitleText.Text = L("Settings");
        SettingsDescriptionText.Text = L("SettingsDescription");
        LanguageLabel.Text = L("Language");
        ((System.Windows.Controls.ComboBoxItem)LanguageBox.Items[0]).Content = L("English");
        ((System.Windows.Controls.ComboBoxItem)LanguageBox.Items[1]).Content = L("Ukrainian");
        ThemeLabel.Text = L("Theme");
        ((System.Windows.Controls.ComboBoxItem)ThemeBox.Items[0]).Content = L("ThemeDark");
        ((System.Windows.Controls.ComboBoxItem)ThemeBox.Items[1]).Content = L("ThemeLight");
        NicknameLabel.Text = L("NicknameLabel");
        AvatarLabel.Text = L("AvatarLabel");
        ChooseImageButton.Content = L("ChooseImage");
        DefaultAvatarButton.Content = L("Default");
        AvatarHintText.Text = L("AvatarHint");
        SignalingServerLabel.Text = L("SignalingServer");
        SignalingHintText.Text = L("SignalingHint");
        TrustRoomMembersCheckBox.Content = L("TrustRoomMembers");
        UseInviteCodesCheckBox.Content = L("UseInviteCodes");
        UseInviteCodesHintText.Text = L("UseInviteCodesHint");
        PeerIdLabel.Text = L("PeerId");
        AssignedNetworkLabel.Text = L("AssignedNetwork");
        NetworkIdBox.Text = _networkId ?? L("JoinOrCreateHint");
        CancelButton.Content = L("Cancel");
        SaveButton.Content = L("Save");
        CloseWindowButton.ToolTip = L("Close");
    }

    private void ClearAvatarButton_Click(object sender, RoutedEventArgs eventArgs)
    {
        AvatarPngBase64 = null;
        AvatarPreview.Source = null;
    }

    private void ChooseAvatarButton_Click(object sender, RoutedEventArgs eventArgs)
    {
        var dialog = new OpenFileDialog
        {
            Title = Localization.Get("ChooseAvatarTitle", SelectedLanguage),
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
            DarkMessageBox.Show(this, exception.Message, "Astro LAN avatar", MessageBoxButton.OK, MessageBoxImage.Warning, language: SelectedLanguage);
        }
    }

    private void SaveButton_Click(object sender, RoutedEventArgs eventArgs)
    {
        if (!UseInviteCodes && !AppSettings.IsValidSignalingAddress(SignalingAddress))
        {
            DarkMessageBox.Show(this, Localization.Get("InvalidSignal", SelectedLanguage), Localization.Get("WindowTitle", SelectedLanguage),
                MessageBoxButton.OK, MessageBoxImage.Warning, language: SelectedLanguage);
            return;
        }

        if (!AppSettings.IsValidNickname(Nickname))
        {
            DarkMessageBox.Show(this, Localization.Get("InvalidNickname", SelectedLanguage), Localization.Get("WindowTitle", SelectedLanguage),
                MessageBoxButton.OK, MessageBoxImage.Warning, language: SelectedLanguage);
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
