using System.Globalization;
using AstroLan.UI;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;

namespace AstroLan.App;

public partial class SettingsView : UserControl
{
    private readonly TaskCompletionSource<bool> _completion = new();
    private readonly Panel _dialogLayer;
    private string? _avatarPngBase64;

    internal SettingsView(AppSettings settings, string? networkId, Panel dialogLayer)
    {
        _dialogLayer = dialogLayer;
        InitializeComponent();
        SelectByTag(LanguageBox, Localization.Normalize(settings.Language));
        SelectByTag(ThemeBox, ThemeManager.Normalize(settings.Theme));
        NicknameBox.Text = settings.Nickname;
        SignalingAddressBox.Text = settings.SignalingAddress;
        UseInviteCodesCheckBox.IsChecked = settings.UseInviteCodes;
        TrustRoomMembersCheckBox.IsChecked = settings.TrustNewRoomMembers;
        PeerIdBox.Text = settings.PeerId.ToString(CultureInfo.InvariantCulture);
        NetworkIdBox.Text = networkId ?? string.Empty;
        _avatarPngBase64 = settings.AvatarPngBase64;
        UpdateAvatarPreview();
        UpdateServerFields();
        ApplyLocalization();
    }

    /// <summary>True when the user saved, false when cancelled.</summary>
    public Task<bool> Completion => _completion.Task;

    private string SelectedLanguage => Localization.Normalize(SelectedTag(LanguageBox));
    private string SelectedTheme => ThemeManager.Normalize(SelectedTag(ThemeBox));
    private string L(string key) => Localization.Get(key, SelectedLanguage);

    internal void ApplyTo(AppSettings settings)
    {
        settings.Language = SelectedLanguage;
        settings.Theme = SelectedTheme;
        settings.Nickname = (NicknameBox.Text ?? string.Empty).Trim();
        settings.SignalingAddress = (SignalingAddressBox.Text ?? string.Empty).Trim();
        settings.UseInviteCodes = UseInviteCodesCheckBox.IsChecked == true;
        settings.TrustNewRoomMembers = TrustRoomMembersCheckBox.IsChecked == true;
        settings.AvatarPngBase64 = _avatarPngBase64;
    }

    private void ApplyLocalization()
    {
        SettingsTitleText.Text = L("Settings");
        SettingsDescriptionText.Text = L("SettingsDescription");
        LanguageLabel.Text = L("Language");
        ThemeLabel.Text = L("Theme");
        ((ComboBoxItem)ThemeBox.Items[0]!).Content = L("ThemeDark");
        ((ComboBoxItem)ThemeBox.Items[1]!).Content = L("ThemeLight");
        NicknameLabel.Text = L("NicknameLabel");
        AvatarLabel.Text = L("AvatarLabel");
        ChooseAvatarButton.Content = L("ChooseImage");
        DefaultAvatarButton.Content = L("Default");
        AvatarHintText.Text = L("AvatarHint");
        UseInviteCodesCheckBox.Content = L("UseInviteCodes");
        UseInviteCodesHintText.Text = L("UseInviteCodesHint");
        SignalingServerLabel.Text = L("SignalingServer");
        SignalingHintText.Text = L("SignalingHint");
        TrustRoomMembersCheckBox.Content = L("TrustRoomMembers");
        PeerIdLabel.Text = L("PeerId");
        NetworkIdLabel.Text = L("AssignedNetwork");
        NetworkIdBox.PlaceholderText = L("JoinOrCreateHint");
        CancelButton.Content = L("Cancel");
        SaveButton.Content = L("Save");
    }

    private void LanguageBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (IsInitialized)
            ApplyLocalization();
    }

    // Live preview; MainView re-applies the saved theme if the dialog is cancelled.
    private void ThemeBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (IsInitialized)
            ThemeManager.Apply(SelectedTheme);
    }

    private void UseInviteCodesCheckBox_Changed(object? sender, RoutedEventArgs e) => UpdateServerFields();

    private void UpdateServerFields()
    {
        bool serverUsed = UseInviteCodesCheckBox.IsChecked != true;
        SignalingAddressBox.IsEnabled = serverUsed;
        TrustRoomMembersCheckBox.IsEnabled = serverUsed;
    }

    private async void ChooseAvatarButton_Click(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage)
            return;
        IReadOnlyList<IStorageFile> files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = L("ChooseAvatarTitle"),
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("Images") { Patterns = ["*.png", "*.jpg", "*.jpeg"] }]
        });
        if (files.Count == 0)
            return;
        try
        {
            await using Stream input = await files[0].OpenReadAsync();
            using var original = new Bitmap(input);
            // Square 128x128 PNG keeps the avatar well under the 64 KiB limit shared with the Windows app.
            using RenderTargetBitmap square = CropToSquare(original, 128);
            using var output = new MemoryStream();
            square.Save(output, new PngBitmapEncoderOptions());
            if (output.Length > 65_536)
                throw new InvalidOperationException("The avatar is too large after resizing.");
            _avatarPngBase64 = Convert.ToBase64String(output.ToArray());
            UpdateAvatarPreview();
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            await MessageOverlay.ShowAsync(_dialogLayer, "Astro LAN", exception.Message);
        }
    }

    private static RenderTargetBitmap CropToSquare(Bitmap source, int size)
    {
        double side = Math.Min(source.Size.Width, source.Size.Height);
        var sourceRect = new Rect((source.Size.Width - side) / 2, (source.Size.Height - side) / 2, side, side);
        var target = new RenderTargetBitmap(new PixelSize(size, size));
        using (var context = target.CreateDrawingContext())
            context.DrawImage(source, sourceRect, new Rect(0, 0, size, size));
        return target;
    }

    private void DefaultAvatarButton_Click(object? sender, RoutedEventArgs e)
    {
        _avatarPngBase64 = null;
        UpdateAvatarPreview();
    }

    private void UpdateAvatarPreview()
    {
        string nickname = NicknameBox.Text ?? string.Empty;
        AvatarInitial.Text = nickname.Length > 0 ? nickname[..1].ToUpperInvariant() : "?";
        if (string.IsNullOrEmpty(_avatarPngBase64))
        {
            AvatarPreview.Source = null;
            return;
        }
        try
        {
            using var stream = new MemoryStream(Convert.FromBase64String(_avatarPngBase64));
            AvatarPreview.Source = new Bitmap(stream);
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException or NotSupportedException)
        {
            AvatarPreview.Source = null;
        }
    }

    private async void SaveButton_Click(object? sender, RoutedEventArgs e)
    {
        if (UseInviteCodesCheckBox.IsChecked != true && !AppSettings.IsValidSignalingAddress(SignalingAddressBox.Text))
        {
            await MessageOverlay.ShowAsync(_dialogLayer, L("WindowTitle"), L("InvalidSignal"));
            return;
        }
        if (!AppSettings.IsValidNickname((NicknameBox.Text ?? string.Empty).Trim()))
        {
            await MessageOverlay.ShowAsync(_dialogLayer, L("WindowTitle"), L("InvalidNickname"));
            return;
        }
        _completion.TrySetResult(true);
    }

    private void CancelButton_Click(object? sender, RoutedEventArgs e) => _completion.TrySetResult(false);

    private static void SelectByTag(ComboBox box, string tag) =>
        box.SelectedItem = box.Items.OfType<ComboBoxItem>().FirstOrDefault(item => (item.Tag as string) == tag);

    private static string? SelectedTag(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag as string;
}
