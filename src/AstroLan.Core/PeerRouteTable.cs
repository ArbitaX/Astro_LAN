using System.Net;

namespace AstroLan.Core;

public enum PacketRouteKind : byte
{
    Drop,
    Peer,
    DiscoveryBroadcast
}

public readonly record struct PacketRoute(PacketRouteKind Kind, ulong PeerId = 0);

/// <summary>
/// Lock-free IPv4 destination lookup for the outbound TUN path, with a bounded UDP discovery
/// broadcast policy. Register one /32 virtual address per remote peer.
/// </summary>
public sealed class PeerRouteTable
{
    private readonly object _updateGate = new();
    private readonly uint _networkAddress;
    private readonly uint _networkMask;
    private readonly uint _broadcastAddress;
    private readonly HashSet<ushort> _discoveryPorts;
    private Dictionary<uint, ulong> _routes = [];
    private ulong[] _peerSnapshot = [];

    public PeerRouteTable(IPAddress networkAddress, int prefixLength, IEnumerable<ushort> discoveryUdpPorts)
    {
        ArgumentNullException.ThrowIfNull(networkAddress);
        ArgumentNullException.ThrowIfNull(discoveryUdpPorts);
        if (prefixLength is < 1 or > 30)
            throw new ArgumentOutOfRangeException(nameof(prefixLength), "IPv4 LAN prefixes must be between /1 and /30.");

        _networkMask = uint.MaxValue << (32 - prefixLength);
        _networkAddress = Ipv4Packet.ToUInt32(networkAddress);
        if ((_networkAddress & _networkMask) != _networkAddress)
            throw new ArgumentException("Network address must be aligned to the selected prefix length.", nameof(networkAddress));
        _broadcastAddress = _networkAddress | ~_networkMask;
        _discoveryPorts = discoveryUdpPorts.ToHashSet();
    }

    public bool TryRegisterPeer(ulong peerId, IPAddress virtualAddress)
    {
        ArgumentNullException.ThrowIfNull(virtualAddress);
        if (peerId == 0)
            throw new ArgumentOutOfRangeException(nameof(peerId));

        uint address = Ipv4Packet.ToUInt32(virtualAddress);
        if ((address & _networkMask) != _networkAddress || address == _networkAddress || address == _broadcastAddress)
            throw new ArgumentException("Peer address must be a usable host address in the virtual subnet.", nameof(virtualAddress));

        lock (_updateGate)
        {
            Dictionary<uint, ulong> current = Volatile.Read(ref _routes);
            if (current.ContainsKey(address) || current.Values.Contains(peerId))
                return false;

            var updated = new Dictionary<uint, ulong>(current) { [address] = peerId };
            Volatile.Write(ref _routes, updated);
            Volatile.Write(ref _peerSnapshot, updated.Values.ToArray());
            return true;
        }
    }

    public bool RemovePeer(ulong peerId)
    {
        lock (_updateGate)
        {
            Dictionary<uint, ulong> current = Volatile.Read(ref _routes);
            uint? address = null;
            foreach ((uint candidateAddress, ulong candidatePeerId) in current)
            {
                if (candidatePeerId == peerId)
                {
                    address = candidateAddress;
                    break;
                }
            }
            if (address is null)
                return false;

            var updated = new Dictionary<uint, ulong>(current);
            updated.Remove(address.Value);
            Volatile.Write(ref _routes, updated);
            Volatile.Write(ref _peerSnapshot, updated.Values.ToArray());
            return true;
        }
    }

    public PacketRoute RouteOutbound(ReadOnlySpan<byte> packet)
    {
        if (!Ipv4Packet.TryParse(packet, out Ipv4PacketInfo info))
            return new PacketRoute(PacketRouteKind.Drop);

        uint destination = info.DestinationAddress;
        Dictionary<uint, ulong> routes = Volatile.Read(ref _routes);
        if (routes.TryGetValue(destination, out ulong peerId))
            return new PacketRoute(PacketRouteKind.Peer, peerId);

        bool isBroadcast = destination == uint.MaxValue || destination == _broadcastAddress;
        if (isBroadcast && Ipv4Packet.TryGetUdpDestinationPort(packet, in info, out ushort udpPort) &&
            _discoveryPorts.Contains(udpPort))
            return new PacketRoute(PacketRouteKind.DiscoveryBroadcast);

        return new PacketRoute(PacketRouteKind.Drop);
    }

    public bool IsInVirtualSubnet(uint address) => (address & _networkMask) == _networkAddress;

    public int CopyDiscoveryTargets(Span<ulong> destination)
    {
        ulong[] peers = Volatile.Read(ref _peerSnapshot);
        if (destination.Length < peers.Length)
            throw new ArgumentException("Destination span is too small for the peer snapshot.", nameof(destination));
        peers.AsSpan().CopyTo(destination);
        return peers.Length;
    }
}
