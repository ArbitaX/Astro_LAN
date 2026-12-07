using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Collections.ObjectModel;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Collections.Concurrent;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Input;
using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace AstroLan.UI;

public partial class MainWindow : Window
{
    private static readonly HttpClient RoomHttpClient = new() { Timeout = TimeSpan.FromSeconds(90) };
    private AppSettings _settings = AppSettings.Load();
    private Process? _daemonProcess;
    private string? _controlPipeName;
    private RoomGrant? _roomGrant;
    private bool _allowClose;
    private bool _applyingRoomGrant;
    private bool _roomRequestInProgress;
    private readonly ConcurrentQueue<string> _pendingLogLines = new();
    private readonly ObservableCollection<PeerAvatarEntry> _participants = [];
    private readonly ObservableCollection<ChatMessageEntry> _chatMessages = [];
    private int _pendingLogCount;
    private static readonly TimeSpan PingStaleAfter = TimeSpan.FromSeconds(10);
    private readonly Dictionary<ulong, (int Milliseconds, long ReceivedAt)> _pings = new();
    private readonly System.Windows.Threading.DispatcherTimer _pingRefresh = new() { Interval = TimeSpan.FromSeconds(2) };
    private int _logFlushScheduled;

    public MainWindow()
    {
        ThemeManager.Apply(_settings.Theme);
        InitializeComponent();
        DarkWindowChrome.Apply(this);
        ParticipantList.ItemsSource = _participants;
        ChatMessagesList.ItemsSource = _chatMessages;
        _pingRefresh.Tick += (_, _) => UpdatePingText(); // Drops peers that stopped answering.
        OwnNicknameText.Text = _settings.Nickname;
        _directPanelOpen = _settings.UseInviteCodes;
        ApplyLocalization();
        SetOwnAvatar(_settings.AvatarPngBase64);
        LeftPanelScrollViewer.ScrollChanged += LeftPanelScrollViewer_ScrollChanged;
        LeftPanelScrollViewer.Loaded += (_, _) => UpdateLeftScrollFade();
        RoomLoginBox.TextChanged += RoomContext_Changed;
        RoomPasswordBox.PasswordChanged += RoomContext_Changed;
        AutoAddressCheckBox.IsChecked = _settings.AutoVirtualAddresses;
        UpdateAddressMode();
        ScreenCapture.Register();
        ScreenCapture.Captured += path => AppendLog(path is null
            ? L("ScreenshotCopied")
            : string.Format(CultureInfo.CurrentCulture, L("ScreenshotSaved"), path));
        StartButton.IsEnabledChanged += (_, _) => UpdatePowerButton();
        UpdatePowerButton();
        if (Environment.GetCommandLineArgs().Contains(EnableWintunArgument) && IsRunningAsAdministrator())
            TunCheckBox.IsChecked = true;
    }

    private void RoomContext_Changed(object sender, RoutedEventArgs eventArgs)
    {
        if (_applyingRoomGrant || _daemonProcess is { HasExited: false })
            return;
        CreatedRoomCredentialsPanel.Visibility = Visibility.Collapsed;
        RoomEntryPanel.Visibility = Visibility.Visible;
        CreatedRoomPasswordBox.Clear();
        _roomGrant = null;
        StartButton.IsEnabled = false;
        StatusText.Text = L("Offline");
        ConnectionStateText.Text = L("NotConnected");
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs eventArgs)
    {
        if (_daemonProcess is { HasExited: false })
            return;

        var window = new SettingsWindow(_settings, _roomGrant?.NetworkId) { Owner = this };
        if (window.ShowDialog() != true)
        {
            ThemeManager.Apply(_settings.Theme); // Undo the live preview.
            return;
        }

        _settings.Theme = window.SelectedTheme;
        bool serverChanged = !string.Equals(_settings.SignalingAddress, window.SignalingAddress, StringComparison.OrdinalIgnoreCase);
        _settings.SignalingAddress = window.SignalingAddress;
        _settings.Nickname = window.Nickname;
        _settings.Language = window.SelectedLanguage;
        _settings.AvatarPngBase64 = window.AvatarPngBase64;
        _settings.TrustNewRoomMembers = window.TrustNewRoomMembers;
        bool modeChanged = _settings.UseInviteCodes != window.UseInviteCodes;
        _settings.UseInviteCodes = window.UseInviteCodes;
        _directPanelOpen = _settings.UseInviteCodes;
        if (modeChanged)
            AppendLog(_settings.UseInviteCodes ? "Invite-code mode is on: the signaling server is not used." : "Room mode is on: the signaling server is used.");
        _settings.Save();
        OwnNicknameText.Text = _settings.Nickname;
        ApplyLocalization();
        SetOwnAvatar(_settings.AvatarPngBase64);
        if (serverChanged)
        {
            _roomGrant = null;
            ConnectionStateText.Text = L("NotConnected");
            StartButton.IsEnabled = false;
            StatusText.Text = L("Offline");
            AppendLog("Signaling server changed. Join or create the room again.");
        }
    }

    private async void CheckUpdatesButton_Click(object sender, RoutedEventArgs eventArgs)
    {
        CheckUpdatesButton.IsEnabled = false;
        CheckUpdatesButton.Content = L("CheckingUpdates");
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("AstroLan-Updater/1.0");
            client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            using HttpResponseMessage response = await client.GetAsync("https://api.github.com/repos/ArbitaX/Astro_LAN/releases/latest");
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                DarkMessageBox.Show(this, L("UpdateNoReleases"), L("UpdateTitle"), MessageBoxButton.OK, MessageBoxImage.Information, language: _settings.Language);
                return;
            }
            response.EnsureSuccessStatusCode();
            GithubRelease? release = await response.Content.ReadFromJsonAsync<GithubRelease>();
            GithubAsset? asset = release?.Assets?.FirstOrDefault(item => item.Name == "AstroLan-win-x64.zip");
            string? tagVersionText = release?.TagName.TrimStart('v', 'V').Split('-', 2)[0];
            if (release is null || asset is null || !Version.TryParse(tagVersionText, out Version? parsedLatest))
                throw new InvalidDataException(L("UpdateMissingAsset"));

            Version latest = NormalizeVersion(parsedLatest);
            Version current = NormalizeVersion(typeof(MainWindow).Assembly.GetName().Version ?? new Version(0, 0, 0, 0));
            string currentDisplay = FormatVersion(current);
            string latestDisplay = FormatVersion(latest);
            if (latest <= current)
            {
                DarkMessageBox.Show(this, string.Format(CultureInfo.CurrentCulture, L("UpdateUpToDate"), currentDisplay),
                    L("UpdateTitle"), MessageBoxButton.OK, MessageBoxImage.Information, language: _settings.Language);
                return;
            }
            if (_daemonProcess is { HasExited: false })
            {
                DarkMessageBox.Show(this, L("UpdateStopNetwork"), L("UpdateTitle"), MessageBoxButton.OK, MessageBoxImage.Warning, language: _settings.Language);
                return;
            }

            byte[]? expectedHash = await ResolveExpectedSha256Async(client, release.Assets, asset);
            if (expectedHash is null)
                throw new InvalidDataException(L("UpdateMissingDigest"));

