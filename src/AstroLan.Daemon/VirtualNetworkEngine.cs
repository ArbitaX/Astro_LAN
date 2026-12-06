using AstroLan.Core;
using AstroLan.Transport;
using AstroLan.Tun;

namespace AstroLan.Daemon;

public readonly record struct VirtualNetworkCounters(
    long TunnelPacketsRead,
    long PeerPacketsSent,
    long PeerPacketsReceived,
    long PacketsWrittenToTunnel,
    long DroppedPackets);

/// <summary>Connects the TUN packet queue (Wintun or /dev/net/tun) to the multi-peer IPv4 router.</summary>
public sealed class VirtualNetworkEngine
{
    private readonly ITunDevice _tunnel;
    private readonly PeerMesh _mesh;
    private long _tunnelPacketsRead;
    private long _peerPacketsSent;
    private long _peerPacketsReceived;
    private long _packetsWrittenToTunnel;
    private long _droppedPackets;
    private int _started;

    public VirtualNetworkEngine(ITunDevice tunnel, PeerMesh mesh)
    {
        _tunnel = tunnel ?? throw new ArgumentNullException(nameof(tunnel));
        _mesh = mesh ?? throw new ArgumentNullException(nameof(mesh));
    }

    public VirtualNetworkCounters Counters => new(
        Interlocked.Read(ref _tunnelPacketsRead),
        Interlocked.Read(ref _peerPacketsSent),
        Interlocked.Read(ref _peerPacketsReceived),
        Interlocked.Read(ref _packetsWrittenToTunnel),
        Interlocked.Read(ref _droppedPackets));

    /// <summary>Starts the single Wintun receive loop and routes each outgoing packet through PeerMesh.</summary>
    public Task RunAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
            throw new InvalidOperationException("Virtual network engine is already running.");
        return _tunnel.ReadPacketsAsync(HandleTunnelPacketAsync, cancellationToken);
    }

    /// <summary>Callback to pass to UdpPeerSession for authenticated inbound packets.</summary>
    public async ValueTask<bool> DeliverPeerPacketAsync(ulong peerId, ReadOnlyMemory<byte> packet)
    {
        if (await _mesh.DeliverRemotePacketAsync(peerId, packet, WritePacketToTunnelAsync).ConfigureAwait(false))
        {
            Interlocked.Increment(ref _peerPacketsReceived);
            return true;
        }

        Interlocked.Increment(ref _droppedPackets);
        return false;
    }

    private async ValueTask HandleTunnelPacketAsync(ReadOnlyMemory<byte> packet)
    {
        Interlocked.Increment(ref _tunnelPacketsRead);
        if (!Ipv4Packet.TryParse(packet.Span, out _))
        {
            Interlocked.Increment(ref _droppedPackets);
            return;
        }

        PacketForwardStatus status = await _mesh.ForwardLocalPacketAsync(packet).ConfigureAwait(false);
        if (status == PacketForwardStatus.Forwarded)
            Interlocked.Increment(ref _peerPacketsSent);
        else
            Interlocked.Increment(ref _droppedPackets);
    }

    private ValueTask WritePacketToTunnelAsync(ReadOnlyMemory<byte> packet)
    {
        if (_tunnel.TryWritePacket(packet.Span))
            Interlocked.Increment(ref _packetsWrittenToTunnel);
        else
            Interlocked.Increment(ref _droppedPackets);
        return ValueTask.CompletedTask;
    }
}
