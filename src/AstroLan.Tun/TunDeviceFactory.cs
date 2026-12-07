using System.Net;

namespace AstroLan.Tun;

/// <summary>
/// Lets the app that hosts the daemon create the virtual interface itself, where the daemon cannot open one:
/// on Android only the system VpnService hands out a TUN descriptor, after the user agreed. When set, the
/// daemon uses it instead of Wintun or /dev/net/tun.
/// </summary>
public static class TunDeviceFactory
{
    /// <summary>Creates the interface for (IPv4 address, prefix length, MTU), already up with that address.</summary>
    public static Func<IPAddress, int, int, ITunDevice>? Create { get; set; }
}
