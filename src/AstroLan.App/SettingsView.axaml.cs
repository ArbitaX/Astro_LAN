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
    private readonly AppSettings _original;
    private readonly Action<AppSettings, Bitmap?> _preview;
    private string? _avatarPngBase64;
    // Wallpaper: a newly chosen image (saved only on Save), or removal of the current one.
    private Bitmap? _newWallpaper;
    private bool _wallpaperRemoved;
    private ColorChoice? _accentChoice;
    private ColorChoice? _backgroundChoice;
    private ColorChoice? _panelChoice;

    private static readonly string[] AccentPresets = ["#6D8DFF", "#9B6DFF", "#FF6DB0", "#FF6B6B", "#FF9F43", "#FECA57", "#2ED573", "#1ABC9C", "#48DBFB"];
    private static readonly string[] BackgroundPresets = ["#0B1020", "#000000", "#121212", "#1A1025", "#0F1A14", "#1E1E2E", "#F5F5F7", "#FFFFFF"];
    private static readonly string[] PanelPresets = ["#121A2B", "#1C1C1E", "#222831", "#2A1F3D", "#16251D", "#F0F0F5", "#FFFFFF"];

    /// <param name="preview">Shows the appearance while it is edited (settings copy, newly chosen wallpaper or null).</param>
    internal SettingsView(AppSettings settings, string? networkId, Panel dialogLayer, Action<AppSettings, Bitmap?> preview)
    {
        _dialogLayer = dialogLayer;
        _original = settings;
        _preview = preview;
        InitializeComponent();
        WallpaperDimSlider.Value = settings.WallpaperDim;
        PanelOpacitySlider.Value = settings.PanelOpacity;
        WallpaperDimSlider.ValueChanged += (_, _) => { UpdateSliderLabels(); Preview(); };
        PanelOpacitySlider.ValueChanged += (_, _) => { UpdateSliderLabels(); Preview(); };
        if (settings.WallpaperPath is { } wallpaper && File.Exists(wallpaper))
            WallpaperPreview.Source = LoadBitmap(wallpaper);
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
        BuildColorChoices(settings.AccentColor, settings.BackgroundColor, settings.PanelColor);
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
        ApplyAppearanceTo(settings);
        SaveWallpaperFile(settings);
    }

    // ----- Appearance --------------------------------------------------------------------------------

    private void ApplyAppearanceTo(AppSettings settings)
    {
        settings.AccentColor = _accentChoice?.Value;
        settings.BackgroundColor = _backgroundChoice?.Value;
        settings.PanelColor = _panelChoice?.Value;
        settings.WallpaperDim = (int)Math.Round(WallpaperDimSlider.Value);
        settings.PanelOpacity = (int)Math.Round(PanelOpacitySlider.Value);
    }

    /// <summary>Writes a newly chosen wallpaper beside the settings, or deletes a removed one.</summary>
    private void SaveWallpaperFile(AppSettings settings)
    {
        try
        {
            if (_newWallpaper is not null)
            {
                Directory.CreateDirectory(AppSettings.SettingsDirectory);
                // A new name each time, so an image cached from the previous file is never shown.
                string name = $"wallpaper-{DateTime.UtcNow:yyyyMMddHHmmss}.png";
                using (FileStream file = File.Create(Path.Combine(AppSettings.SettingsDirectory, name)))
                    _newWallpaper.Save(file, new PngBitmapEncoderOptions());
                DeleteWallpaper(settings.WallpaperPath);
                settings.WallpaperFile = name;
            }
            else if (_wallpaperRemoved)
            {
                DeleteWallpaper(settings.WallpaperPath);
                settings.WallpaperFile = null;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The rest of the settings are still saved; the old wallpaper stays.
        }
    }

    private static void DeleteWallpaper(string? path)
    {
        if (path is not null && File.Exists(path))
            File.Delete(path);
    }

    private void Preview()
    {
        if (!IsInitialized)
            return;
        AppSettings preview = _original.Clone();
        preview.Theme = SelectedTheme;
        ApplyAppearanceTo(preview);
        if (_wallpaperRemoved)
            preview.WallpaperFile = null;
        _preview(preview, _newWallpaper);
    }

    private void BuildColorChoices(string? accent, string? background, string? panel)
    {
        ColorChoicesPanel.Children.Clear();
        _accentChoice = new ColorChoice(L("AccentColor"), AccentPresets, accent, L("ThemeColor"));
        _backgroundChoice = new ColorChoice(L("BackgroundColor"), BackgroundPresets, background, L("ThemeColor"));
        _panelChoice = new ColorChoice(L("PanelColor"), PanelPresets, panel, L("ThemeColor"));
        foreach (ColorChoice choice in new[] { _accentChoice, _backgroundChoice, _panelChoice })
        {
            choice.ValueChanged += Preview;
            ColorChoicesPanel.Children.Add(choice);
        }
    }

    private void UpdateSliderLabels()
    {
        WallpaperDimLabel.Text = string.Format(CultureInfo.CurrentCulture, L("WallpaperDim"), (int)Math.Round(WallpaperDimSlider.Value));
        PanelOpacityLabel.Text = string.Format(CultureInfo.CurrentCulture, L("PanelOpacity"), (int)Math.Round(PanelOpacitySlider.Value));
    }

    private async void ChooseWallpaperButton_Click(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage)
            return;
        IReadOnlyList<IStorageFile> files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = L("ChooseWallpaperTitle"),
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("Images") { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp"], MimeTypes = ["image/*"] }]
        });
        if (files.Count == 0)
            return;
        try
        {
            await using Stream input = await files[0].OpenReadAsync();
            using var original = new Bitmap(input);
            // Keep it at screen size: a phone photo can be 50 megapixels.
            const double longestSide = 2400;
            double scale = Math.Min(1, longestSide / Math.Max(original.PixelSize.Width, original.PixelSize.Height));
            _newWallpaper?.Dispose();
            _newWallpaper = original.CreateScaledBitmap(new PixelSize(
                Math.Max(1, (int)(original.PixelSize.Width * scale)), Math.Max(1, (int)(original.PixelSize.Height * scale))));
            _wallpaperRemoved = false;
            WallpaperPreview.Source = _newWallpaper;
            Preview();
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            await MessageOverlay.ShowAsync(_dialogLayer, "Astro LAN", exception.Message);
        }
    }

    private void RemoveWallpaperButton_Click(object? sender, RoutedEventArgs e)
    {
        _newWallpaper?.Dispose();
        _newWallpaper = null;
        _wallpaperRemoved = true;
        WallpaperPreview.Source = null;
        Preview();
    }

    private void ResetAppearanceButton_Click(object? sender, RoutedEventArgs e)
    {
        _accentChoice?.Reset();
        _backgroundChoice?.Reset();
        _panelChoice?.Reset();
        WallpaperDimSlider.Value = 35;
        PanelOpacitySlider.Value = 85;
        Preview();
    }

    private static Bitmap? LoadBitmap(string path)
    {
        try
        {
            return new Bitmap(path);
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or NotSupportedException or InvalidOperationException)
        {
            return null;
        }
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
        AppearanceTitle.Text = L("Appearance");
        WallpaperLabel.Text = L("Wallpaper");
        ChooseWallpaperButton.Content = L("ChooseImage");
        RemoveWallpaperButton.Content = L("RemoveWallpaper");
        ResetAppearanceButton.Content = L("ResetAppearance");
        UpdateSliderLabels();
    }

    private void LanguageBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized)
            return;
        ApplyLocalization();
        BuildColorChoices(_accentChoice?.Value, _backgroundChoice?.Value, _panelChoice?.Value);
    }

    // Live preview; MainView re-applies the saved appearance if the dialog is cancelled.
    private void ThemeBox_SelectionChanged(object? sender, SelectionChangedEventArgs e) => Preview();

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
