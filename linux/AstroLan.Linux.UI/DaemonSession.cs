using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Text;

namespace AstroLan.Linux.UI;

/// <summary>
/// Runs AstroLan.Daemon and turns its line protocol (stdout) into events. Events are raised on background
/// threads; the window marshals them to the UI thread.
/// </summary>
internal sealed class DaemonSession
{
    private Process? _process;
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

    public bool IsRunning => _process is { HasExited: false };

    public static string DaemonPath => Path.Combine(AppContext.BaseDirectory, "daemon",
        OperatingSystem.IsWindows() ? "AstroLan.Daemon.exe" : "AstroLan.Daemon");

    public void Start(IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string?> environment)
    {
        if (IsRunning)
            throw new InvalidOperationException("The network is already running.");
        if (!File.Exists(DaemonPath))
            throw new FileNotFoundException("The network component (daemon) was not found beside the app.", DaemonPath);

        var startInfo = new ProcessStartInfo(DaemonPath)
        {
            WorkingDirectory = Path.GetDirectoryName(DaemonPath)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string argument in arguments)
            startInfo.ArgumentList.Add(argument);
        // An IDE or profiler running this app sets these for its own process. The daemon must not inherit them:
        // with CAP_NET_ADMIN it runs as a privileged (non-dumpable) process the debugger cannot attach to, so a
        // suspending diagnostic port leaves it paused at startup forever, unable to start or stop.
        foreach (string key in startInfo.Environment.Keys.Where(static key =>
                     key.StartsWith("DOTNET_DiagnosticPorts", StringComparison.OrdinalIgnoreCase) ||
                     key.StartsWith("DOTNET_DefaultDiagnosticPort", StringComparison.OrdinalIgnoreCase) ||
                     key.StartsWith("CORECLR_", StringComparison.OrdinalIgnoreCase)).ToList())
            startInfo.Environment.Remove(key);
        _controlPipeName = $"AstroLanUI_{Environment.ProcessId}_{Guid.NewGuid():N}";
        startInfo.ArgumentList.Add("--control-pipe");
        startInfo.ArgumentList.Add(_controlPipeName);
        foreach ((string key, string? value) in environment)
        {
            if (value is null)
                startInfo.Environment.Remove(key);
            else
                startInfo.Environment[key] = value;
        }

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, args) => HandleLine(args.Data);
        process.ErrorDataReceived += (_, args) => { if (args.Data is not null) Log?.Invoke(args.Data, true); };
        process.Exited += (_, _) =>
        {
            // Exited can fire before the last output lines are read; wait for them so the window sees every line
            // (such as a missing-permission error) before it handles the exit.
            try { process.WaitForExit(); } catch (InvalidOperationException) { }
            int code;
            try { code = process.ExitCode; } catch (InvalidOperationException) { code = -1; }
            if (ReferenceEquals(_process, process))
            {
                _process = null;
                _controlPipeName = null;
            }
            Exited?.Invoke(code);
        };
        if (!process.Start())
            throw new InvalidOperationException("Could not start the network component.");
        _process = process;
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
    }

    public async Task SendLineAsync(string line)
    {
        Process process = _process ?? throw new InvalidOperationException("The network is not running.");
        await process.StandardInput.WriteLineAsync(line);
        await process.StandardInput.FlushAsync();
    }

    /// <summary>Stops the network; repeated calls while a stop is in progress share it.</summary>
    public Task StopAsync()
    {
        if (_stopping is { IsCompleted: false })
            return _stopping;
        return _stopping = StopCoreAsync();
    }

    private async Task StopCoreAsync()
    {
        Process? process = _process;
        string? pipeName = _controlPipeName;
        if (process is null || process.HasExited || pipeName is null)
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
            Log?.Invoke($"Could not request a clean stop: {exception.Message}", true);
        }

        using var exitTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        try { await process.WaitForExitAsync(exitTimeout.Token); }
        catch (OperationCanceledException)
        {
            Log?.Invoke("The network did not stop in time; forcing it to close.", true);
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        }
    }

    private void HandleLine(string? line)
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
