using System.Diagnostics;
using System.Text;
using AstroLan.App;

namespace AstroLan.Linux.UI;

/// <summary>Runs AstroLan.Daemon as a separate process beside the app (it holds CAP_NET_ADMIN for the TUN interface).</summary>
internal sealed class ProcessDaemonSession : DaemonSession
{
    private Process? _process;

    public override bool IsRunning => _process is { HasExited: false };

    public static string DaemonPath => Path.Combine(AppContext.BaseDirectory, "daemon",
        OperatingSystem.IsWindows() ? "AstroLan.Daemon.exe" : "AstroLan.Daemon");

    protected override void StartCore(IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string?> environment)
    {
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
        foreach ((string key, string? value) in environment)
        {
            if (value is null)
                startInfo.Environment.Remove(key);
            else
                startInfo.Environment[key] = value;
        }

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, args) => HandleLine(args.Data);
        process.ErrorDataReceived += (_, args) => { if (args.Data is not null) OnLog(args.Data, isError: true); };
        process.Exited += (_, _) =>
        {
            // Exited can fire before the last output lines are read; wait for them so the view sees every line
            // (such as a missing-permission error) before it handles the exit.
            try { process.WaitForExit(); } catch (InvalidOperationException) { }
            int code;
            try { code = process.ExitCode; } catch (InvalidOperationException) { code = -1; }
            if (ReferenceEquals(_process, process))
                _process = null;
            OnExited(code);
        };
        if (!process.Start())
            throw new InvalidOperationException("Could not start the network component.");
        _process = process;
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
    }

    public override async Task SendLineAsync(string line)
    {
        Process process = _process ?? throw new InvalidOperationException("The network is not running.");
        await process.StandardInput.WriteLineAsync(line);
        await process.StandardInput.FlushAsync();
    }

    protected override async Task<bool> WaitForExitAsync(TimeSpan timeout)
    {
        Process? process = _process;
        if (process is null)
            return true;
        using var cancellation = new CancellationTokenSource(timeout);
        try
        {
            await process.WaitForExitAsync(cancellation.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    protected override void ForceStop()
    {
        try { _process?.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
    }
}