            if (DarkMessageBox.Show(this,
                    string.Format(CultureInfo.CurrentCulture, L("UpdateAvailablePrompt"), latestDisplay, currentDisplay),
                    L("UpdateTitle"), MessageBoxButton.YesNo, MessageBoxImage.Question, language: _settings.Language) != MessageBoxResult.Yes)
                return;

            CheckUpdatesButton.Content = L("DownloadingUpdate");
            string updateRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AstroLan", "updates");
            Directory.CreateDirectory(updateRoot);
            string packagePath = Path.Combine(updateRoot, "AstroLan-win-x64.zip");
            using (HttpResponseMessage packageResponse = await client.GetAsync(asset.BrowserDownloadUrl, HttpCompletionOption.ResponseHeadersRead))
            {
                packageResponse.EnsureSuccessStatusCode();
                await using FileStream output = File.Create(packagePath);
                await packageResponse.Content.CopyToAsync(output);
            }
            byte[] actualHash;
            await using (FileStream packageStream = File.OpenRead(packagePath))
                actualHash = await SHA256.HashDataAsync(packageStream);
            if (!CryptographicOperations.FixedTimeEquals(actualHash, expectedHash))
                throw new InvalidDataException(L("UpdateHashMismatch"));

            string updaterSource = Path.Combine(AppContext.BaseDirectory, "AstroLan.Updater.exe");
            if (!File.Exists(updaterSource))
                throw new FileNotFoundException(L("UpdateMissingUpdater"), updaterSource);
            string updaterDirectory = Path.Combine(updateRoot, "runner");
            Directory.CreateDirectory(updaterDirectory);
            foreach (string file in Directory.EnumerateFiles(AppContext.BaseDirectory))
                if (Path.GetFileName(file).StartsWith("AstroLan.Updater", StringComparison.OrdinalIgnoreCase))
                    File.Copy(file, Path.Combine(updaterDirectory, Path.GetFileName(file)), overwrite: true);

