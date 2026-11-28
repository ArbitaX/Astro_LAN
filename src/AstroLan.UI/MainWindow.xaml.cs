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

namespace AstroLan.UI;

public partial class MainWindow : Window
{
    private static readonly HttpClient RoomHttpClient = new() { Timeout = TimeSpan.FromSeconds(15) };
    private AppSettings _settings = AppSettings.Load();
    private Process? _daemonProcess;
    private string? _controlPipeName;
    private RoomGrant? _roomGrant;
    private bool _allowClose;
    private bool _applyingRoomGrant;
    private readonly ConcurrentQueue<string> _pendingLogLines = new();
    private readonly ObservableCollection<PeerAvatarEntry> _participants = [];
    private int _pendingLogCount;
    private int _logFlushScheduled;

    public MainWindow()
    {
        InitializeComponent();
        DarkWindowChrome.Apply(this);
        ParticipantList.ItemsSource = _participants;
        OwnNicknameText.Text = _settings.Nickname;
        SetOwnAvatar(_settings.AvatarPngBase64);
        RoomLoginBox.TextChanged += RoomContext_Changed;
        RoomPasswordBox.PasswordChanged += RoomContext_Changed;
    }

    private void RoomContext_Changed(object sender, RoutedEventArgs eventArgs)
    {
        if (_applyingRoomGrant || _daemonProcess is { HasExited: false })
            return;
        CreatedRoomCredentialsPanel.Visibility = Visibility.Collapsed;
        CreatedRoomPasswordBox.Clear();
        _roomGrant = null;
        StartButton.IsEnabled = false;
        StatusText.Text = "Offline";
        ConnectionStateText.Text = "Not connected";
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs eventArgs)
    {
        if (_daemonProcess is { HasExited: false })
            return;

        var window = new SettingsWindow(_settings, _roomGrant?.NetworkId) { Owner = this };
        if (window.ShowDialog() != true)
            return;

        bool serverChanged = !string.Equals(_settings.SignalingAddress, window.SignalingAddress, StringComparison.OrdinalIgnoreCase);
        _settings.SignalingAddress = window.SignalingAddress;
        _settings.Nickname = window.Nickname;
        _settings.AvatarPngBase64 = window.AvatarPngBase64;
        _settings.Save();
        OwnNicknameText.Text = _settings.Nickname;
        SetOwnAvatar(_settings.AvatarPngBase64);
        if (serverChanged)
        {
            _roomGrant = null;
            ConnectionStateText.Text = "Not connected";
            StartButton.IsEnabled = false;
            StatusText.Text = "Offline";
            AppendLog("Signaling server changed. Join or create the room again.");
        }
    }

    private async void CreateRoomButton_Click(object sender, RoutedEventArgs eventArgs) => await RequestRoomAsync(create: true);
    private async void JoinRoomButton_Click(object sender, RoutedEventArgs eventArgs) => await RequestRoomAsync(create: false);

