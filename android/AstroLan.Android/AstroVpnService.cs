using System.Net;
using Android.App;
using Android.Content;
using Android.Net;
using Android.OS;
using AstroLan.Core;
using AstroLan.Tun;

namespace AstroLan.Android;

/// <summary>
/// The virtual network on Android. Only VpnService may create a TUN interface for an app; it routes just the
/// 10.77.0.0/16 network to Astro LAN and leaves the rest of the internet alone.
/// </summary>
[Service(Label = "Astro LAN", Permission = "android.permission.BIND_VPN_SERVICE", Exported = false)]
[IntentFilter(["android.net.VpnService"])]
public sealed class AstroVpnService : VpnService
{
    private static readonly object Gate = new();
    private static TaskCompletionSource<AstroVpnService> s_started = NewStartSignal();
    private static AstroVpnService? s_current;

    public override void OnCreate()
    {
        base.OnCreate();
        lock (Gate)
        {
            s_current = this;
            s_started.TrySetResult(this);
        }
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId) =>
        StartCommandResult.NotSticky;

    public override void OnDestroy()
    {
        lock (Gate)
        {
            if (ReferenceEquals(s_current, this))
            {
                s_current = null;
                s_started = NewStartSignal();
            }
        }
        base.OnDestroy();
    }

    /// <summary>
    /// Creates the interface for the daemon (called on a background thread). The user must have allowed the VPN
    /// before (MainActivity.RequestVpnConsentAsync).
    /// </summary>
    internal static ITunDevice CreateTunnel(Context context, IPAddress address, int prefixLength, int mtu)
    {
        AstroVpnService service = StartService(context);
        uint mask = uint.MaxValue << (32 - prefixLength);
        IPAddress network = Ipv4Packet.ToAddress(Ipv4Packet.ToUInt32(address) & mask);

        using var builder = new Builder(service);
        builder.SetSession("Astro LAN");
        builder.AddAddress(address.ToString(), prefixLength);
        builder.AddRoute(network.ToString(), prefixLength);
        builder.SetMtu(mtu);
        builder.SetBlocking(true);
        // The daemon's own UDP traffic to friends must never loop back into the VPN.
        builder.AddDisallowedApplication(context.PackageName!);
        ParcelFileDescriptor descriptor = builder.Establish()
            ?? throw new IOException("Android did not allow the VPN. Start the network again and allow Astro LAN in the request.");
        int fd = descriptor.DetachFd();
        descriptor.Dispose();
        return new VpnTunDevice(LinuxTunDevice.FromDescriptor(fd, "astrolan"), service);
    }

    private static AstroVpnService StartService(Context context)
    {
        Task<AstroVpnService> started;
        lock (Gate)
        {
            if (s_current is not null)
                return s_current;
            started = s_started.Task;
        }
        context.StartService(new Intent(context, typeof(AstroVpnService)));
        if (!started.Wait(TimeSpan.FromSeconds(10)))
            throw new IOException("The Astro LAN VPN service did not start.");
        return started.Result;
    }

    private static TaskCompletionSource<AstroVpnService> NewStartSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The VPN interface; closing it also stops the service, which removes the VPN icon.</summary>
    private sealed class VpnTunDevice(LinuxTunDevice inner, AstroVpnService service) : ITunDevice
    {
        public Task ReadPacketsAsync(Func<ReadOnlyMemory<byte>, ValueTask> onPacket, CancellationToken cancellationToken = default) =>
            inner.ReadPacketsAsync(onPacket, cancellationToken);

        public bool TryWritePacket(ReadOnlySpan<byte> packet) => inner.TryWritePacket(packet);

        public async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync().ConfigureAwait(false);
            service.StopSelf();
        }
    }
}
