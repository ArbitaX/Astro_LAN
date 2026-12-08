using Android.Content;
using AstroLan.App;
using AstroLan.Tun;
using Uri = Android.Net.Uri;

namespace AstroLan.Android;

/// <summary>Android: the daemon runs inside the app, and the virtual network is a VpnService interface.</summary>
internal sealed class AndroidPlatform(Context context) : IAppPlatform
{
    public bool IsMobile => true;
    public string UserAgent => "AstroLan-Android/1.0";
    public string TunHintKey => "TunAndroidHint";

    public Version AppVersion =>
        Version.TryParse(context.PackageManager?.GetPackageInfo(context.PackageName!, 0)?.VersionName, out Version? version)
            ? version
            : new Version(0, 0, 0);

    public void OnAppStarted() =>
        TunDeviceFactory.Create = (address, prefixLength, mtu) => AstroVpnService.CreateTunnel(context, address, prefixLength, mtu);

    public DaemonSession CreateDaemonSession() => new InProcessDaemonSession();

    public bool IsOwnPackage(string assetName) => assetName.EndsWith(".apk", StringComparison.OrdinalIgnoreCase);

    public void OpenUrl(string url)
    {
        var intent = new Intent(Intent.ActionView, Uri.Parse(url));
        intent.AddFlags(ActivityFlags.NewTask);
        context.StartActivity(intent);
    }

    public bool CanInstallUpdates => true;

    public Task<bool> InstallUpdateAsync(IAppHost host, IReadOnlyList<UpdateAsset> assets, Version version) =>
        AndroidUpdater.InstallAsync(context, host, assets, version);

    public Task<bool> PrepareVirtualNetworkAsync(IAppHost host) =>
        MainActivity.Current?.RequestVpnConsentAsync() ?? Task.FromResult(false);

    // VpnService needs no extra permission beyond the user's consent, which PrepareVirtualNetworkAsync asks for.
    public bool IsTunPermissionError(string line) => false;
    public Task<bool> FixTunPermissionAsync(IAppHost host) => Task.FromResult(false);
}
