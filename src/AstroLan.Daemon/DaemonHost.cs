namespace AstroLan.Daemon;

/// <summary>
/// For an app that runs the daemon inside its own process (Android) instead of as a separate program. Standard
/// output and error can be redirected with Console.SetOut/SetError, but Android does not support Console.SetIn, so
/// the commands come from <see cref="Input"/> instead.
/// </summary>
public static class DaemonHost
{
    /// <summary>Where CHAT|... and PEER|... commands are read; the console when null.</summary>
    public static TextReader? Input { get; set; }
}
