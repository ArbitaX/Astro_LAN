namespace AstroLan.Core;

/// <summary>A signed, ephemeral key offer exchanged directly or through signaling.</summary>
public sealed class PeerHandshakeOffer
{
    private readonly byte[] _salt;
    private readonly byte[] _identityPublicKey;
    private readonly byte[] _ephemeralPublicKey;
    private readonly byte[] _signature;
    private readonly byte[] _signingPayload;

    internal PeerHandshakeOffer(
        ulong senderPeerId,
        ulong receiverPeerId,
        ulong sessionId,
        byte[] salt,
        byte[] identityPublicKey,
        byte[] ephemeralPublicKey,
        byte[] signature,
        byte[] signingPayload)
    {
        SenderPeerId = senderPeerId;
        ReceiverPeerId = receiverPeerId;
        SessionId = sessionId;
        _salt = salt;
        _identityPublicKey = identityPublicKey;
        _ephemeralPublicKey = ephemeralPublicKey;
        _signature = signature;
        _signingPayload = signingPayload;
    }

    public ulong SenderPeerId { get; }
    public ulong ReceiverPeerId { get; }
    public ulong SessionId { get; }
    public ReadOnlyMemory<byte> Salt => _salt;
    public ReadOnlyMemory<byte> IdentityPublicKey => _identityPublicKey;
    public ReadOnlyMemory<byte> EphemeralPublicKey => _ephemeralPublicKey;
    public ReadOnlyMemory<byte> Signature => _signature;

    internal ReadOnlyMemory<byte> SigningPayload => _signingPayload;
}
