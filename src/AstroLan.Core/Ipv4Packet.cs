using System.Buffers.Binary;
using System.Net;

namespace AstroLan.Core;

public readonly record struct Ipv4PacketInfo(
    uint SourceAddress,
    uint DestinationAddress,
    byte Protocol,
    int HeaderLength,
    int PacketLength,
    ushort FragmentField);

/// <summary>Bounds-checked helpers for IPv4 packets received from a Layer 3 TUN device.</summary>
public static class Ipv4Packet
{
    public const int MinimumHeaderLength = 20;
    public const byte UdpProtocol = 17;

    public static bool TryParse(ReadOnlySpan<byte> packet, out Ipv4PacketInfo info)
    {
        info = default;
        if (packet.Length < MinimumHeaderLength || packet[0] >> 4 != 4)
            return false;

        int headerLength = (packet[0] & 0x0F) * 4;
        if (headerLength < MinimumHeaderLength || headerLength > packet.Length)
            return false;

        int totalLength = BinaryPrimitives.ReadUInt16BigEndian(packet[2..]);
        if (totalLength < headerLength || totalLength > packet.Length)
            return false;

        info = new Ipv4PacketInfo(
            BinaryPrimitives.ReadUInt32BigEndian(packet[12..]),
            BinaryPrimitives.ReadUInt32BigEndian(packet[16..]),
            packet[9],
            headerLength,
            totalLength,
            BinaryPrimitives.ReadUInt16BigEndian(packet[6..]));
        return true;
    }

    public static bool TryGetUdpDestinationPort(ReadOnlySpan<byte> packet, in Ipv4PacketInfo info, out ushort port)
    {
        port = 0;
        if (info.Protocol != UdpProtocol || (info.FragmentField & 0x1FFF) != 0 ||
            info.PacketLength - info.HeaderLength < 8)
            return false;

        port = BinaryPrimitives.ReadUInt16BigEndian(packet[(info.HeaderLength + 2)..]);
        return true;
    }

    public static uint ToUInt32(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            throw new ArgumentException("An IPv4 address is required.", nameof(address));
        return BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes());
    }

    public static IPAddress ToAddress(uint address)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, address);
        return new IPAddress(bytes);
    }
}
