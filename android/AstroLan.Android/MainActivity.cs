using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Net;
using Android.OS;
using Android.Runtime;
using Android.Views;
using Avalonia;
using AstroLan.App;
using Avalonia.Android;
using AvaloniaApp = AstroLan.App.App;

namespace AstroLan.Android;

[Application]
public sealed class AndroidApp : AvaloniaAndroidApplication<AvaloniaApp>
{
    public AndroidApp(IntPtr javaReference, JniHandleOwnership transfer) : base(javaReference, transfer) { }

    public override void OnCreate()
    {
        AvaloniaApp.Platform = new AndroidPlatform(this);
        base.OnCreate();
    }

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder) => base.CustomizeAppBuilder(builder).WithComfortaaFont();
}

[Activity(Label = "Astro LAN", Theme = "@style/AstroTheme", Icon = "@mipmap/astrolan", MainLauncher = true,
    LaunchMode = LaunchMode.SingleTop, WindowSoftInputMode = SoftInput.AdjustResize,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode |
                           ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Keyboard |
                           ConfigChanges.KeyboardHidden)]
public sealed class MainActivity : AvaloniaMainActivity
{
    private const int VpnConsentRequest = 0x4153;
    private TaskCompletionSource<bool>? _vpnConsent;

    internal static MainActivity? Current { get; private set; }

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        Current = this;
        base.OnCreate(savedInstanceState);
    }

    protected override void OnDestroy()
    {
        if (ReferenceEquals(Current, this))
            Current = null;
        base.OnDestroy();
    }

    /// <summary>Asks the user to allow Astro LAN as a VPN, once; true when allowed. Call on the UI thread.</summary>
    internal Task<bool> RequestVpnConsentAsync()
    {
        Intent? consent = VpnService.Prepare(this);
        if (consent is null)
            return Task.FromResult(true);
        _vpnConsent?.TrySetResult(false);
        _vpnConsent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        StartActivityForResult(consent, VpnConsentRequest);
        return _vpnConsent.Task;
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode == VpnConsentRequest)
            _vpnConsent?.TrySetResult(resultCode == Result.Ok);
    }
}
