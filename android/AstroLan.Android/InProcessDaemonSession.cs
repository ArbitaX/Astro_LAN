using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using AstroLan.App;
using AstroLan.Daemon;

namespace AstroLan.Android;

/// <summary>
/// Runs AstroLan.Daemon inside the app: Android has no way to give a second process the network rights, and the
/// VPN interface belongs to this app. The daemon's output is redirected to the same line protocol the desktop app
/// reads from a separate process, so the rest of the app is unchanged. One daemon runs at a time (the console is
/// process-wide).
/// </summary>
internal sealed class InProcessDaemonSession : DaemonSession
{
    private Task? _run;
    private LineQueueReader? _input;
    private volatile bool _running;

    public override bool IsRunning => _running;

    protected override void StartCore(IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string?> environment)
    {
        MethodInfo entryPoint = typeof(DaemonHost).Assembly.EntryPoint
            ?? throw new InvalidOperationException("The network component has no entry point.");
        foreach ((string key, string? value) in environment)
            Environment.SetEnvironmentVariable(key, value);

        var input = new LineQueueReader();
        _input = input;
        DaemonHost.Input = input; // Android does not support Console.SetIn.
        Console.SetOut(new LineWriter(HandleLine));
        Console.SetError(new LineWriter(line => OnLog(line, isError: true)));
        string[] argv = [.. arguments];
        _running = true;
        _run = Task.Run(async () =>
        {
            int code;
            try
            {
                object? result = entryPoint.Invoke(null, [argv]);
                code = result switch
                {
                    Task<int> task => await task.ConfigureAwait(false),
                    int value => value,
                    _ => 0
                };
            }
            catch (Exception exception)
            {
                OnLog($"The network component failed: {exception.GetBaseException().Message}", isError: true);
                code = -1;
            }
            finally
            {
                input.Complete();
            }
            _running = false;
            OnExited(code);
        });
    }

    public override Task SendLineAsync(string line)
    {
        LineQueueReader input = _input ?? throw new InvalidOperationException("The network is not running.");
        input.Add(line);
        return Task.CompletedTask;
    }

    protected override async Task<bool> WaitForExitAsync(TimeSpan timeout)
    {
        Task? run = _run;
        return run is null || await Task.WhenAny(run, Task.Delay(timeout)).ConfigureAwait(false) == run;
    }

    // Inside the app there is no process to kill; closing the input is all that is left.
    protected override void ForceStop() => _input?.Complete();

    /// <summary>The daemon's standard input: lines the app sends (CHAT|..., PEER|...); null once the daemon ends.</summary>
    private sealed class LineQueueReader : TextReader
    {
        private readonly BlockingCollection<string> _lines = new();

        public void Add(string line)
        {
            if (!_lines.IsAddingCompleted)
                _lines.Add(line);
        }

        public void Complete() => _lines.CompleteAdding();

        public override string? ReadLine()
        {
            try
            {
                return _lines.Take();
            }
            catch (InvalidOperationException)
            {
                return null; // Completed: end of input.
            }
        }

        public override ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken) =>
            new(Task.Run(() =>
            {
                try
                {
                    return _lines.Take(cancellationToken);
                }
                catch (InvalidOperationException)
                {
                    return (string?)null;
                }
            }, cancellationToken));
    }

    /// <summary>The daemon's standard output or error, cut into lines.</summary>
    private sealed class LineWriter(Action<string> onLine) : TextWriter
    {
        private readonly StringBuilder _line = new();

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value)
        {
            if (value == '\n')
            {
                string line = _line.ToString().TrimEnd('\r');
                _line.Clear();
                onLine(line);
            }
            else
            {
                _line.Append(value);
            }
        }

        public override void Write(string? value)
        {
            foreach (char character in value ?? string.Empty)
                Write(character);
        }

        public override void WriteLine(string? value)
        {
            Write(value);
            Write('\n');
        }
    }
}