            string targetDirectory = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
            // Installed under Program Files the updater must replace a protected folder, so ask for UAC there.
            bool needsElevation = !CanWriteToDirectory(Path.GetDirectoryName(targetDirectory) ?? targetDirectory);
            var updater = new ProcessStartInfo(Path.Combine(updaterDirectory, "AstroLan.Updater.exe"))
            {
                UseShellExecute = needsElevation,
                Verb = needsElevation ? "runas" : string.Empty
            };
            updater.ArgumentList.Add("--package"); updater.ArgumentList.Add(packagePath);
            updater.ArgumentList.Add("--target"); updater.ArgumentList.Add(targetDirectory);
            updater.ArgumentList.Add("--wait-pid"); updater.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            updater.ArgumentList.Add("--restart"); updater.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "AstroLan.UI.exe"));
            Process.Start(updater);
            _allowClose = true;
            Close();
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or UnauthorizedAccessException or InvalidDataException or FormatException or System.Text.Json.JsonException or System.ComponentModel.Win32Exception)
        {
            DarkMessageBox.Show(this, string.Format(CultureInfo.CurrentCulture, L("UpdateFailed"), exception.Message),
                L("UpdateTitle"), MessageBoxButton.OK, MessageBoxImage.Error, language: _settings.Language);
        }
        finally
        {
            if (!_allowClose)
            {
                CheckUpdatesButton.Content = L("CheckUpdates");
                CheckUpdatesButton.IsEnabled = true;
            }
        }
    }

    private static async Task<byte[]?> ResolveExpectedSha256Async(HttpClient client, GithubAsset[]? assets, GithubAsset zipAsset)
    {
        if (!string.IsNullOrWhiteSpace(zipAsset.Digest) && zipAsset.Digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            byte[] parsed = Convert.FromHexString(zipAsset.Digest[7..].Trim());
            return parsed.Length == 32 ? parsed : null;
        }

        GithubAsset? checksumAsset = assets?.FirstOrDefault(item => item.Name == "AstroLan-win-x64.zip.sha256");
        if (checksumAsset is null)
            return null;

        string checksumText = await client.GetStringAsync(checksumAsset.BrowserDownloadUrl);
        string hexToken = checksumText.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
        if (hexToken.Length != 64)
            return null;
        return Convert.FromHexString(hexToken);
    }

    private static bool CanWriteToDirectory(string directory)
    {
        string probe = Path.Combine(directory, ".astrolan-write-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (File.Create(probe, 1, FileOptions.DeleteOnClose)) { }
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    private static Version NormalizeVersion(Version version) => new(
        Math.Max(0, version.Major),
        Math.Max(0, version.Minor),
        Math.Max(0, version.Build),
        Math.Max(0, version.Revision));

    private static string FormatVersion(Version version) => version.Revision > 0
        ? $"{version.Major}.{version.Minor}.{version.Build}.{version.Revision}"
        : $"{version.Major}.{version.Minor}.{version.Build}";

    private sealed record GithubRelease([property: JsonPropertyName("tag_name")] string TagName, GithubAsset[]? Assets);
    private sealed record GithubAsset(string Name, [property: JsonPropertyName("browser_download_url")] string BrowserDownloadUrl, string? Digest);

    private async void CreateRoomButton_Click(object sender, RoutedEventArgs eventArgs) => await RequestRoomAsync(create: true);
    private async void JoinRoomButton_Click(object sender, RoutedEventArgs eventArgs) => await RequestRoomAsync(create: false);

    private async Task RequestRoomAsync(bool create)
    {
        if (_roomRequestInProgress || _daemonProcess is { HasExited: false })
            return;
        _roomRequestInProgress = true;
        CreateRoomButton.IsEnabled = false;
        JoinRoomButton.IsEnabled = false;
        try
        {
            Uri endpoint = BuildRoomApiUri(create ? "/rooms/create" : "/rooms/join");
            var request = new RoomCredentialRequest(RoomLoginBox.Text.Trim(), RoomPasswordBox.Password);
            if (request.Password.Length < 4)
                throw new InvalidOperationException("Room password must contain at least 4 characters.");

            using HttpResponseMessage response = await RoomHttpClient.PostAsJsonAsync(endpoint, request);
            if (!response.IsSuccessStatusCode)
            {
                RoomApiError? apiError = await response.Content.ReadFromJsonAsync<RoomApiError>();
                string detail = apiError?.Error ?? $"Room request failed with HTTP {(int)response.StatusCode}.";
                throw new InvalidOperationException(detail);
            }

            RoomGrant grant = await response.Content.ReadFromJsonAsync<RoomGrant>()
                ?? throw new InvalidOperationException("Signaling server returned an empty room response.");
            if (string.IsNullOrWhiteSpace(grant.NetworkId) || string.IsNullOrWhiteSpace(grant.JoinToken))
                throw new InvalidOperationException("Signaling server returned incomplete room credentials.");

            _applyingRoomGrant = true;
            try
            {
                _roomGrant = grant;
                RoomPasswordBox.Clear();
                CreatedRoomCredentialsPanel.Visibility = create ? Visibility.Visible : Visibility.Collapsed;
                RoomEntryPanel.Visibility = create ? Visibility.Collapsed : Visibility.Visible;
                CreatedRoomLoginBox.Text = create ? request.Login : string.Empty;
                CreatedRoomPasswordBox.Text = create ? request.Password : string.Empty;
            }
            finally
            {
                _applyingRoomGrant = false;
            }
            StartButton.IsEnabled = true;
            StatusText.Text = L("RoomReady");
            ConnectionStateText.Text = L("RoomReady");
            AppendLog(create ? "Room created. Share its login and password with invited peers." : "Joined room successfully.");
            AppendLog($"Assigned Network ID: {grant.NetworkId}");
            if (_daemonProcess is not { HasExited: false })
                StartButton_Click(StartButton, new RoutedEventArgs());
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or IOException or InvalidOperationException or ArgumentException or System.Text.Json.JsonException or UriFormatException)
        {
            string detail = exception is OperationCanceledException
                ? create
                    ? "The room request timed out. The server may still have created the room; if this login is now in use, join with the same login and password instead of creating it again."
                    : "The room request timed out while the signaling server was waking up. Wait a little, then try joining again."
                : exception.Message;
            AppendLog($"Room request failed: {detail}", isError: true);
            await ShowErrorAsync(detail);
        }
        finally
        {
            _roomRequestInProgress = false;
            bool available = _daemonProcess is not { HasExited: false };
            CreateRoomButton.IsEnabled = available;
            JoinRoomButton.IsEnabled = available;
        }
    }

    private void CopyRoomLoginButton_Click(object sender, RoutedEventArgs eventArgs) => CopyRoomCredential(CreatedRoomLoginBox.Text, "Room login");

    private void CopyRoomPasswordButton_Click(object sender, RoutedEventArgs eventArgs) => CopyRoomCredential(CreatedRoomPasswordBox.Text, "Room password");

    private async void ChangeRoomButton_Click(object sender, RoutedEventArgs eventArgs)
    {
        ChangeRoomButton.IsEnabled = false;
        try
        {
            if (_daemonProcess is { HasExited: false })
            {
                await StopDaemonAsync();
                if (_daemonProcess is { HasExited: false })
                {
                    AppendLog("Room was not changed because the current network is still running.", isError: true);
                    return;
                }
            }

            if (_roomGrant is { OwnerToken.Length: > 0 } grant)
            {
                using HttpResponseMessage response = await RoomHttpClient.PostAsJsonAsync(
                    BuildRoomApiUri("/rooms/delete"), new RoomDeleteRequest(grant.NetworkId, grant.OwnerToken));
                if (!response.IsSuccessStatusCode)
                {
                    RoomApiError? apiError = await response.Content.ReadFromJsonAsync<RoomApiError>();
                    throw new InvalidOperationException(apiError?.Error ??
                        $"Signaling server could not delete the room (HTTP {(int)response.StatusCode}). Deploy the updated signaling server and try again.");
                }
                AppendLog("Room deleted from the signaling server.");
            }
            else if (_roomGrant is not null)
            {
                AppendLog("This room has no owner deletion token. Its login remains registered on the signaling server.", isError: true);
            }

            _applyingRoomGrant = true;
            try
            {
                RoomLoginBox.Clear();
                RoomPasswordBox.Clear();
                CreatedRoomLoginBox.Clear();
                CreatedRoomPasswordBox.Clear();
                _roomGrant = null;
                CreatedRoomCredentialsPanel.Visibility = Visibility.Collapsed;
                RoomEntryPanel.Visibility = Visibility.Visible;
                _chatMessages.Clear();
                StartButton.IsEnabled = false;
                StatusText.Text = L("Offline");
                ConnectionStateText.Text = L("NotConnected");
            }
            finally { _applyingRoomGrant = false; }
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or IOException or InvalidOperationException or System.Text.Json.JsonException)
        {
            AppendLog($"Could not change room: {exception.Message}", isError: true);
            await ShowErrorAsync(exception.Message);
        }
        finally { ChangeRoomButton.IsEnabled = true; }
    }

    private void CopyRoomCredential(string value, string description)
    {
        if (string.IsNullOrEmpty(value))
            return;

        try
        {
            Clipboard.SetText(value);
            AppendLog($"{description} copied to clipboard.");
        }
        catch (System.Runtime.InteropServices.ExternalException exception)
        {
            AppendLog($"Could not copy {description.ToLowerInvariant()}: {exception.Message}", isError: true);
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

    private const string EnableWintunArgument = "--enable-wintun";

    private static bool IsRunningAsAdministrator()
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        return new System.Security.Principal.WindowsPrincipal(identity)
            .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    }

    private bool TryRestartAsAdministrator()
    {
        if (_daemonProcess is { HasExited: false })
        {
            DarkMessageBox.Show(this, L("WintunStopNetwork"), L("WintunAdminTitle"), MessageBoxButton.OK, MessageBoxImage.Warning, language: _settings.Language);
            return false;
        }
        if (DarkMessageBox.Show(this, L("WintunAdminPrompt"), L("WintunAdminTitle"), MessageBoxButton.YesNo,
                MessageBoxImage.Question, language: _settings.Language) != MessageBoxResult.Yes)
            return false;

        string executable = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "AstroLan.UI.exe");
        try
        {
            Process.Start(new ProcessStartInfo(executable, EnableWintunArgument)
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = AppContext.BaseDirectory
            });
        }
        catch (System.ComponentModel.Win32Exception exception) when (exception.NativeErrorCode == 1223)
        {
            return false; // User declined the UAC prompt.
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            DarkMessageBox.Show(this, exception.Message, L("WintunAdminTitle"), MessageBoxButton.OK, MessageBoxImage.Error, language: _settings.Language);
            return false;
        }

        _allowClose = true;
        Close();
        return true;
    }

    private void TunCheckBox_Changed(object sender, RoutedEventArgs eventArgs)
    {
        if (TunCheckBox.IsChecked == true && !IsRunningAsAdministrator())
        {
            if (!TryRestartAsAdministrator())
                TunCheckBox.IsChecked = false;
            return;
        }

        bool enabled = TunCheckBox.IsChecked == true;
        TunIpBox.IsEnabled = enabled;
        PeerAddressesBox.IsEnabled = enabled;
        DiscoveryPortsBox.IsEnabled = enabled;
        AutoAddressCheckBox.IsEnabled = enabled;
        AutoAddressPanel.Opacity = enabled ? 1 : 0.55;
    }

    private void AutoAddressCheckBox_Changed(object sender, RoutedEventArgs eventArgs)
    {
        // Checked can fire while InitializeComponent is still building the panels below the checkbox.
        if (!IsInitialized || AutoAddressPanel is null || ManualAddressPanel is null)
            return;
        UpdateAddressMode();
        bool automatic = AutoAddressCheckBox.IsChecked == true;
        if (_settings.AutoVirtualAddresses == automatic)
            return;
        _settings.AutoVirtualAddresses = automatic;
        try { _settings.Save(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            AppendLog($"Could not save settings: {exception.Message}", isError: true);
        }
    }

    private void UpdateAddressMode()
    {
        bool automatic = AutoAddressCheckBox.IsChecked == true;
        AutoAddressPanel.Visibility = automatic ? Visibility.Visible : Visibility.Collapsed;
        ManualAddressPanel.Visibility = automatic ? Visibility.Collapsed : Visibility.Visible;
        bool enabled = TunCheckBox.IsChecked == true;
        AutoAddressCheckBox.IsEnabled = enabled;
        AutoAddressPanel.Opacity = enabled ? 1 : 0.55;
    }

    /// <summary>How the next daemon start finds peers: null uses the signaling room, otherwise invite codes.</summary>
    private sealed record DirectLaunch(string? NetworkId, string? Invite);

    private DirectLaunch? _directLaunch;
    private bool _directPanelOpen;

    private async void StartButton_Click(object sender, RoutedEventArgs eventArgs)
    {
        _directLaunch = null;
        await StartDaemonAsync();
    }

    private void DirectModeToggleButton_Click(object sender, RoutedEventArgs eventArgs)
    {
        _directPanelOpen = !_directPanelOpen;
        UpdateRoomCardMode();
    }

    private void UpdateRoomCardMode()
    {
        DirectPanel.Visibility = _directPanelOpen ? Visibility.Visible : Visibility.Collapsed;
        if (_directPanelOpen)
        {
            RoomEntryPanel.Visibility = Visibility.Collapsed;
            CreatedRoomCredentialsPanel.Visibility = Visibility.Collapsed;
        }
        else
        {
            bool roomCreated = CreatedRoomLoginBox.Text.Length > 0 && _roomGrant is not null;
            CreatedRoomCredentialsPanel.Visibility = roomCreated ? Visibility.Visible : Visibility.Collapsed;
            RoomEntryPanel.Visibility = roomCreated ? Visibility.Collapsed : Visibility.Visible;
        }
        JoinRoomTitleText.Text = L(_directPanelOpen ? "DirectTitle" : "JoinRoom");
        RoomHintText.Text = L(_directPanelOpen ? "DirectHint" : "RoomHint");
        RoomHintText.TextWrapping = TextWrapping.Wrap;
        DirectModeToggleButton.Content = L(_directPanelOpen ? "DirectBack" : "DirectToggle");
        UpdateDirectControls();
        UpdatePowerButton();
    }

    private void UpdateDirectControls()
    {
        bool running = _daemonProcess is { HasExited: false };
        bool directRunning = running && _directLaunch is not null;
        bool hosting = _directLaunch is { NetworkId: not null };
        CreateInviteButton.IsEnabled = !running;
        CreateInviteButton.Visibility = directRunning ? Visibility.Collapsed : Visibility.Visible;
        UseFriendCodeButton.IsEnabled = !running || directRunning;
        UseFriendCodeButton.Content = L(directRunning ? "AddFriendCode" : "ConnectWithCode");
        FriendCodeLabelText.Text = L(directRunning && hosting ? "FriendReplyCode" : "FriendCode");
        OwnInviteLabelText.Text = L(hosting ? "OwnInviteHost" : "OwnInviteGuest");
        if (!directRunning)
        {
            OwnInvitePanel.Visibility = Visibility.Collapsed;
            OwnInviteBox.Clear();
        }
        DirectModeToggleButton.IsEnabled = !running;
    }

    private async void CreateInviteButton_Click(object sender, RoutedEventArgs eventArgs)
    {
        if (_daemonProcess is { HasExited: false })
            return;
        string networkId = "d" + Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
        _directLaunch = new DirectLaunch(networkId, null);
        await StartDaemonAsync();
    }

    private async void UseFriendCodeButton_Click(object sender, RoutedEventArgs eventArgs)
    {
        string code = string.Concat(FriendCodeBox.Text.Where(static character => !char.IsWhiteSpace(character)));
        if (!code.StartsWith("ASTRO-", StringComparison.Ordinal) || code.Length is < 40 or > 4000)
        {
            await ShowErrorAsync(L("InvalidInviteCode"));
            return;
        }

        if (_daemonProcess is { HasExited: false } process)
        {
            if (_directLaunch is null)
                return;
            try
            {
                await process.StandardInput.WriteLineAsync($"PEER|{code}");
                FriendCodeBox.Clear();
            }
            catch (Exception exception) when (exception is IOException or InvalidOperationException or ObjectDisposedException)
            {
                AppendLog($"Could not pass the invite code to the network process: {exception.Message}", isError: true);
            }
            return;
        }

        _directLaunch = new DirectLaunch(null, code);
        FriendCodeBox.Clear();
        await StartDaemonAsync();
    }

    private void CopyInviteButton_Click(object sender, RoutedEventArgs eventArgs)
    {
        if (OwnInviteBox.Text.Length == 0)
            return;
        try
        {
            Clipboard.SetText(OwnInviteBox.Text);
            AppendLog(L("InviteCodeCopied"));
        }
        catch (System.Runtime.InteropServices.ExternalException exception)
        {
            AppendLog($"Could not copy the invite code: {exception.Message}", isError: true);
        }
    }

    private bool TryHandleInviteCode(string? line)
    {
        const string prefix = "Invite code: ";
        if (line is null || !line.StartsWith(prefix, StringComparison.Ordinal))
            return false;
        string code = line[prefix.Length..].Trim();
        Dispatcher.BeginInvoke(new Action(() =>
        {
            OwnInviteBox.Text = code;
            OwnInvitePanel.Visibility = Visibility.Visible;
            UpdateDirectControls();
            AppendLog(_directLaunch is { NetworkId: not null }
                ? "Invite code is ready. Copy it and send it to your friend."
                : "Reply code is ready. Copy it and send it back to your friend.");
        }));
        return true;
    }

    private async Task StartDaemonAsync()
    {
        if (_daemonProcess is { HasExited: false })
            return;

        try
        {
            ProcessStartInfo startInfo = BuildStartInfo();
            var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
            process.OutputDataReceived += (_, args) =>
            {
                if (!TryHandleInviteCode(args.Data) && !TryHandleChatMessage(args.Data) && !TryHandleChatStatus(args.Data) && !TryHandlePeerProfile(args.Data) && !TryHandlePeerAvatar(args.Data) && !TryHandlePeerLeft(args.Data) && !TryHandlePeerPing(args.Data))
                    AppendLog(args.Data);
            };
            process.ErrorDataReceived += (_, args) => AppendLog(args.Data, isError: true);
            process.Exited += (_, _) => Dispatcher.BeginInvoke(() => OnDaemonExited(process));
            if (!process.Start())
                throw new InvalidOperationException("Could not start AstroLan.Daemon.");

            _daemonProcess = process;
            _participants.Clear();
            AddOrReplaceParticipant(_settings.PeerId, _settings.Nickname, CreateAvatarSource(_settings.AvatarPngBase64));
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            SetRunning(true, "Starting");
            if (process.HasExited)
                OnDaemonExited(process);
            AppendLog("Daemon process started.");
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or System.ComponentModel.Win32Exception or ArgumentException)
        {
            SetRunning(false, "Offline");
            AppendLog($"Start failed: {exception.Message}", isError: true);
            await ShowErrorAsync(exception.Message);
        }
    }

    private ProcessStartInfo BuildStartInfo()
    {
        string daemonPath = Path.Combine(AppContext.BaseDirectory, "daemon", "AstroLan.Daemon.exe");
        if (!File.Exists(daemonPath))
            throw new FileNotFoundException("Daemon files were not copied beside the UI. Rebuild the solution.", daemonPath);

        DirectLaunch? direct = _directLaunch;
        string signal = _settings.SignalingAddress.Trim();
        if (direct is null)
        {
            if (!Uri.TryCreate(signal, UriKind.Absolute, out Uri? signalUri) || signalUri.Scheme is not ("ws" or "wss"))
                throw new ArgumentException("Enter a valid ws:// or wss:// signaling address.");
            if (_roomGrant is null)
                throw new ArgumentException("Create or join a room before starting the network.");
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = daemonPath,
            WorkingDirectory = Path.GetDirectoryName(daemonPath)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true
        };
        if (direct is not null)
        {
            // Serverless: peers are added from invite codes the users exchange themselves.
            if (direct.Invite is not null)
                Add(startInfo, "--invite", direct.Invite);
            else
            {
                startInfo.ArgumentList.Add("--direct");
                Add(startInfo, "--network", direct.NetworkId!);
            }
            startInfo.Environment.Remove("ASTROLAN_SIGNALING_TOKEN");
        }
        else
        {
            Add(startInfo, "--signal", signal);
            Add(startInfo, "--network", _roomGrant!.NetworkId);
            if (_settings.TrustNewRoomMembers)
                startInfo.ArgumentList.Add("--trust-room-members");
            startInfo.Environment["ASTROLAN_SIGNALING_TOKEN"] = _roomGrant.JoinToken;
        }
        Add(startInfo, "--peer-id", _settings.PeerId.ToString(CultureInfo.InvariantCulture));
        Add(startInfo, "--nickname", _settings.Nickname);

        foreach (string line in Lines(TrustedPeersBox.Text))
        {
            (string id, string fingerprint) = SplitPair(line, "Trusted peer must use id=fingerprint format.");
            if (!ulong.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out ulong trustedId) || trustedId == 0 ||
                fingerprint.Length != 64 || !fingerprint.All(Uri.IsHexDigit))
                throw new ArgumentException($"Invalid trusted peer entry: {line}");
            Add(startInfo, "--trust-peer", $"{trustedId}={fingerprint}");
        }

        foreach (string endpoint in SplitCsv(StunServersBox.Text))
        {
            if (!IsValidStunEndpoint(endpoint))
                throw new ArgumentException($"Invalid STUN endpoint. Use host:port or [IPv6]:port: {endpoint}");
            Add(startInfo, "--stun", endpoint);
        }

        string? avatarFile = AppSettings.WriteAvatarFile(_settings.AvatarPngBase64);
        if (avatarFile is not null)
            Add(startInfo, "--avatar-file", avatarFile);

        if (TunCheckBox.IsChecked == true && AutoAddressCheckBox.IsChecked == true)
        {
            // Every daemon derives addresses from peer IDs, so there is nothing for the user to type.
            Add(startInfo, "--tun-ip", "auto");
        }
        else if (TunCheckBox.IsChecked == true)
        {
            string tunAddress = TunIpBox.Text.Trim();
            string[] ipParts = tunAddress.Split('/', 2);
            if (ipParts.Length != 2 || !IPAddress.TryParse(ipParts[0], out IPAddress? localAddress) ||
                localAddress.AddressFamily != AddressFamily.InterNetwork || !int.TryParse(ipParts[1], out int prefix) || prefix is < 1 or > 30)
                throw new ArgumentException("Virtual address must look like 10.77.0.101/24.");
            Add(startInfo, "--tun-ip", tunAddress);
            foreach (string line in Lines(PeerAddressesBox.Text))
            {
                (string id, string address) = SplitPair(line, "Peer address must use id=IPv4 format.");
                if (!ulong.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out ulong remoteId) || remoteId == 0 ||
                    !IPAddress.TryParse(address, out IPAddress? remoteAddress) || remoteAddress.AddressFamily != AddressFamily.InterNetwork)
                    throw new ArgumentException($"Invalid peer virtual address: {line}");
                Add(startInfo, "--peer-ip", $"{remoteId}={address}");
            }
        }
        if (TunCheckBox.IsChecked == true)
        {
            foreach (string value in SplitCsv(DiscoveryPortsBox.Text))
            {
                if (!ushort.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out ushort port) || port == 0)
                    throw new ArgumentException($"Invalid game discovery UDP port: {value}");
                Add(startInfo, "--discovery-port", value);
            }
            if (!IsRunningAsAdministrator())
                AppendLog("Wintun requires this UI to run as Administrator.");
        }

        _controlPipeName = $"AstroLanUI_{Environment.ProcessId}_{Guid.NewGuid():N}";
        Add(startInfo, "--control-pipe", _controlPipeName);
        return startInfo;
    }

    private async void StopButton_Click(object sender, RoutedEventArgs eventArgs) => await StopDaemonAsync();

    private async Task StopDaemonAsync()
    {
        Process? process = _daemonProcess;
        string? pipeName = _controlPipeName;
        if (process is null || process.HasExited || pipeName is null)
            return;

        StopButton.IsEnabled = false;
        StatusText.Text = L("Stopping");
        try
        {
            await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.Out,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await pipe.ConnectAsync(timeout.Token);
            await using var writer = new StreamWriter(pipe) { AutoFlush = true };
            await writer.WriteLineAsync("STOP");
            using (var exitTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(12)))
            {
                try { await process.WaitForExitAsync(exitTimeout.Token); }
                catch (OperationCanceledException) when (!process.HasExited)
                {
                    AppendLog("Daemon did not stop in time; forcing the process to close.", isError: true);
                    try { process.Kill(entireProcessTree: true); }
                    catch (InvalidOperationException) { }
                    using var forcedExitTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await process.WaitForExitAsync(forcedExitTimeout.Token);
                }
            }
            AppendLog("Daemon stopped cleanly.");
        }
        catch (OperationCanceledException)
        {
            AppendLog("Stop request timed out. The daemon may still be cleaning up Wintun; check its process before starting again.", isError: true);
            StopButton.IsEnabled = true;
            return;
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            AppendLog($"Could not request a clean stop: {exception.Message}", isError: true);
            StopButton.IsEnabled = true;
            return;
        }
        if (ReferenceEquals(_daemonProcess, process))
            OnDaemonExited(process);
    }

    private void OnDaemonExited(Process process)
    {
        if (!ReferenceEquals(_daemonProcess, process))
            return;
        int exitCode;
        try { exitCode = process.ExitCode; }
        catch (InvalidOperationException) { exitCode = -1; }
        AppendLog($"Daemon exited with code {exitCode}.");
        _daemonProcess = null;
        _controlPipeName = null;
        process.Dispose();
        _participants.Clear();
        UpdateParticipantCount();
        SetRunning(false, "Offline");
    }

    private void PowerButton_MouseLeftButtonUp(object sender, MouseButtonEventArgs eventArgs)
    {
        if (_ringCompact)
        {
            if (StopButton.IsEnabled)
                StopButton_Click(StopButton, new RoutedEventArgs());
            return;
        }
        if (_directPanelOpen && _daemonProcess is not { HasExited: false })
        {
            CreateInviteButton_Click(CreateInviteButton, new RoutedEventArgs());
            return;
        }
        if (StartButton.IsEnabled)
        {
            StartButton_Click(StartButton, new RoutedEventArgs());
            return;
        }
        if (_roomGrant is null && _daemonProcess is not { HasExited: false })
        {
            LeftPanelScrollViewer.ScrollToTop();
            RoomLoginBox.Focus();
        }
    }

    private bool _ringCompact;

    private void SetRingCompact(bool compact)
    {
        if (_ringCompact == compact)
            return;
        _ringCompact = compact;

        const double compactScale = 0.34;
        double compactSize = PowerButton.Width * compactScale;
        double offsetX = compact ? -(ConnectionCard.ActualWidth / 2 - compactSize / 2) : 0;
        double offsetY = compact ? -(ConnectionCard.ActualHeight / 2 - compactSize / 2) : 0;
        var duration = TimeSpan.FromMilliseconds(520);
        var ease = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseInOut };

        void Animate(System.Windows.Media.Animation.IAnimatable target, DependencyProperty property, double to, TimeSpan? time = null) =>
            target.BeginAnimation(property, new System.Windows.Media.Animation.DoubleAnimation(to, time ?? duration) { EasingFunction = ease });

        Animate(PowerScale, ScaleTransform.ScaleXProperty, compact ? compactScale : 1);
        Animate(PowerScale, ScaleTransform.ScaleYProperty, compact ? compactScale : 1);
        Animate(PowerOffset, TranslateTransform.XProperty, offsetX);
        Animate(PowerOffset, TranslateTransform.YProperty, offsetY);
        Animate(PowerFullContent, OpacityProperty, compact ? 0 : 1, TimeSpan.FromMilliseconds(compact ? 180 : 450));
        Animate(PowerCompactGlyph, OpacityProperty, compact ? 1 : 0, TimeSpan.FromMilliseconds(compact ? 450 : 180));

        if (compact)
            RingSpin.BeginAnimation(RotateTransform.AngleProperty,
                new System.Windows.Media.Animation.DoubleAnimation(-90, 270, TimeSpan.FromSeconds(6))
                {
                    RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever
                });
        else
            RingSpin.BeginAnimation(RotateTransform.AngleProperty,
                new System.Windows.Media.Animation.DoubleAnimation(-90, TimeSpan.FromMilliseconds(500)) { EasingFunction = ease });
        UpdatePowerButton();
    }

    private void UpdatePowerButton()
    {
        // Keep the button opaque so the ring text underneath never shows through; dim it with a solid colour instead.
        bool active = _ringCompact || StartButton.IsEnabled || _directPanelOpen;
        PowerFill.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, active ? "Accent" : "PowerDisabledFill");
        PowerFill.Effect = active ? new System.Windows.Media.Effects.DropShadowEffect
        {
            BlurRadius = 22, ShadowDepth = 0, Opacity = 0.45, Color = (Color)FindResource("AccentGlowColor")
        } : null;
        PowerIcon.Opacity = PowerButtonText.Opacity = active ? 1 : 0.6;
        PowerButton.ToolTip = _ringCompact ? L("Stop") : null;
    }

    private void SetRunning(bool running, string status)
    {
        SetRingCompact(running);
        _pings.Clear();
        _pingRefresh.IsEnabled = running;
        UpdatePingText();
        Dispatcher.BeginInvoke(new Action(UpdateDirectControls));
        StartButton.IsEnabled = !running && _roomGrant is not null;
        StopButton.IsEnabled = running;
        CreateRoomButton.IsEnabled = !running;
        JoinRoomButton.IsEnabled = !running;
        SettingsButton.IsEnabled = !running;
        RoomLoginBox.IsReadOnly = running;
        RoomPasswordBox.IsEnabled = !running;
        ChatInputBox.IsEnabled = running;
        ChatSendButton.IsEnabled = running;
        ChatPlaceholderText.Visibility = ChatInputBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        string localizedStatus = status switch
        {
            "Offline" => L("Offline"),
            "Starting" => L("Starting"),
            "Stopping" => L("Stopping"),
            "Online" => L("Online"),
            "Connected" => L("Connected"),
            "Room ready" => L("RoomReady"),
            _ => status
        };
        StatusText.Text = localizedStatus;
        ConnectionStateText.Text = localizedStatus;
        StatusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, running ? "StatusDotOnline" : "StatusDotIdle");
    }

    private void AppendLog(string? line, bool isError = false)
    {
        if (string.IsNullOrWhiteSpace(line))
            return;
        _pendingLogLines.Enqueue($"{DateTime.Now:HH:mm:ss}  {(isError ? "! " : string.Empty)}{line}");
        if (Interlocked.Increment(ref _pendingLogCount) > 1000 && _pendingLogLines.TryDequeue(out _))
            Interlocked.Decrement(ref _pendingLogCount);
        if (Interlocked.Exchange(ref _logFlushScheduled, 1) == 0)
        {
            try { Dispatcher.BeginInvoke(new Action(FlushPendingLog)); }
            catch (InvalidOperationException) { Interlocked.Exchange(ref _logFlushScheduled, 0); }
        }
    }

    private bool TryHandlePeerAvatar(string? line)
    {
        const string prefix = "Peer avatar: ";
        if (line is null || !line.StartsWith(prefix, StringComparison.Ordinal))
            return false;
        string value = line[prefix.Length..];
        int separator = value.IndexOf('=');
        if (separator <= 0 || !ulong.TryParse(value.AsSpan(0, separator), NumberStyles.None,
                CultureInfo.InvariantCulture, out ulong peerId) || peerId == 0)
            return true;

        BitmapSource? avatar = CreateAvatarSource(value[(separator + 1)..]);
        Dispatcher.BeginInvoke(new Action(() => AddOrReplaceParticipant(peerId, $"Peer {peerId}", avatar)));
        return true;
    }

    private bool TryHandleChatMessage(string? line)
    {
        const string prefix = "Chat message: ";
        if (line is null || !line.StartsWith(prefix, StringComparison.Ordinal))
            return false;
        string[] parts = line[prefix.Length..].Split('|', 3);
        if (parts.Length != 3 || !ulong.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out ulong peerId))
            return true;
        try
        {
            string nickname = Encoding.UTF8.GetString(Convert.FromBase64String(parts[1]));
            string message = Encoding.UTF8.GetString(Convert.FromBase64String(parts[2]));
            if (!AppSettings.IsValidNickname(nickname) || message.Length is 0 or > 2000 || message.Any(static character =>
                    char.IsControl(character) && character is not ('\n' or '\r' or '\t')))
                return true;
            Dispatcher.BeginInvoke(new Action(() => AddChatMessage(nickname, message, isOwn: false)));
        }
        catch (FormatException)
        {
            AppendLog($"Received an invalid chat message from peer {peerId}.", isError: true);
        }
        return true;
    }

    private bool TryHandleChatStatus(string? line)
    {
        const string prefix = "Chat status: ";
        if (line is null || !line.StartsWith(prefix, StringComparison.Ordinal))
            return false;
        AppendLog(line, isError: true);
        Dispatcher.BeginInvoke(new Action(() => AddChatMessage(L("ChatSystemSender"), L("ChatNoConnectedPeer"), isOwn: false)));
        return true;
    }

    private async void ChatSendButton_Click(object sender, RoutedEventArgs eventArgs) => await SendChatMessageAsync();

    private void ChatInputBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs eventArgs) =>
        ChatPlaceholderText.Visibility = ChatInputBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

    private async void ChatInputBox_PreviewKeyDown(object sender, KeyEventArgs eventArgs)
    {
        if (eventArgs.Key == Key.Enter && Keyboard.Modifiers != ModifierKeys.Shift)
        {
            eventArgs.Handled = true;
            await SendChatMessageAsync();
        }
    }

    private async Task SendChatMessageAsync()
    {
        string text = ChatInputBox.Text.Trim();
        if (text.Length == 0 || text.Length > 2000 || text.Any(static character =>
                char.IsControl(character) && character is not ('\n' or '\r' or '\t')) || _daemonProcess is not { HasExited: false } process)
            return;
        byte[] payload = Encoding.UTF8.GetBytes($"{_settings.Nickname}\n{text}");
        try
        {
            if (payload.Length > 4096)
            {
                await ShowErrorAsync(L("ChatMessageTooLong"));
                return;
            }
            await process.StandardInput.WriteLineAsync($"CHAT|{Convert.ToBase64String(payload)}");
            AddChatMessage(_settings.Nickname, text, isOwn: true);
            ChatInputBox.Clear();
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or ObjectDisposedException)
        {
            AppendLog($"Could not send chat message to the network process: {exception.Message}", isError: true);
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(payload); }
    }

    private void AddChatMessage(string sender, string text, bool isOwn)
    {
        _chatMessages.Add(new ChatMessageEntry(sender, text, isOwn));
        while (_chatMessages.Count > 300)
            _chatMessages.RemoveAt(0);
        ChatMessagesScrollViewer.ScrollToEnd();
    }

    private bool TryHandlePeerProfile(string? line)
    {
        const string prefix = "Peer profile: ";
        if (line is null || !line.StartsWith(prefix, StringComparison.Ordinal))
            return false;

        string[] parts = line[prefix.Length..].Split('|', 3);
        if (parts.Length != 3 || !ulong.TryParse(parts[0], NumberStyles.None,
                CultureInfo.InvariantCulture, out ulong peerId) || peerId == 0)
            return true;

        try
        {
            string nickname = Encoding.UTF8.GetString(Convert.FromBase64String(parts[1]));
            if (!AppSettings.IsValidNickname(nickname))
                nickname = $"Peer {peerId}";
            BitmapSource? avatar = CreateAvatarSource(parts[2]);
            Dispatcher.BeginInvoke(new Action(() => AddOrReplaceParticipant(peerId, nickname, avatar)));
        }
        catch (FormatException)
        {
            AppendLog($"Peer {peerId} sent an invalid profile update.", isError: true);
        }
        return true;
    }

    private bool TryHandlePeerLeft(string? line)
    {
        const string prefix = "Peer ";
        const string suffix = " left.";
        if (line is null || !line.StartsWith(prefix, StringComparison.Ordinal) || !line.EndsWith(suffix, StringComparison.Ordinal))
            return false;
        ReadOnlySpan<char> idText = line.AsSpan(prefix.Length, line.Length - prefix.Length - suffix.Length);
        if (!ulong.TryParse(idText, NumberStyles.None, CultureInfo.InvariantCulture, out ulong peerId))
            return false;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            PeerAvatarEntry? participant = _participants.FirstOrDefault(item => item.PeerId == peerId);
            if (participant is not null)
                _participants.Remove(participant);
            if (_pings.Remove(peerId))
                UpdatePingText();
            UpdateParticipantCount();
        }));
        return true;
    }

    private void AddOrReplaceParticipant(ulong peerId, string nickname, BitmapSource? avatar)
    {
        PeerAvatarEntry? existing = _participants.FirstOrDefault(item => item.PeerId == peerId);
        if (existing is not null)
            _participants.Remove(existing);
        _participants.Add(new PeerAvatarEntry(peerId, nickname, avatar));
        UpdateParticipantCount();
    }

    private void UpdateParticipantCount()
    {
        ParticipantCountText.Text = string.Format(CultureInfo.CurrentCulture, L("RoomMembers"), _participants.Count);
        LobbyCountText.Text = _participants.Count.ToString(CultureInfo.CurrentCulture);
    }

    /// <summary>"Peer ping: id|ms", every few seconds per peer: shown beside the ring, kept out of the log.</summary>
    private bool TryHandlePeerPing(string? line)
    {
        const string prefix = "Peer ping: ";
        if (line is null || !line.StartsWith(prefix, StringComparison.Ordinal))
            return false;
        string[] parts = line[prefix.Length..].Split('|', 2);
        if (parts.Length == 2 && ulong.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out ulong peerId) &&
            int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int milliseconds))
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _pings[peerId] = (milliseconds, Stopwatch.GetTimestamp());
                UpdatePingText();
            }));
        return true;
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

    private void LeftPanelScrollViewer_ScrollChanged(object sender, System.Windows.Controls.ScrollChangedEventArgs eventArgs) =>
        UpdateLeftScrollFade();

    private void UpdateLeftScrollFade()
    {
        double viewportHeight = LeftPanelScrollViewer.ViewportHeight;
        if (viewportHeight <= 0)
            return;

        bool canScroll = LeftPanelScrollViewer.ScrollableHeight > 1;
        bool fadeTop = canScroll && LeftPanelScrollViewer.VerticalOffset > 1;
        bool fadeBottom = canScroll && LeftPanelScrollViewer.VerticalOffset < LeftPanelScrollViewer.ScrollableHeight - 1;
        if (!fadeTop && !fadeBottom)
        {
            LeftPanelScrollViewer.OpacityMask = null;
            return;
        }

        double edge = Math.Min(16 / viewportHeight, 0.12);
        var mask = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        mask.GradientStops.Add(new GradientStop(fadeTop ? Colors.Transparent : Colors.White, 0));
        mask.GradientStops.Add(new GradientStop(Colors.White, fadeTop ? edge : 0));
        mask.GradientStops.Add(new GradientStop(Colors.White, fadeBottom ? 1 - edge : 1));
        mask.GradientStops.Add(new GradientStop(fadeBottom ? Colors.Transparent : Colors.White, 1));
        LeftPanelScrollViewer.OpacityMask = mask;
    }

    private string L(string key) => Localization.Get(key, _settings.Language);

    private void ApplyLocalization()
    {
        SettingsButton.Content = $"⚙  {L("Settings")}";
        CheckUpdatesButton.Content = L("CheckUpdates");
        MinimizeWindowButton.ToolTip = L("Minimize");
        MaximizeWindowButton.ToolTip = L("Maximize");
        CloseWindowButton.ToolTip = L("Close");
        NetworkSubtitleText.Text = L("NetworkSubtitle");
        ConnectionLabelText.Text = L("Connection");
        SessionLabelText.Text = L("Lobby");
        PingLabelText.Text = L("Ping");
        JoinRoomTitleText.Text = L("JoinRoom");
        RoomHintText.Text = L("RoomHint");
        RoomLoginLabelText.Text = L("RoomLogin");
        RoomPasswordLabelText.Text = L("RoomPasswordMinimum");
        JoinRoomButton.Content = L("JoinButton");
        CreateRoomButton.Content = L("CreateRoom");
        CreatedRoomTitleText.Text = L("CreatedRoomTitle");
        ChangeRoomButton.Content = L("ChangeRoom");
        CreatedLoginLabelText.Text = L("RoomLogin");
        CreatedPasswordLabelText.Text = L("RoomPassword");
        CopyRoomLoginButton.Content = L("Copy");
        CopyRoomPasswordButton.Content = L("Copy");
        VirtualAdapterTitleText.Text = L("VirtualAdapter");
        TunCheckBox.Content = L("EnableWintun");
        AutoAddressCheckBox.Content = L("AutoAddresses");
        OwnVirtualAddressLabelText.Text = L("OwnVirtualAddress");
        AutoAddressHintText.Text = L("AutoAddressesHint");
        OwnVirtualAddressText.Text = AstroLan.Core.VirtualAddressPlan.ForPeer(_settings.PeerId).ToString();
        LocalAddressLabelText.Text = L("LocalAddress");
        PeerAddressesLabelText.Text = L("PeerAddresses");
        GamePortsLabelText.Text = L("GamePorts");
        SecurityExpander.Header = L("AdvancedSecurity");
        TrustedOnlyText.Text = L("TrustedOnly");
        TrustedPeersLabelText.Text = L("TrustedPeers");
        StunServersLabelText.Text = L("StunServers");
        RoomChatTitleText.Text = L("RoomChat");
        RoomChatSubtitleText.Text = L("PrivateParty");
        MessagingSoonText.Text = L("ChatReady");
        ChatPlaceholderText.Text = L("ChatPlaceholder");
        RoomReadyTitleText.Text = L("RoomReadyTitle");
        RoomReadyDescriptionText.Text = L("RoomReadyDescription");
        ChatUnavailableText.Text = L("ChatUnavailable");
        ConnectionActivityExpander.Header = L("ConnectionActivity");
        VerifyFingerprintsText.Text = L("VerifyFingerprints");
        StartButton.Content = L("StartNetwork");
        PowerButtonText.Text = L(_directPanelOpen ? "CreateInvite" : "StartNetwork");
        CreateInviteButton.Content = L("CreateInvite");
        CopyInviteButton.Content = L("Copy");
        UpdateRoomCardMode();
        StopButton.Content = L("Stop");
        UpdateParticipantCount();
        if (_daemonProcess is not { HasExited: false })
        {
            string current = StatusText.Text;
            StatusText.Text = current switch
            {
                "Offline" or "Не в мережі" => L("Offline"),
                "Room ready" or "Кімната готова" => L("RoomReady"),
                _ => current
            };
            ConnectionStateText.Text = StatusText.Text == L("RoomReady") ? L("RoomReady") : L("NotConnected");
        }
    }

    private void SetOwnAvatar(string? encodedAvatar)
    {
        BitmapSource? avatar = CreateAvatarSource(encodedAvatar);
        OwnAvatarImage.Source = avatar;
        OwnAvatarInitial.Visibility = avatar is null ? Visibility.Visible : Visibility.Collapsed;
    }

    private static BitmapSource? CreateAvatarSource(string? encodedAvatar)
    {
        if (string.IsNullOrWhiteSpace(encodedAvatar) || encodedAvatar.Length > 87_384)
            return null;
        try
        {
            byte[] bytes = Convert.FromBase64String(encodedAvatar);
            try
            {
                if (bytes.Length is < 24 or > 65_536 ||
                    !bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
                    !bytes.AsSpan(12, 4).SequenceEqual("IHDR"u8) ||
                    System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16, 4)) is 0 or > 128 ||
                    System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20, 4)) is 0 or > 128)
                    return null;
                using var stream = new MemoryStream(bytes, writable: false);
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.DecodePixelWidth = 48;
                image.StreamSource = stream;
                image.EndInit();
                image.Freeze();
                return image;
            }
            finally
            {
                Array.Clear(bytes);
            }
        }
        catch (Exception exception) when (exception is FormatException or IOException or InvalidOperationException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    private void FlushPendingLog()
    {
        var batch = new StringBuilder();
        bool signalingConnected = false;
        bool peerConnected = false;
        while (_pendingLogLines.TryDequeue(out string? line))
        {
            Interlocked.Decrement(ref _pendingLogCount);
            batch.AppendLine(line);
            signalingConnected |= line.Contains("Connected to signaling", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Direct mode ready", StringComparison.OrdinalIgnoreCase);
            peerConnected |= line.Contains("Secure UDP peer session established", StringComparison.OrdinalIgnoreCase);
        }

        if (batch.Length > 0)
        {
            LogBox.AppendText(batch.ToString());
            if (LogBox.LineCount > 600)
            {
                int firstLineToKeep = LogBox.LineCount - 500;
                int cutIndex = LogBox.GetCharacterIndexFromLineIndex(firstLineToKeep);
                if (cutIndex > 0)
                {
                    LogBox.Select(0, cutIndex);
                    LogBox.SelectedText = string.Empty;
                }
            }
            LogBox.ScrollToEnd();
        }

        if (signalingConnected)
        {
            StatusText.Text = L("Online");
            ConnectionStateText.Text = L("Online");
        }
        if (peerConnected)
        {
            StatusText.Text = L("Connected");
            ConnectionStateText.Text = L("Connected");
        }

        Interlocked.Exchange(ref _logFlushScheduled, 0);
        if (!_pendingLogLines.IsEmpty && Interlocked.Exchange(ref _logFlushScheduled, 1) == 0)
            Dispatcher.BeginInvoke(new Action(FlushPendingLog));
    }

    private async void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs eventArgs)
    {
        if (_allowClose || _daemonProcess is null || _daemonProcess.HasExited)
            return;
        eventArgs.Cancel = true;
        await StopDaemonAsync();
        if (_daemonProcess is null)
        {
            _allowClose = true;
            Close();
        }
    }

    private void CloseWindowButton_Click(object sender, RoutedEventArgs eventArgs) => Close();

    private void MinimizeWindowButton_Click(object sender, RoutedEventArgs eventArgs) => WindowState = WindowState.Minimized;

    private void MaximizeWindowButton_Click(object sender, RoutedEventArgs eventArgs) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private Task ShowErrorAsync(string message)
    {
        DarkMessageBox.Show(this, message, "Astro LAN", MessageBoxButton.OK, MessageBoxImage.Warning, language: _settings.Language);
        return Task.CompletedTask;
    }

    private static void Add(ProcessStartInfo startInfo, string name, string value)
    {
        startInfo.ArgumentList.Add(name);
        startInfo.ArgumentList.Add(value);
    }

    private static IEnumerable<string> Lines(string text) => text
        .Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static IEnumerable<string> SplitCsv(string text) => text
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static (string Key, string Value) SplitPair(string line, string error)
    {
        string[] parts = line.Split('=', 2);
        if (parts.Length != 2 || string.IsNullOrWhiteSpace(parts[0]) || string.IsNullOrWhiteSpace(parts[1]))
            throw new ArgumentException(error);
        return (parts[0].Trim(), parts[1].Trim());
    }

    private static bool IsValidStunEndpoint(string value)
    {
        if (IPEndPoint.TryParse(value, out _))
            return true;
        int separator = value.LastIndexOf(':');
        if (separator <= 0 || separator == value.Length - 1 || value.AsSpan(0, separator).Contains(':') ||
            !ushort.TryParse(value.AsSpan(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out ushort port) || port == 0)
            return false;
        return Uri.CheckHostName(value[..separator].Trim()) == UriHostNameType.Dns;
    }

    private sealed record RoomCredentialRequest(string Login, string Password);
    private sealed record RoomGrant(string NetworkId, string JoinToken, string? OwnerToken = null);
    private sealed record RoomDeleteRequest(string NetworkId, string OwnerToken);
    private sealed record RoomApiError(string? Error);
    private sealed record PeerAvatarEntry(ulong PeerId, string Nickname, BitmapSource? Avatar)
    {
        public string Label => Nickname;
        public string Initial => Nickname.Length == 0 ? "?" : Nickname[..1].ToUpperInvariant();
    }
    private sealed record ChatMessageEntry(string Sender, string Text, bool IsOwn);
}