    private async Task RequestRoomAsync(bool create)
    {
        if (_daemonProcess is { HasExited: false })
            return;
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
                CreatedRoomLoginBox.Text = create ? request.Login : string.Empty;
                CreatedRoomPasswordBox.Text = create ? request.Password : string.Empty;
            }
            finally
            {
                _applyingRoomGrant = false;
            }
            StartButton.IsEnabled = true;
            StatusText.Text = "Room ready";
        ConnectionStateText.Text = "Room ready";
            AppendLog(create ? "Room created. Share its login and password with invited peers." : "Joined room successfully.");
            AppendLog($"Assigned Network ID: {grant.NetworkId}");
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or IOException or InvalidOperationException or ArgumentException or System.Text.Json.JsonException or UriFormatException)
        {
            AppendLog($"Room request failed: {exception.Message}", isError: true);
            await ShowErrorAsync(exception.Message);
        }
    }

    private void CopyRoomLoginButton_Click(object sender, RoutedEventArgs eventArgs) => CopyRoomCredential(CreatedRoomLoginBox.Text, "Room login");

    private void CopyRoomPasswordButton_Click(object sender, RoutedEventArgs eventArgs) => CopyRoomCredential(CreatedRoomPasswordBox.Text, "Room password");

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

    private void TunCheckBox_Changed(object sender, RoutedEventArgs eventArgs)
    {
        bool enabled = TunCheckBox.IsChecked == true;
        TunIpBox.IsEnabled = enabled;
        PeerAddressesBox.IsEnabled = enabled;
        DiscoveryPortsBox.IsEnabled = enabled;
    }

    private async void StartButton_Click(object sender, RoutedEventArgs eventArgs)
    {
        if (_daemonProcess is { HasExited: false })
            return;

        try
        {
            ProcessStartInfo startInfo = BuildStartInfo();
            var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
            process.OutputDataReceived += (_, args) =>
            {
                if (!TryHandlePeerProfile(args.Data) && !TryHandlePeerAvatar(args.Data) && !TryHandlePeerLeft(args.Data))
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

        string signal = _settings.SignalingAddress.Trim();
        if (!Uri.TryCreate(signal, UriKind.Absolute, out Uri? signalUri) || signalUri.Scheme is not ("ws" or "wss"))
            throw new ArgumentException("Enter a valid ws:// or wss:// signaling address.");
        if (_roomGrant is null)
            throw new ArgumentException("Create or join a room before starting the network.");

        var startInfo = new ProcessStartInfo
        {
            FileName = daemonPath,
            WorkingDirectory = Path.GetDirectoryName(daemonPath)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        Add(startInfo, "--signal", signal);
        Add(startInfo, "--network", _roomGrant.NetworkId);
        Add(startInfo, "--peer-id", _settings.PeerId.ToString(CultureInfo.InvariantCulture));
        Add(startInfo, "--nickname", _settings.Nickname);
        startInfo.Environment["ASTROLAN_SIGNALING_TOKEN"] = _roomGrant.JoinToken;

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

        if (TunCheckBox.IsChecked == true)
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
            foreach (string value in SplitCsv(DiscoveryPortsBox.Text))
            {
                if (!ushort.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out ushort port) || port == 0)
                    throw new ArgumentException($"Invalid game discovery UDP port: {value}");
                Add(startInfo, "--discovery-port", value);
            }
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
        StatusText.Text = "Stopping";
        try
        {
            await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.Out,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await pipe.ConnectAsync(timeout.Token);
            await using var writer = new StreamWriter(pipe) { AutoFlush = true };
            await writer.WriteLineAsync("STOP");
            using var exitTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            await process.WaitForExitAsync(exitTimeout.Token);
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

    private void SetRunning(bool running, string status)
    {
        StartButton.IsEnabled = !running && _roomGrant is not null;
        StopButton.IsEnabled = running;
        CreateRoomButton.IsEnabled = !running;
        JoinRoomButton.IsEnabled = !running;
        SettingsButton.IsEnabled = !running;
        RoomLoginBox.IsReadOnly = running;
        RoomPasswordBox.IsEnabled = !running;
        StatusText.Text = status;
        ConnectionStateText.Text = status;
        StatusDot.Fill = running ? new SolidColorBrush(Color.FromRgb(69, 210, 145)) : new SolidColorBrush(Color.FromRgb(119, 131, 154));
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

    private void UpdateParticipantCount() => ParticipantCountText.Text = $"ROOM MEMBERS · {_participants.Count}";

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
            signalingConnected |= line.Contains("Connected to signaling", StringComparison.OrdinalIgnoreCase);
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
            StatusText.Text = "Online";
            ConnectionStateText.Text = "Online";
        }
        if (peerConnected)
        {
            StatusText.Text = "Connected";
            ConnectionStateText.Text = "Connected";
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
        MessageBox.Show(this, message, "Astro LAN", MessageBoxButton.OK, MessageBoxImage.Warning);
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
    private sealed record RoomGrant(string NetworkId, string JoinToken);
    private sealed record RoomApiError(string? Error);
    private sealed record PeerAvatarEntry(ulong PeerId, string Nickname, BitmapSource? Avatar)
    {
        public string Label => Nickname;
        public string Initial => Nickname.Length == 0 ? "?" : Nickname[..1].ToUpperInvariant();
    }
}
