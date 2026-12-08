using System.Diagnostics;
using System.Globalization;
using AstroLan.App;

namespace AstroLan.Linux.UI;

/// <summary>Linux desktop: the daemon is a separate process that needs CAP_NET_ADMIN for the virtual network.</summary>
internal sealed class LinuxPlatform : IAppPlatform
{
    public bool IsMobile => false;
    public string UserAgent => "AstroLan-Linux/1.0";
    public Version AppVersion => typeof(LinuxPlatform).Assembly.GetName().Version ?? new Version(0, 0, 0);
    public string TunHintKey => "TunLinuxHint";

    public void OnAppStarted() => DesktopIntegration.EnsureRegistered(); // Dock icon for copies run without installing.

    public DaemonSession CreateDaemonSession() => new ProcessDaemonSession();

    public bool IsOwnPackage(string assetName) =>
        assetName.EndsWith("_linux-x64.tar.gz", StringComparison.OrdinalIgnoreCase) ||
        assetName.EndsWith("_amd64.deb", StringComparison.OrdinalIgnoreCase);

    public void OpenUrl(string url) => Process.Start(new ProcessStartInfo("xdg-open", url) { UseShellExecute = false });

    // apt (.deb) or install.sh (tarball) installs updates; the app opens the release page.
    public bool CanInstallUpdates => false;
    public Task<bool> InstallUpdateAsync(IAppHost host, IReadOnlyList<UpdateAsset> assets, Version version) => Task.FromResult(false);

    public Task<bool> PrepareVirtualNetworkAsync(IAppHost host) => Task.FromResult(true);

    public bool IsTunPermissionError(string line) => line.Contains("CAP_NET_ADMIN is required", StringComparison.Ordinal);

    /// <summary>
    /// install.sh and the .deb grant CAP_NET_ADMIN to the daemon; a build run from the IDE (rebuilt each time) or a
    /// failed grant does not have it, so offer to grant it through polkit.
    /// </summary>
    public async Task<bool> FixTunPermissionAsync(IAppHost host)
    {
        string daemon = ProcessDaemonSession.DaemonPath;
        string setcap = File.Exists("/usr/sbin/setcap") ? "/usr/sbin/setcap" : "/usr/bin/setcap";
        string manual = $"sudo {setcap} cap_net_admin+ep \"{daemon}\"";
        if (!await host.AskAsync("Astro LAN", host.L("TunPermissionAsk"), host.L("Yes"), host.L("No")))
            return false;
        try
        {
            var startInfo = new ProcessStartInfo("pkexec") { UseShellExecute = false };
            startInfo.ArgumentList.Add(setcap);
            startInfo.ArgumentList.Add("cap_net_admin+ep");
            startInfo.ArgumentList.Add(daemon);
            using Process process = Process.Start(startInfo) ?? throw new InvalidOperationException("pkexec did not start.");
            await process.WaitForExitAsync();
            if (process.ExitCode == 0)
            {
                host.Log("Virtual network permission granted.");
                return true;
            }
            host.Log($"Granting the virtual network permission failed (pkexec exit code {process.ExitCode}).", isError: true);
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            host.Log($"Could not run pkexec: {exception.Message}", isError: true);
        }
        await host.ShowMessageAsync("Astro LAN", string.Format(CultureInfo.CurrentCulture, host.L("TunPermissionFailed"), manual));
        return false;
    }
}
