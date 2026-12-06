using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;

namespace AstroLan.Core;

/// <summary>
/// Automatic virtual addressing: every peer gets a stable address in 10.77.0.0/16 derived from its peer ID, so
/// nobody has to type addresses and every daemon computes the same address for the same friend.
/// </summary>
public static class VirtualAddressPlan
{
    public const int PrefixLength = 16;
    public const string Network = "10.77.0.0/16";

    public static IPAddress ForPeer(ulong peerId)
    {
        Span<byte> id = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(id, peerId);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(id, hash);
        // Keep the last octet in 1..254: many games treat x.x.x.0 / x.x.x.255 as network or broadcast
        // addresses (they assume a /24), even though they are valid hosts in a /16. 256 * 254 = 65024 addresses.
        int host = (int)(BinaryPrimitives.ReadUInt32BigEndian(hash) % (256 * 254));
        return new IPAddress(new byte[] { 10, 77, (byte)(host / 254), (byte)(host % 254 + 1) });
    }
}
