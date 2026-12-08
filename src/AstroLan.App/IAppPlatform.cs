namespace AstroLan.App;

/// <summary>What differs between the Linux desktop app and the Android app; the head project provides it.</summary>
public interface IAppPlatform
{
    /// <summary>Called once the user interface is up (Linux registers the dock icon here).</summary>
    void OnAppStarted();

    /// <summary>A separate daemon process on Linux; the daemon inside the app on Android.</summary>
    DaemonSession CreateDaemonSession();

    /// <summary>Phone: one-column layout.</summary>
    bool IsMobile { get; }

    string UserAgent { get; }

    /// <summary>The installed version, compared with the latest release.</summary>
    Version AppVersion { get; }

    /// <summary>Localization key of the hint under the virtual network switch.</summary>
    string TunHintKey { get; }

    /// <summary>Whether a release asset installs this app (".deb"/".tar.gz" on Linux, ".apk" on Android).</summary>
    bool IsOwnPackage(string assetName);

    void OpenUrl(string url);

    /// <summary>Whether the app downloads and installs updates itself (Android); otherwise it opens the release page.</summary>
    bool CanInstallUpdates { get; }

    /// <summary>
    /// Downloads this release's package and starts installing it. False when this release has no package for it, so
    /// the release page is opened instead; errors are shown to the user and count as handled.
    /// </summary>
    Task<bool> InstallUpdateAsync(IAppHost host, IReadOnlyList<UpdateAsset> assets, Version version);

    /// <summary>Before a start with the virtual network. Android asks the user to allow the VPN; false cancels the start.</summary>
    Task<bool> PrepareVirtualNetworkAsync(IAppHost host);

    /// <summary>Whether this daemon output line means the virtual network lacks its permission.</summary>
    bool IsTunPermissionError(string line);

    /// <summary>After such an error: try to grant the permission (Linux: pkexec). True starts the network again.</summary>
    Task<bool> FixTunPermissionAsync(IAppHost host);
}

/// <summary>A file attached to a GitHub release.</summary>
public sealed record UpdateAsset(string Name, string DownloadUrl);

/// <summary>What the main view offers to the platform code.</summary>
public interface IAppHost
{
    string L(string key);
    void Log(string line, bool isError = false);
    Task ShowMessageAsync(string title, string message);
    Task<bool> AskAsync(string title, string message, string yesText, string noText);
}
