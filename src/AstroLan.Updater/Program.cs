using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;

try
{
    Dictionary<string, string> options = Parse(args);
    string package = Path.GetFullPath(options["--package"]);
    string target = Path.GetFullPath(options["--target"]).TrimEnd(Path.DirectorySeparatorChar);
    string restart = Path.GetFullPath(options["--restart"]);
    if (!int.TryParse(options["--wait-pid"], out int processId) || processId <= 0 || !File.Exists(package) || !Directory.Exists(target))
        throw new ArgumentException("Invalid update arguments or missing package/target directory.");

    try { Process.GetProcessById(processId).WaitForExit(120_000); }
    catch (ArgumentException) { }
    StopLeftoverProcesses(target);

    string stage = target + ".update-" + Guid.NewGuid().ToString("N");
    string backup = target + ".previous-" + Guid.NewGuid().ToString("N");
    Directory.CreateDirectory(stage);
    try
    {
        using (var archive = ZipFile.OpenRead(package))
        {
            long totalBytes = 0;
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                totalBytes = checked(totalBytes + entry.Length);
                if (entry.Length > 500L * 1024 * 1024 || totalBytes > 2L * 1024 * 1024 * 1024)
                    throw new InvalidDataException("Update package is larger than allowed.");
                string destination = Path.GetFullPath(Path.Combine(stage, entry.FullName));
                if (!destination.StartsWith(stage + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && destination != stage)
                    throw new InvalidDataException("Update package contains an invalid path.");
            }
            archive.ExtractToDirectory(stage);
        }

        MoveDirectoryWithRetry(target, backup);
        try { MoveDirectoryWithRetry(stage, target); }
        catch
        {
            if (Directory.Exists(backup) && !Directory.Exists(target))
                try { MoveDirectoryWithRetry(backup, target); } catch { }
            throw;
        }
        RestartApplication(restart, target);
        try { Directory.Delete(backup, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
    finally
    {
        if (Directory.Exists(stage))
        {
            try { Directory.Delete(stage, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
catch (Exception exception)
{
    string message = $"Astro LAN update failed: {exception.Message}";
    Console.Error.WriteLine(message);
    _ = NativeMethods.MessageBoxW(nint.Zero, message, "Astro LAN Update", 0x00000010);
    Environment.ExitCode = 1;
}

static void RestartApplication(string executable, string workingDirectory)
{
    using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
    bool elevated = new System.Security.Principal.WindowsPrincipal(identity)
        .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    if (elevated)
    {
        // Launch through the shell so the app gets the normal user token instead of this elevated one.
        var shell = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
        {
            UseShellExecute = false
        };
        shell.ArgumentList.Add(executable);
        Process.Start(shell);
        return;
    }

    Process.Start(new ProcessStartInfo(executable) { UseShellExecute = true, WorkingDirectory = workingDirectory });
}

// A network component left running from the install folder would keep its files locked.
static void StopLeftoverProcesses(string installFolder)
{
    string prefix = installFolder.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
    foreach (string name in new[] { "AstroLan.Daemon", "AstroLan.UI" })
    {
        foreach (Process process in Process.GetProcessesByName(name))
        {
            using (process)
            {
                try
                {
                    string? path = process.MainModule?.FileName;
                    if (path is null || !path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        continue;
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(10_000);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                {
                    // Already exited, or not ours to inspect.
                }
            }
        }
    }
}

static void MoveDirectoryWithRetry(string source, string destination)
{
    // Explorer (reading the exe icon for shortcuts) and antivirus scans briefly lock files in the folder;
    // keep retrying for about 30 seconds instead of failing the whole update.
    const int maxAttempts = 60;
    for (int attempt = 1; ; attempt++)
    {
        try
        {
            Directory.Move(source, destination);
            return;
        }
        catch (Exception ex) when (attempt < maxAttempts && ex is IOException or UnauthorizedAccessException)
        {
            Thread.Sleep(500);
        }
    }
}

static Dictionary<string, string> Parse(string[] arguments)
{
    var result = new Dictionary<string, string>(StringComparer.Ordinal);
    for (int i = 0; i + 1 < arguments.Length; i += 2)
        if (arguments[i] is "--package" or "--target" or "--wait-pid" or "--restart") result.Add(arguments[i], arguments[i + 1]);
    foreach (string required in new[] { "--package", "--target", "--wait-pid", "--restart" })
        if (!result.ContainsKey(required)) throw new ArgumentException($"Missing {required}.");
    return result;
}

internal static class NativeMethods
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern int MessageBoxW(nint hWnd, string text, string caption, uint type);
}
