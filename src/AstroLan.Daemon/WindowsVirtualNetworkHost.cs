using System.Net;
using AstroLan.Core;
using AstroLan.Transport;
using AstroLan.Tun;

namespace AstroLan.Daemon;

/// <summary>
/// Owns the Windows Wintun adapter, temporary IPv4 interface address, route table and peer mesh.
/// Callers add authenticated UDP peer sessions after candidate selection and key verification.
/// </summary>
public sealed class WindowsVirtualNetworkHost : IAsyncDisposable
{
    private readonly WintunDevice _tunnel;
    private readonly WindowsTunAddressLease _addressLease;
    private readonly PeerMesh _mesh;
    private readonly VirtualNetworkEngine _engine;
    private readonly uint _localVirtualAddress;
    private int _disposed;

    private WindowsVirtualNetworkHost(
        WintunDevice tunnel,
        WindowsTunAddressLease addressLease,
        PeerMesh mesh,
        VirtualNetworkEngine engine,
        uint localVirtualAddress)
    {
        _tunnel = tunnel;
        _addressLease = addressLease;
        _mesh = mesh;
        _engine = engine;
        _localVirtualAddress = localVirtualAddress;
    }

    public PeerMesh Mesh => _mesh;
    public VirtualNetworkCounters Counters => _engine.Counters;

    /// <summary>
    /// Creates the Windows virtual interface. The process must be elevated. A connected route
    /// for the virtual prefix is installed by Windows; no default gateway is configured.
    /// </summary>
    public static async Task<WindowsVirtualNetworkHost> StartAsync(
        string adapterName,
        IPAddress localVirtualAddress,
        int prefixLength,
        IEnumerable<ushort> discoveryUdpPorts,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(adapterName);
        ArgumentNullException.ThrowIfNull(localVirtualAddress);
        ArgumentNullException.ThrowIfNull(discoveryUdpPorts);
        if (localVirtualAddress.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            throw new ArgumentException("The current virtual network host supports IPv4 only.", nameof(localVirtualAddress));
        if (prefixLength is < 1 or > 30)
            throw new ArgumentOutOfRangeException(nameof(prefixLength));

        ushort[] discoveryPorts = discoveryUdpPorts.Distinct().ToArray();
        WintunDevice? tunnel = null;
        WindowsTunAddressLease? addressLease = null;
        PeerMesh? mesh = null;
        try
        {
            tunnel = WintunDevice.OpenBundled(adapterName);
            addressLease = await WindowsTunAddressLease.AssignIpv4Async(
                adapterName, localVirtualAddress, prefixLength, cancellationToken).ConfigureAwait(false);

            uint addressValue = Ipv4Packet.ToUInt32(localVirtualAddress);
            uint mask = uint.MaxValue << (32 - prefixLength);
            IPAddress networkAddress = Ipv4Packet.ToAddress(addressValue & mask);
            var routeTable = new PeerRouteTable(networkAddress, prefixLength, discoveryPorts);
            mesh = new PeerMesh(routeTable);
            var engine = new VirtualNetworkEngine(tunnel, mesh);
            return new WindowsVirtualNetworkHost(
                tunnel, addressLease, mesh, engine, Ipv4Packet.ToUInt32(localVirtualAddress));
        }
        catch
        {
            try
            {
                if (mesh is not null)
                    await mesh.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    if (addressLease is not null)
                        await addressLease.DisposeAsync().ConfigureAwait(false);
                }
                finally
                {
                    if (tunnel is not null)
                        await tunnel.DisposeAsync().ConfigureAwait(false);
                }
            }
            throw;
        }
    }

    public Task RunAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _engine.RunAsync(cancellationToken);
    }

    public bool TryAddEstablishedPeer(ulong peerId, IPAddress virtualAddress, UdpPeerSession session)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(virtualAddress);
        if (Ipv4Packet.ToUInt32(virtualAddress) == _localVirtualAddress)
            throw new ArgumentException("A remote peer cannot use this host's virtual IPv4 address.", nameof(virtualAddress));
        return _mesh.TryAddPeer(peerId, virtualAddress, session);
    }

    /// <summary>Creates the inbound packet callback for a peer's UdpPeerSession.</summary>
    public Func<ReadOnlyMemory<byte>, ValueTask> CreatePeerPacketHandler(ulong peerId) =>
        async packet => { await _engine.DeliverPeerPacketAsync(peerId, packet).ConfigureAwait(false); };

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try
        {
            await _mesh.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            try
            {
                await _addressLease.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                await _tunnel.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
