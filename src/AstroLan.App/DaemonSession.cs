using System.Globalization;
using System.IO.Pipes;
using System.Text;

namespace AstroLan.App;

/// <summary>
/// Runs AstroLan.Daemon and turns its line protocol (standard output) into events. How the daemon runs is up to the
/// platform: a separate process on Linux, inside the app on Android. Events are raised on background threads; the
/// view marshals them to the UI thread.
/// </summary>
public abstract class DaemonSession
{
    private string? _controlPipeName;
    private Task? _stopping;

    public event Action<string, bool>? Log;
    public event Action<string>? InviteCode;
    public event Action<ulong, string, string>? ChatMessage;
    public event Action? ChatNotDelivered;
    public event Action<ulong, string, string?>? PeerProfile;
    public event Action<ulong>? PeerLeft;
    public event Action<ulong, int>? PeerPing;
    public event Action? Online;
    public event Action? PeerConnected;
    public event Action<int>? Exited;

    public abstract bool IsRunning { get; }

    /// <summary>Starts the daemon with these arguments; a control pipe for a clean stop is added.</summary>
    public void Start(IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string?> environment)
    {
        if (IsRunning)
            throw new InvalidOperationException("The network is already running.");
        _controlPipeName = $"AstroLanUI_{Environment.ProcessId}_{Guid.NewGuid():N}";
        StartCore([.. arguments, "--control-pipe", _controlPipeName], environment);
    }

    protected abstract void StartCore(IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string?> environment);

    /// <summary>Writes one command line (CHAT|..., PEER|...) to the daemon's standard input.</summary>
    public abstract Task SendLineAsync(string line);

    /// <summary>Waits for the daemon to end; false when it did not end in time.</summary>
    protected abstract Task<bool> WaitForExitAsync(TimeSpan timeout);

    /// <summary>Ends a daemon that ignored the stop request.</summary>
    protected abstract void ForceStop();

    /// <summary>Stops the network; repeated calls while a stop is in progress share it.</summary>
    public Task StopAsync()
    {
        if (_stopping is { IsCompleted: false })
            return _stopping;
        return _stopping = StopCoreAsync();
    }

    private async Task StopCoreAsync()
    {
        string? pipeName = _controlPipeName;
        if (!IsRunning || pipeName is null)
            return;
        try
        {
            await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.Out,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await pipe.ConnectAsync(timeout.Token);
            await using var writer = new StreamWriter(pipe) { AutoFlush = true };
            await writer.WriteLineAsync("STOP");
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException or TimeoutException)
        {
            OnLog($"Could not request a clean stop: {exception.Message}", isError: true);
        }

        if (!await WaitForExitAsync(TimeSpan.FromSeconds(12)))
        {
            OnLog("The network did not stop in time; forcing it to close.", isError: true);
            ForceStop();
        }
    }

    /// <summary>Called by the platform once the daemon has ended and all its output was handled.</summary>
    protected void OnExited(int code)
    {
        _controlPipeName = null;
        Exited?.Invoke(code);
    }

    protected void OnLog(string line, bool isError) => Log?.Invoke(line, isError);

    /// <summary>Handles one line of the daemon's standard output.</summary>
    protected void HandleLine(string? line)
    {
        if (line is null)
            return;
        if (TryPrefix(line, "Invite code: ", out string invite))
        {
            InviteCode?.Invoke(invite.Trim());
            return;
        }
        if (TryPrefix(line, "Chat message: ", out string chat))
        {
            string[] parts = chat.Split('|', 3);
            if (parts.Length == 3 && ulong.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out ulong peerId) &&
                TryDecode(parts[1], out string nickname) && TryDecode(parts[2], out string text) && text.Length is > 0 and <= 2000)
                ChatMessage?.Invoke(peerId, nickname, text);
            return;
        }
        if (line.StartsWith("Chat status: ", StringComparison.Ordinal))
        {
            Log?.Invoke(line, true);
            ChatNotDelivered?.Invoke();
            return;
        }
        if (TryPrefix(line, "Peer ping: ", out string ping))
        {
            // Every few seconds per peer: keep it out of the activity log.
            string[] parts = ping.Split('|', 2);
            if (parts.Length == 2 && ulong.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out ulong peerId) &&
                int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int milliseconds))
                PeerPing?.Invoke(peerId, milliseconds);
            return;
        }
        if (TryPrefix(line, "Peer profile: ", out string profile))
        {
            string[] parts = profile.Split('|', 3);
            if (parts.Length == 3 && ulong.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out ulong peerId) &&
                peerId != 0 && TryDecode(parts[1], out string nickname))
                PeerProfile?.Invoke(peerId, nickname, parts[2].Length > 0 ? parts[2] : null);
            return;
        }
        if (line.StartsWith("Peer ", StringComparison.Ordinal) && line.EndsWith(" left.", StringComparison.Ordinal) &&
            ulong.TryParse(line.AsSpan(5, line.Length - 5 - 6), NumberStyles.None, CultureInfo.InvariantCulture, out ulong leftId))
        {
            PeerLeft?.Invoke(leftId);
            Log?.Invoke(line, false);
            return;
        }

        if (line.Contains("Connected to signaling", StringComparison.Ordinal) || line.Contains("Direct mode ready", StringComparison.Ordinal))
            Online?.Invoke();
        if (line.Contains("Secure UDP peer session established", StringComparison.Ordinal))
            PeerConnected?.Invoke();
        Log?.Invoke(line, false);
    }

    private static bool TryPrefix(string line, string prefix, out string rest)
    {
        bool matches = line.StartsWith(prefix, StringComparison.Ordinal);
        rest = matches ? line[prefix.Length..] : string.Empty;
        return matches;
    }

    private static bool TryDecode(string base64, out string text)
    {
        try
        {
            text = Encoding.UTF8.GetString(Convert.FromBase64String(base64));
            return true;
        }
        catch (FormatException)
        {
            text = string.Empty;
            return false;
        }
    }
}
