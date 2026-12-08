using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using AstroLan.Core;
using AstroLan.UI;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Transformation;
using Avalonia.Threading;

namespace AstroLan.App;

public sealed record PeerEntry(ulong PeerId, string Nickname, Bitmap? Avatar)
{
    public string Initial => Nickname.Length == 0 ? "?" : Nickname[..1].ToUpperInvariant();
}

public sealed record ChatEntry(string Sender, string Text, bool IsOwn);

public partial class MainView : UserControl, IAppHost
{
    private const string ReleasesApi = "https://api.github.com/repos/ArbitaX/Astro_LAN/releases/latest";
    private const string ReleasesPage = "https://github.com/ArbitaX/Astro_LAN/releases/latest";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(90) };

    private AppSettings _settings;
    private readonly IAppPlatform _platform;
    private readonly DaemonSession _daemon;
    private readonly ObservableCollection<PeerEntry> _participants = [];
    private readonly ObservableCollection<ChatEntry> _chatMessages = [];
    private readonly StringBuilder _log = new();
    private RoomGrant? _roomGrant;
    private DirectLaunch? _directLaunch;
    private bool _roomRequestInProgress;
    private bool _ringCompact;
    private bool _tunPermissionMissing;
    private static readonly TimeSpan PingStaleAfter = TimeSpan.FromSeconds(10);
    private readonly Dictionary<ulong, (int Milliseconds, long ReceivedAt)> _pings = new();
    private readonly DispatcherTimer _pingRefresh = new() { Interval = TimeSpan.FromSeconds(2) };
    private bool? _narrowLayout;
    private (string Path, Bitmap Image)? _wallpaper;

    private sealed record DirectLaunch(string? NetworkId, string? Invite);
    private sealed record RoomCredentialRequest(string Login, string Password);
    private sealed record RoomGrant(string NetworkId, string JoinToken, string? OwnerToken = null);
    private sealed record RoomDeleteRequest(string NetworkId, string OwnerToken);
    private sealed record RoomApiError(string? Error);
    private sealed record GithubRelease(
        [property: JsonPropertyName("tag_name")] string TagName,
        [property: JsonPropertyName("assets")] List<GithubAsset>? Assets);

    private sealed record GithubAsset(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("browser_download_url")] string? DownloadUrl);

    internal MainView(AppSettings settings, IAppPlatform platform)
    {
        _settings = settings;
        _platform = platform;
        _daemon = platform.CreateDaemonSession();
        InitializeComponent();
        ApplyAppearance(settings);
        ParticipantList.ItemsSource = _participants;
        ChatMessagesList.ItemsSource = _chatMessages;

        _daemon.Log += (line, isError) => Dispatcher.UIThread.Post(() =>
        {
            if (_platform.IsTunPermissionError(line))
                _tunPermissionMissing = true;
            AppendLog(line, isError);
        });
        _daemon.InviteCode += code => Dispatcher.UIThread.Post(() => ShowOwnInvite(code));
        _daemon.ChatMessage += (_, nickname, text) => Dispatcher.UIThread.Post(() => AddChatMessage(nickname, text, isOwn: false));
        _daemon.ChatNotDelivered += () => Dispatcher.UIThread.Post(() => AddChatMessage(L("ChatSystemSender"), L("ChatNoConnectedPeer"), isOwn: false));
        _daemon.PeerProfile += (peerId, nickname, avatar) => Dispatcher.UIThread.Post(() =>
            AddOrReplaceParticipant(peerId, AppSettings.IsValidNickname(nickname) ? nickname : $"Peer {peerId}", DecodeAvatar(avatar)));
        _daemon.PeerLeft += peerId => Dispatcher.UIThread.Post(() => RemoveParticipant(peerId));
        _daemon.PeerPing += (peerId, milliseconds) => Dispatcher.UIThread.Post(() =>
        {
            _pings[peerId] = (milliseconds, Stopwatch.GetTimestamp());
            UpdatePingText();
        });
        _pingRefresh.Tick += (_, _) => UpdatePingText(); // Drops peers that stopped answering.
        _daemon.Online += () => Dispatcher.UIThread.Post(() => SetStatus(L("Online")));
        _daemon.PeerConnected += () => Dispatcher.UIThread.Post(() => SetStatus(L("Connected")));
        _daemon.Exited += code => Dispatcher.UIThread.Post(() => OnDaemonExited(code));

        RoomLoginBox.TextChanged += (_, _) => ForgetRoomGrantIfEdited();
        RoomPasswordBox.TextChanged += (_, _) => ForgetRoomGrantIfEdited();
        SizeChanged += (_, e) => UpdateLayoutMode(e.NewSize.Width);

        ApplySettingsToUi();
        SetRunning(false);
    }

    // ----- Settings, localization, theme -------------------------------------------------------------

    public string L(string key) => Localization.Get(key, _settings.Language);

    // ----- What the platform code may use (IAppHost) -------------------------------------------------

    public void Log(string line, bool isError = false) => AppendLog(line, isError);
    public Task ShowMessageAsync(string title, string message) => MessageOverlay.ShowAsync(DialogLayer, title, message);
    public Task<bool> AskAsync(string title, string message, string yesText, string noText) =>
        MessageOverlay.AskAsync(DialogLayer, title, message, yesText, noText);

    public bool IsNetworkRunning => _daemon.IsRunning;
    public Task StopNetworkAsync() => _daemon.StopAsync();

    // ----- Appearance: theme, own colours, wallpaper ------------------------------------------------

    /// <summary>Shows these appearance settings; <paramref name="previewWallpaper"/> is an image chosen but not saved yet.</summary>
    private void ApplyAppearance(AppSettings settings, Bitmap? previewWallpaper = null)
    {
        Bitmap? image = previewWallpaper ?? LoadWallpaper(settings.WallpaperPath);
        ThemeManager.Apply(settings, hasWallpaper: image is not null);
        WallpaperImage.Source = image;
        WallpaperImage.IsVisible = WallpaperShade.IsVisible = image is not null;
        WallpaperShade.Opacity = settings.WallpaperDim / 100.0;
        // Brushes picked in code (not bound to resources) follow the new colours.
        UpdatePowerButton();
        SetStatus(StatusText.Text ?? L("Offline"));
    }

    private Bitmap? LoadWallpaper(string? path)
    {
        if (path is null || !File.Exists(path))
            return null;
        if (_wallpaper is { } cached && cached.Path == path)
            return cached.Image;
        try
        {
            var image = new Bitmap(path);
            _wallpaper = (path, image);
            return image;
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or NotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }

    // ----- Layout: two columns on wide screens, one scrolling column on phones -----------------------

    private void UpdateLayoutMode(double width)
    {
        bool narrow = width < 760;
        if (_narrowLayout == narrow)
            return;
        _narrowLayout = narrow;
        RootGrid.Margin = narrow ? new Thickness(12, 12, 12, 10) : new Thickness(26, 18, 26, 16);

        // Header: on a phone the buttons go under the title.
        Grid.SetRow(HeaderButtons, narrow ? 1 : 0);
        Grid.SetColumn(HeaderButtons, narrow ? 0 : 2);
        Grid.SetColumnSpan(HeaderButtons, narrow ? 3 : 1);
        HeaderButtons.HorizontalAlignment = narrow ? Avalonia.Layout.HorizontalAlignment.Left : Avalonia.Layout.HorizontalAlignment.Stretch;
        HeaderButtons.Margin = narrow ? new Thickness(0, 12, 0, 0) : new Thickness(0);

        // Body: the left cards and then the chat, in one page that scrolls as a whole.
        PageScroll.VerticalScrollBarVisibility = narrow ? Avalonia.Controls.Primitives.ScrollBarVisibility.Auto
                                                        : Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled;
        LeftScroll.VerticalScrollBarVisibility = narrow ? Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
                                                        : Avalonia.Controls.Primitives.ScrollBarVisibility.Auto;
        BodyGrid.ColumnDefinitions = narrow ? new ColumnDefinitions("*") : new ColumnDefinitions("350,18,*");
        BodyGrid.RowDefinitions = narrow ? new RowDefinitions("Auto,Auto") : new RowDefinitions("*");
        Grid.SetRow(ChatCard, narrow ? 1 : 0);
        Grid.SetColumn(ChatCard, narrow ? 0 : 2);
        ChatCard.Height = narrow ? 560 : double.NaN;
        if (LeftScroll.Content is Control left)
            left.Margin = narrow ? new Thickness(0) : new Thickness(0, 0, 8, 0);

        // The power button's corner position depends on the card size.
        if (_ringCompact)
            Dispatcher.UIThread.Post(() => SetRingCompact(true), DispatcherPriority.Background);
    }

    private void ApplySettingsToUi()
    {
        OwnNicknameText.Text = _settings.Nickname;
        OwnAvatarInitial.Text = _settings.Nickname.Length > 0 ? _settings.Nickname[..1].ToUpperInvariant() : "?";
        OwnAvatarImage.Source = DecodeAvatar(_settings.AvatarPngBase64);
        OwnVirtualAddressText.Text = VirtualAddressPlan.ForPeer(_settings.PeerId).ToString();

        NetworkSubtitleText.Text = L("NetworkSubtitle");
        CheckUpdatesButton.Content = L("CheckUpdates");
        SettingsButton.Content = L("Settings");
        ConnectionLabelText.Text = L("Connection");
        LobbyLabelText.Text = L("Lobby");
        PingLabelText.Text = L("Ping");
        CreatedRoomTitleText.Text = L("CreatedRoomTitle");
        CreatedLoginLabelText.Text = L("RoomLogin");
        CreatedPasswordLabelText.Text = L("RoomPassword");
        CopyRoomLoginButton.Content = L("Copy");
        CopyRoomPasswordButton.Content = L("Copy");
        ChangeRoomButton.Content = L("ChangeRoom");
        RoomLoginLabelText.Text = L("RoomLogin");
        RoomPasswordLabelText.Text = L("RoomPasswordMinimum");
        JoinRoomButton.Content = L("JoinButton");
        CreateRoomButton.Content = L("CreateRoom");
        CreateInviteButton.Content = L("CreateInvite");
        CopyInviteButton.Content = L("Copy");
        VirtualAdapterTitleText.Text = L("VirtualAdapter");
        TunCheckBox.Content = L("EnableTun");
        OwnVirtualAddressLabelText.Text = L("OwnVirtualAddress");
        AutoAddressHintText.Text = L("AutoAddressesHint");
        TunHintText.Text = L(_platform.TunHintKey);
        GamePortsLabelText.Text = L("GamePorts");
        RoomChatTitleText.Text = L("RoomChat");
        RoomChatSubtitleText.Text = L("PrivateParty");
        ChatBadgeText.Text = L("ChatReady");
        ChatInputBox.PlaceholderText = L("ChatPlaceholder");
        ActivityExpander.Header = L("ConnectionActivity");
        FooterText.Text = L("VerifyFingerprints");
        UpdateRoomCardMode();
        UpdateParticipantCount();
        UpdatePowerButton();
    }

    private async void SettingsButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_daemon.IsRunning)
            return;
        string previousServer = _settings.SignalingAddress;
        var view = new SettingsView(_settings, _roomGrant?.NetworkId, DialogLayer, ApplyAppearance);
        bool saved = await MessageOverlay.ShowContentAsync(DialogLayer, view, view.Completion);
        if (!saved)
        {
            ApplyAppearance(_settings); // Undo the live preview.
            return;
        }

        view.ApplyTo(_settings);
        try { _settings.Save(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            await ShowMessageAsync("Astro LAN", exception.Message);
        }
        ApplyAppearance(_settings);
        if (!string.Equals(previousServer, _settings.SignalingAddress, StringComparison.OrdinalIgnoreCase))
        {
            _roomGrant = null;
            AppendLog("Signaling server changed. Join or create the room again.");
        }
        ApplySettingsToUi();
    }

    // ----- Room via signaling server -----------------------------------------------------------------

    private void ForgetRoomGrantIfEdited()
    {
        if (_daemon.IsRunning || _roomRequestInProgress || CreatedRoomPanel.IsVisible)
            return;
        _roomGrant = null;
        UpdatePowerButton();
    }

    private async void JoinRoomButton_Click(object? sender, RoutedEventArgs e) => await RequestRoomAsync(create: false);
    private async void CreateRoomButton_Click(object? sender, RoutedEventArgs e) => await RequestRoomAsync(create: true);

    private async Task RequestRoomAsync(bool create)
    {
        if (_roomRequestInProgress || _daemon.IsRunning)
            return;
        _roomRequestInProgress = true;
        JoinRoomButton.IsEnabled = CreateRoomButton.IsEnabled = false;
        try
        {
            string login = (RoomLoginBox.Text ?? string.Empty).Trim();
            string password = RoomPasswordBox.Text ?? string.Empty;
            if (password.Length < 4)
                throw new InvalidOperationException("Room password must contain at least 4 characters.");

            using HttpResponseMessage response = await Http.PostAsJsonAsync(
                BuildRoomApiUri(create ? "/rooms/create" : "/rooms/join"), new RoomCredentialRequest(login, password));
            if (!response.IsSuccessStatusCode)
            {
                RoomApiError? error = await response.Content.ReadFromJsonAsync<RoomApiError>();
                throw new InvalidOperationException(error?.Error ?? $"Room request failed with HTTP {(int)response.StatusCode}.");
            }
            RoomGrant grant = await response.Content.ReadFromJsonAsync<RoomGrant>()
                ?? throw new InvalidOperationException("Signaling server returned an empty room response.");
            if (string.IsNullOrWhiteSpace(grant.NetworkId) || string.IsNullOrWhiteSpace(grant.JoinToken))
                throw new InvalidOperationException("Signaling server returned incomplete room credentials.");

            _roomGrant = grant;
            RoomPasswordBox.Text = string.Empty;
            CreatedRoomPanel.IsVisible = create;
            RoomEntryPanel.IsVisible = !create;
            CreatedRoomLoginBox.Text = create ? login : string.Empty;
            CreatedRoomPasswordBox.Text = create ? password : string.Empty;
            AppendLog(create ? "Room created. Share its login and password with invited peers." : "Joined room successfully.");
            AppendLog($"Assigned Network ID: {grant.NetworkId}");
            _directLaunch = null;
            await StartNetworkAsync();
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or IOException
                                              or InvalidOperationException or ArgumentException or System.Text.Json.JsonException)
        {
            string detail = exception is OperationCanceledException
                ? "The room request timed out while the signaling server was waking up. Wait a little, then try again."
                : exception.Message;
            AppendLog($"Room request failed: {detail}", isError: true);
            await ShowMessageAsync("Astro LAN", detail);
        }
        finally
        {
            _roomRequestInProgress = false;
            JoinRoomButton.IsEnabled = CreateRoomButton.IsEnabled = !_daemon.IsRunning;
            UpdatePowerButton();
        }
    }

    private async void ChangeRoomButton_Click(object? sender, RoutedEventArgs e)
    {
        ChangeRoomButton.IsEnabled = false;
        try
        {
            await _daemon.StopAsync();
            if (_roomGrant is { OwnerToken.Length: > 0 } grant)
            {
                using HttpResponseMessage response = await Http.PostAsJsonAsync(
                    BuildRoomApiUri("/rooms/delete"), new RoomDeleteRequest(grant.NetworkId, grant.OwnerToken));
                if (response.IsSuccessStatusCode)
                    AppendLog("Room deleted from the signaling server.");
                else
                    AppendLog($"Signaling server could not delete the room (HTTP {(int)response.StatusCode}).", isError: true);
            }
            _roomGrant = null;
            RoomLoginBox.Text = RoomPasswordBox.Text = CreatedRoomLoginBox.Text = CreatedRoomPasswordBox.Text = string.Empty;
            CreatedRoomPanel.IsVisible = false;
            RoomEntryPanel.IsVisible = true;
            _chatMessages.Clear();
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or IOException or InvalidOperationException)
        {
            AppendLog($"Could not change room: {exception.Message}", isError: true);
        }
        finally
        {
            ChangeRoomButton.IsEnabled = true;
            UpdatePowerButton();
        }
    }

    private Uri BuildRoomApiUri(string path)
    {
        string value = _settings.SignalingAddress.Trim();
        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? signalingUri) || signalingUri.Scheme is not ("ws" or "wss"))
            throw new ArgumentException("Signaling address must use ws://localhost or wss:// for a remote server.");
        return new UriBuilder(signalingUri)
        {
            Scheme = signalingUri.Scheme == "wss" ? "https" : "http",
            Path = path,
            Query = string.Empty,
            Fragment = string.Empty
        }.Uri;
    }

    private async void CopyRoomLoginButton_Click(object? sender, RoutedEventArgs e) => await CopyAsync(CreatedRoomLoginBox.Text, "Room login copied.");
    private async void CopyRoomPasswordButton_Click(object? sender, RoutedEventArgs e) => await CopyAsync(CreatedRoomPasswordBox.Text, "Room password copied.");
    private async void CopyInviteButton_Click(object? sender, RoutedEventArgs e) => await CopyAsync(OwnInviteBox.Text, L("InviteCodeCopied"));

    private async Task CopyAsync(string? text, string message)
    {
        if (string.IsNullOrEmpty(text) || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
            return;
        await clipboard.SetTextAsync(text);
        AppendLog(message);
    }

    // ----- Invite codes (no server) ------------------------------------------------------------------

    private void UpdateRoomCardMode()
    {
        bool direct = _settings.UseInviteCodes;
        DirectPanel.IsVisible = direct;
        if (direct)
        {
            RoomEntryPanel.IsVisible = false;
            CreatedRoomPanel.IsVisible = false;
        }
        else
        {
            bool created = _roomGrant is not null && !string.IsNullOrEmpty(CreatedRoomLoginBox.Text);
            CreatedRoomPanel.IsVisible = created;
            RoomEntryPanel.IsVisible = !created;
        }
        JoinRoomTitleText.Text = L(direct ? "DirectTitle" : "JoinRoom");
        RoomHintText.Text = L(direct ? "DirectHint" : "RoomHint");
        UpdateDirectControls();
    }

    private void UpdateDirectControls()
    {
        bool running = _daemon.IsRunning;
        bool directRunning = running && _directLaunch is not null;
        bool hosting = _directLaunch is { NetworkId: not null };
        CreateInviteButton.IsEnabled = !running;
        CreateInviteButton.IsVisible = !directRunning;
        UseFriendCodeButton.IsEnabled = !running || directRunning;
        UseFriendCodeButton.Content = L(directRunning ? "AddFriendCode" : "ConnectWithCode");
        FriendCodeLabelText.Text = L(directRunning && hosting ? "FriendReplyCode" : "FriendCode");
        OwnInviteLabelText.Text = L(hosting ? "OwnInviteHost" : "OwnInviteGuest");
        if (!directRunning)
        {
            OwnInvitePanel.IsVisible = false;
            OwnInviteBox.Text = string.Empty;
        }
    }

    private async void CreateInviteButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_daemon.IsRunning)
            return;
        _directLaunch = new DirectLaunch("d" + Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant(), null);
        await StartNetworkAsync();
    }

    private async void UseFriendCodeButton_Click(object? sender, RoutedEventArgs e)
    {
        string code = string.Concat((FriendCodeBox.Text ?? string.Empty).Where(static c => !char.IsWhiteSpace(c)));
        if (!code.StartsWith("ASTRO-", StringComparison.Ordinal) || code.Length is < 40 or > 4000)
        {
            await ShowMessageAsync("Astro LAN", L("InvalidInviteCode"));
            return;
        }
        if (_daemon.IsRunning)
        {
            if (_directLaunch is null)
                return;
            await _daemon.SendLineAsync($"PEER|{code}");
            FriendCodeBox.Text = string.Empty;
            return;
        }
        _directLaunch = new DirectLaunch(null, code);
        FriendCodeBox.Text = string.Empty;
        await StartNetworkAsync();
    }

    private void ShowOwnInvite(string code)
    {
        OwnInviteBox.Text = code;
        OwnInvitePanel.IsVisible = true;
        UpdateDirectControls();
        AppendLog(_directLaunch is { NetworkId: not null }
            ? "Invite code is ready. Copy it and send it to your friend."
            : "Reply code is ready. Copy it and send it back to your friend.");
    }

    // ----- Starting and stopping the network --------------------------------------------------------

    private async Task StartNetworkAsync()
    {
        if (_daemon.IsRunning)
            return;
        try
        {
            var arguments = new List<string>();
            var environment = new Dictionary<string, string?>();
            DirectLaunch? direct = _directLaunch;
            if (direct is not null)
            {
                if (direct.Invite is not null)
                    arguments.AddRange(["--invite", direct.Invite]);
                else
                    arguments.AddRange(["--direct", "--network", direct.NetworkId!]);
                environment["ASTROLAN_SIGNALING_TOKEN"] = null;
            }
            else
            {
                if (_roomGrant is null)
                    throw new InvalidOperationException("Create or join a room before starting the network.");
                if (!AppSettings.IsValidSignalingAddress(_settings.SignalingAddress))
                    throw new InvalidOperationException(L("InvalidSignal"));
                arguments.AddRange(["--signal", _settings.SignalingAddress.Trim(), "--network", _roomGrant.NetworkId]);
                if (_settings.TrustNewRoomMembers)
                    arguments.Add("--trust-room-members");
                environment["ASTROLAN_SIGNALING_TOKEN"] = _roomGrant.JoinToken;
            }
            arguments.AddRange(["--peer-id", _settings.PeerId.ToString(CultureInfo.InvariantCulture), "--nickname", _settings.Nickname]);
            arguments.AddRange(["--stun", "stun.l.google.com:19302", "--stun", "stun.cloudflare.com:3478"]);
            if (AppSettings.WriteAvatarFile(_settings.AvatarPngBase64) is { } avatarFile)
                arguments.AddRange(["--avatar-file", avatarFile]);
            if (TunCheckBox.IsChecked == true)
            {
                if (!await _platform.PrepareVirtualNetworkAsync(this))
                {
                    AppendLog("The virtual network was not allowed; the network did not start.", isError: true);
                    return;
                }
                arguments.AddRange(["--tun-ip", "auto"]);
                foreach (string port in (DiscoveryPortsBox.Text ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!ushort.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out ushort value) || value == 0)
                        throw new InvalidOperationException($"Invalid game discovery UDP port: {port}");
                    arguments.AddRange(["--discovery-port", port]);
                }
            }

            _participants.Clear();
            AddOrReplaceParticipant(_settings.PeerId, _settings.Nickname, DecodeAvatar(_settings.AvatarPngBase64));
            _daemon.Start(arguments, environment);
            SetRunning(true);
            AppendLog("Network started.");
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or ArgumentException
                                              or System.ComponentModel.Win32Exception or FormatException)
        {
            SetRunning(false);
            AppendLog($"Start failed: {exception.Message}", isError: true);
            await ShowMessageAsync("Astro LAN", exception.Message);
        }
    }

    private async void OnDaemonExited(int code)
    {
        AppendLog($"Network stopped (exit code {code}).", isError: code != 0);
        _participants.Clear();
        UpdateParticipantCount();
        SetRunning(false);
        if (_tunPermissionMissing)
        {
            _tunPermissionMissing = false;
            if (await _platform.FixTunPermissionAsync(this))
                await StartNetworkAsync();
        }
    }

    private void SetRunning(bool running)
    {
        SetRingCompact(running);
        _pings.Clear();
        _pingRefresh.IsEnabled = running;
        UpdatePingText();
        CreateRoomButton.IsEnabled = JoinRoomButton.IsEnabled = !running;
        SettingsButton.IsEnabled = !running;
        TunCheckBox.IsEnabled = DiscoveryPortsBox.IsEnabled = !running;
        RoomLoginBox.IsReadOnly = running;
        RoomPasswordBox.IsEnabled = !running;
        ChatInputBox.IsEnabled = ChatSendButton.IsEnabled = running;
        SetStatus(running ? L("Starting") : _roomGrant is not null ? L("RoomReady") : L("Offline"));
        UpdateDirectControls();
        UpdatePowerButton();
    }

    private void SetStatus(string text)
    {
        StatusText.Text = text;
        ConnectionStateText.Text = text == L("Offline") ? L("NotConnected") : text;
        StatusDot.Fill = this.FindResource(_daemon.IsRunning ? "StatusDotOnline" : "StatusDotIdle") as IBrush;
    }

    // ----- Power button (moves to the corner while the network runs) -------------------------------

    private async void PowerButton_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_ringCompact)
        {
            await _daemon.StopAsync();
            return;
        }
        if (_settings.UseInviteCodes)
        {
            CreateInviteButton_Click(sender, new RoutedEventArgs());
            return;
        }
        if (_roomGrant is not null)
        {
            _directLaunch = null;
            await StartNetworkAsync();
            return;
        }
        RoomLoginBox.Focus();
    }

    private void SetRingCompact(bool compact)
    {
        _ringCompact = compact;
        const double compactScale = 0.34;
        double compactSize = PowerButton.Width * compactScale;
        double offsetX = compact ? -(ConnectionCard.Bounds.Width / 2 - compactSize / 2) : 0;
        double offsetY = compact ? -(ConnectionCard.Bounds.Height / 2 - compactSize / 2) : 0;
        // Avalonia applies the operations left to right: scale first, then move by the full offset.
        // "translate() scale()" scaled the offset to a third, so the button stopped on the ring over the
        // connection label instead of going to the corner.
        PowerButton.RenderTransform = TransformOperations.Parse(compact
            ? FormattableString.Invariant($"scale({compactScale}) translate({offsetX}px, {offsetY}px)")
            : "none");
        PowerFullContent.Opacity = compact ? 0 : 1;
        PowerCompactGlyph.Opacity = compact ? 1 : 0;
        RingArc.Classes.Set("spinning", compact);
        ToolTip.SetTip(PowerButton, compact ? L("Stop") : null);
    }

    private void UpdatePowerButton()
    {
        bool active = _ringCompact || _roomGrant is not null || _settings.UseInviteCodes;
        PowerFill.Fill = this.FindResource(active ? "Accent" : "PowerDisabledFill") as IBrush;
        PowerFullContent.Opacity = _ringCompact ? 0 : active ? 1 : 0.7;
        PowerButtonText.Text = L(_settings.UseInviteCodes ? "CreateInvite" : "StartNetwork");
    }

    private void TunCheckBox_Changed(object? sender, RoutedEventArgs e) =>
        DiscoveryPortsBox.IsEnabled = TunCheckBox.IsChecked == true && !_daemon.IsRunning;

    // ----- Chat and participants ---------------------------------------------------------------------

    private async void ChatSendButton_Click(object? sender, RoutedEventArgs e) => await SendChatMessageAsync();

    private async void ChatInputBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            e.Handled = true;
            await SendChatMessageAsync();
        }
    }

    private async Task SendChatMessageAsync()
    {
        string text = (ChatInputBox.Text ?? string.Empty).Trim();
        if (text.Length is 0 or > 2000 || !_daemon.IsRunning)
            return;
        byte[] payload = Encoding.UTF8.GetBytes($"{_settings.Nickname}\n{text}");
        try
        {
            if (payload.Length > 4096)
            {
                await ShowMessageAsync("Astro LAN", L("ChatMessageTooLong"));
                return;
            }
            await _daemon.SendLineAsync($"CHAT|{Convert.ToBase64String(payload)}");
            AddChatMessage(_settings.Nickname, text, isOwn: true);
            ChatInputBox.Text = string.Empty;
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or ObjectDisposedException)
        {
            AppendLog($"Could not send the chat message: {exception.Message}", isError: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(payload);
        }
    }

    private void AddChatMessage(string sender, string text, bool isOwn)
    {
        _chatMessages.Add(new ChatEntry(sender, text, isOwn));
        while (_chatMessages.Count > 300)
            _chatMessages.RemoveAt(0);
        Dispatcher.UIThread.Post(() => ChatScroll.ScrollToEnd(), DispatcherPriority.Background);
    }

    private void AddOrReplaceParticipant(ulong peerId, string nickname, Bitmap? avatar)
    {
        RemoveParticipant(peerId);
        _participants.Add(new PeerEntry(peerId, nickname, avatar));
        UpdateParticipantCount();
    }

    private void RemoveParticipant(ulong peerId)
    {
        PeerEntry? existing = _participants.FirstOrDefault(item => item.PeerId == peerId);
        if (existing is not null)
            _participants.Remove(existing);
        if (_pings.Remove(peerId))
            UpdatePingText();
        UpdateParticipantCount();
    }

    private void UpdateParticipantCount()
    {
        ParticipantCountText.Text = string.Format(CultureInfo.CurrentCulture, L("RoomMembers"), _participants.Count);
        LobbyCountText.Text = _participants.Count.ToString(CultureInfo.CurrentCulture);
    }

    /// <summary>Average round trip to the peers that answered recently; "—" with nobody to measure.</summary>
    private void UpdatePingText()
    {
        long now = Stopwatch.GetTimestamp();
        int[] fresh = _pings.Values.Where(ping => Stopwatch.GetElapsedTime(ping.ReceivedAt, now) <= PingStaleAfter)
            .Select(static ping => ping.Milliseconds).ToArray();
        PingValueText.Text = fresh.Length == 0
            ? "— ms"
            : string.Create(CultureInfo.CurrentCulture, $"{(int)Math.Round(fresh.Average())} ms");
    }

    private static Bitmap? DecodeAvatar(string? base64)
    {
        if (string.IsNullOrWhiteSpace(base64))
            return null;
        try
        {
            using var stream = new MemoryStream(Convert.FromBase64String(base64));
            return new Bitmap(stream);
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }

    // ----- Activity log ------------------------------------------------------------------------------

    private void AppendLog(string? line, bool isError = false)
    {
        if (string.IsNullOrEmpty(line))
            return;
        _log.Append(DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture))
            .Append(isError ? "  ! " : "  ").AppendLine(line);
        if (_log.Length > 60_000)
            _log.Remove(0, _log.Length - 50_000);
        LogBox.Text = _log.ToString();
        Dispatcher.UIThread.Post(LogScroll.ScrollToEnd, DispatcherPriority.Background);
    }

    // ----- Updates (Linux: open the download page; apt installs the .deb) ---------------------------

    private async void CheckUpdatesButton_Click(object? sender, RoutedEventArgs e)
    {
        CheckUpdatesButton.IsEnabled = false;
        CheckUpdatesButton.Content = L("CheckingUpdates");
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, ReleasesApi);
            request.Headers.UserAgent.ParseAdd(_platform.UserAgent);
            using HttpResponseMessage response = await Http.SendAsync(request);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                await ShowMessageAsync(L("UpdateTitle"), L("UpdateNoReleases"));
                return;
            }
            response.EnsureSuccessStatusCode();
            GithubRelease? release = await response.Content.ReadFromJsonAsync<GithubRelease>();
            Version current = _platform.AppVersion;
            string currentText = $"{current.Major}.{current.Minor}.{current.Build}";
            if (release is null || release.Assets?.Any(asset => _platform.IsOwnPackage(asset.Name)) != true || !Version.TryParse(release.TagName.TrimStart('v', 'V').Split('-', 2)[0], out Version? latest) ||
                latest <= new Version(current.Major, current.Minor, Math.Max(0, current.Build)))
            {
                await ShowMessageAsync(L("UpdateTitle"), string.Format(CultureInfo.CurrentCulture, L("UpdateUpToDate"), currentText));
                return;
            }
            string question = _platform.CanInstallUpdates ? "UpdateAvailableInstall" : "UpdateAvailableLinux";
            if (!await AskAsync(L("UpdateTitle"), string.Format(CultureInfo.CurrentCulture, L(question), latest, currentText), L("Yes"), L("No")))
                return;
            UpdateAsset[] assets = release.Assets!
                .Where(static asset => !string.IsNullOrEmpty(asset.DownloadUrl))
                .Select(static asset => new UpdateAsset(asset.Name, asset.DownloadUrl!))
                .ToArray();
            CheckUpdatesButton.Content = L("UpdateDownloadingShort");
            if (!_platform.CanInstallUpdates || !await _platform.InstallUpdateAsync(this, assets, latest))
                _platform.OpenUrl(ReleasesPage);
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException
                                              or System.ComponentModel.Win32Exception)
        {
            await ShowMessageAsync(L("UpdateTitle"), string.Format(CultureInfo.CurrentCulture, L("UpdateFailed"), exception.Message));
        }
        finally
        {
            CheckUpdatesButton.Content = L("CheckUpdates");
            CheckUpdatesButton.IsEnabled = true;
        }
    }
}
