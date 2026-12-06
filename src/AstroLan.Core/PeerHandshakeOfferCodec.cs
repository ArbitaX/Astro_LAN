using System.Buffers.Binary;
using System.Security.Cryptography;

namespace AstroLan.Core;

/// <summary>Bounded, canonical binary encoding for a signed handshake offer.</summary>
public static class PeerHandshakeOfferCodec
{
    private const ushort Magic = 0x414C; // "AL"
    private const byte WireVersion = 1;
    private const byte OfferMessageType = 1;
    private const int FixedHeaderLength = 66;
    private const int MaximumPublicKeyLength = 512;
    private const int SaltLength = 32;
    private const int SignatureLength = 64;

    public const int MaximumEncodedLength = FixedHeaderLength + MaximumPublicKeyLength * 2 + SignatureLength;

    /// <summary>Encodes an offer to a fresh byte array.</summary>
    public static byte[] Encode(PeerHandshakeOffer offer)
    {
        ArgumentNullException.ThrowIfNull(offer);
        byte[] encoded = new byte[GetEncodedLength(offer)];
        Encode(offer, encoded);
        return encoded;
    }

    /// <summary>Encodes an offer into caller-owned memory and returns bytes written.</summary>
    public static int Encode(PeerHandshakeOffer offer, Span<byte> destination)
    {
        ArgumentNullException.ThrowIfNull(offer);
        ValidateOfferForEncoding(offer);

        int totalLength = GetEncodedLength(offer);
        if (destination.Length < totalLength)
            throw new ArgumentException("Destination is too small for the encoded handshake offer.", nameof(destination));

        Span<byte> target = destination[..totalLength];
        BinaryPrimitives.WriteUInt16BigEndian(target, Magic);
        target[2] = WireVersion;
        target[3] = OfferMessageType;
        BinaryPrimitives.WriteUInt64BigEndian(target[4..], offer.SenderPeerId);
        BinaryPrimitives.WriteUInt64BigEndian(target[12..], offer.ReceiverPeerId);
        BinaryPrimitives.WriteUInt64BigEndian(target[20..], offer.SessionId);
        offer.Salt.Span.CopyTo(target[28..60]);

        int identityLength = offer.IdentityPublicKey.Length;
        int ephemeralLength = offer.EphemeralPublicKey.Length;
        int signatureLength = offer.Signature.Length;
        BinaryPrimitives.WriteUInt16BigEndian(target[60..], (ushort)identityLength);
        BinaryPrimitives.WriteUInt16BigEndian(target[62..], (ushort)ephemeralLength);
        BinaryPrimitives.WriteUInt16BigEndian(target[64..], (ushort)signatureLength);

        int offset = FixedHeaderLength;
        offer.IdentityPublicKey.Span.CopyTo(target[offset..]);
        offset += identityLength;
        offer.EphemeralPublicKey.Span.CopyTo(target[offset..]);
        offset += ephemeralLength;
        offer.Signature.Span.CopyTo(target[offset..]);
        return totalLength;
    }

    /// <summary>
    /// Decodes one complete offer. Rejects unknown versions, invalid lengths, and trailing bytes.
    /// Signature verification and identity trust are performed by <see cref="PeerHandshake.Complete"/>.
    /// </summary>
    public static bool TryDecode(ReadOnlySpan<byte> encoded, out PeerHandshakeOffer? offer)
    {
        offer = null;
        if (encoded.Length < FixedHeaderLength + 1 + 1 + SignatureLength ||
            encoded.Length > MaximumEncodedLength ||
            BinaryPrimitives.ReadUInt16BigEndian(encoded) != Magic ||
            encoded[2] != WireVersion ||
            encoded[3] != OfferMessageType)
            return false;

        ulong senderPeerId = BinaryPrimitives.ReadUInt64BigEndian(encoded[4..]);
        ulong receiverPeerId = BinaryPrimitives.ReadUInt64BigEndian(encoded[12..]);
        ulong sessionId = BinaryPrimitives.ReadUInt64BigEndian(encoded[20..]);
        if (senderPeerId == receiverPeerId)
            return false;

        ushort identityLength = BinaryPrimitives.ReadUInt16BigEndian(encoded[60..]);
        ushort ephemeralLength = BinaryPrimitives.ReadUInt16BigEndian(encoded[62..]);
        ushort signatureLength = BinaryPrimitives.ReadUInt16BigEndian(encoded[64..]);
        if (identityLength is 0 or > MaximumPublicKeyLength ||
            ephemeralLength is 0 or > MaximumPublicKeyLength ||
            signatureLength != SignatureLength)
            return false;

        int expectedLength = FixedHeaderLength + identityLength + ephemeralLength + signatureLength;
        if (encoded.Length != expectedLength)
            return false;

        int offset = FixedHeaderLength;
        byte[] salt = encoded.Slice(28, SaltLength).ToArray();
        byte[] identityPublicKey = encoded.Slice(offset, identityLength).ToArray();
        offset += identityLength;
        byte[] ephemeralPublicKey = encoded.Slice(offset, ephemeralLength).ToArray();
        offset += ephemeralLength;
        byte[] signature = encoded.Slice(offset, signatureLength).ToArray();
        byte[] signingPayload = PeerHandshake.BuildSigningPayload(
            senderPeerId, receiverPeerId, sessionId, salt, identityPublicKey, ephemeralPublicKey);

        offer = new PeerHandshakeOffer(
            senderPeerId,
            receiverPeerId,
            sessionId,
            salt,
            identityPublicKey,
            ephemeralPublicKey,
            signature,
            signingPayload);
        return true;
    }

    private static int GetEncodedLength(PeerHandshakeOffer offer) =>
        checked(FixedHeaderLength + offer.IdentityPublicKey.Length + offer.EphemeralPublicKey.Length + offer.Signature.Length);

    private static void ValidateOfferForEncoding(PeerHandshakeOffer offer)
    {
        if (offer.SenderPeerId == offer.ReceiverPeerId ||
            offer.Salt.Length != SaltLength ||
            offer.IdentityPublicKey.Length is 0 or > MaximumPublicKeyLength ||
            offer.EphemeralPublicKey.Length is 0 or > MaximumPublicKeyLength ||
            offer.Signature.Length != SignatureLength)
            throw new ArgumentException("Handshake offer contains invalid fields.", nameof(offer));

        byte[] canonicalPayload = PeerHandshake.BuildSigningPayload(
            offer.SenderPeerId,
            offer.ReceiverPeerId,
            offer.SessionId,
            offer.Salt.Span,
            offer.IdentityPublicKey.Span,
            offer.EphemeralPublicKey.Span);
        bool payloadMatches = offer.SigningPayload.Span.SequenceEqual(canonicalPayload);
        CryptographicOperations.ZeroMemory(canonicalPayload);
        if (!payloadMatches)
            throw new ArgumentException("Handshake offer is not in canonical form.", nameof(offer));
    }
}
