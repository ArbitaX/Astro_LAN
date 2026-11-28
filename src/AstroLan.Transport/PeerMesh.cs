using System.Collections.Concurrent;
using System.Net;
using AstroLan.Core;

namespace AstroLan.Transport;

public enum PacketForwardStatus : byte
{
    Forwarded,
    Dropped,
    PeerUnavailable
}

/// <summary>
/// Routes IPv4 TUN packets across established peer sessions. A mesh contains one direct UDP
/// session per remote peer; signaling/candidate selection is responsible for creating sessions.
/// </summary>
public sealed class PeerMesh : IAsyncDisposable
{
    private readonly object _updateGate = new();
    private readonly PeerRouteTable _routeTable;
    private readonly ConcurrentDictionary<ulong, PeerLink> _peers = new();
    private PeerLink[] _broadcastSnapshot = [];
    private int _disposed;

    public PeerMesh(PeerRouteTable routeTable) =>
        _routeTable = routeTable ?? throw new ArgumentNullException(nameof(routeTable));

    public int PeerCount => _peers.Count;

    /// <summary>Adds an established peer and its assigned virtual IPv4 address.</summary>
    public bool TryAddPeer(ulong peerId, IPAddress virtualAddress, UdpPeerSession session)
    {
        ArgumentNullException.ThrowIfNull(virtualAddress);
        ArgumentNullException.ThrowIfNull(session);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (!session.IsEstablished)
            throw new InvalidOperationException("Only an established peer session can enter the mesh.");

        uint address = Ipv4Packet.ToUInt32(virtualAddress);
        lock (_updateGate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_peers.ContainsKey(peerId) || !_routeTable.TryRegisterPeer(peerId, virtualAddress))
                return false;

            var link = new PeerLink(peerId, address, session);
            _peers[peerId] = link;
            Volatile.Write(ref _broadcastSnapshot, _peers.Values.ToArray());
            return true;
        }
    }

    /// <summary>Routes one local IPv4 packet. Discovery broadcasts fan out to current peers.</summary>
    public async ValueTask<PacketForwardStatus> ForwardLocalPacketAsync(
        ReadOnlyMemory<byte> packet,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        PacketRoute route = _routeTable.RouteOutbound(packet.Span);
        if (route.Kind == PacketRouteKind.Peer)
        {
            if (!_peers.TryGetValue(route.PeerId, out PeerLink? peer) || !peer.Session.IsEstablished)
                return PacketForwardStatus.PeerUnavailable;
            await peer.Session.SendIpPacketAsync(packet, cancellationToken).ConfigureAwait(false);
            return PacketForwardStatus.Forwarded;
        }

        if (route.Kind == PacketRouteKind.DiscoveryBroadcast)
        {
            PeerLink[] peers = Volatile.Read(ref _broadcastSnapshot);
            foreach (PeerLink peer in peers)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (peer.Session.IsEstablished)
                    await peer.Session.SendIpPacketAsync(packet, cancellationToken).ConfigureAwait(false);
            }
            return peers.Length == 0 ? PacketForwardStatus.PeerUnavailable : PacketForwardStatus.Forwarded;
        }

        return PacketForwardStatus.Dropped;
    }

    /// <summary>
    /// Validates remote source/destination addresses before injecting a packet into the local TUN.
    /// The callback's memory is valid only until it completes.
    /// </summary>
    public async ValueTask<bool> DeliverRemotePacketAsync(
        ulong peerId,
        ReadOnlyMemory<byte> packet,
        Func<ReadOnlyMemory<byte>, ValueTask> writeToTun)
    {
        ArgumentNullException.ThrowIfNull(writeToTun);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (!_peers.TryGetValue(peerId, out PeerLink? peer) ||
            !Ipv4Packet.TryParse(packet.Span, out Ipv4PacketInfo info) ||
            info.SourceAddress != peer.VirtualAddress ||
            !_routeTable.IsInVirtualSubnet(info.DestinationAddress))
            return false;

        await writeToTun(packet[..info.PacketLength]).ConfigureAwait(false);
        return true;
    }

    public async ValueTask<bool> RemovePeerAsync(ulong peerId)
    {
        PeerLink? removed;
        lock (_updateGate)
        {
            if (!_peers.TryRemove(peerId, out removed))
                return false;
            _routeTable.RemovePeer(peerId);
            Volatile.Write(ref _broadcastSnapshot, _peers.Values.ToArray());
        }

        await removed.Session.DisposeAsync().ConfigureAwait(false);
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        PeerLink[] peers;
        lock (_updateGate)
        {
            peers = _peers.Values.ToArray();
            _peers.Clear();
            Volatile.Write(ref _broadcastSnapshot, []);
            foreach (PeerLink peer in peers)
                _routeTable.RemovePeer(peer.PeerId);
        }

        foreach (PeerLink peer in peers)
            await peer.Session.DisposeAsync().ConfigureAwait(false);
    }

    private sealed record PeerLink(ulong PeerId, uint VirtualAddress, UdpPeerSession Session);
}
