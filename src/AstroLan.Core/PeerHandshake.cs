using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace AstroLan.Core;

/// <summary>
/// Creates and completes an authenticated ephemeral ECDH handshake for one peer pair.
/// The remote identity public key must come from a trusted, authenticated peer directory.
/// </summary>
public sealed class PeerHandshake : IDisposable
{
    private const byte ProtocolVersion = 1;
    private const int SaltLength = 32;
    private const int EcdsaP256SignatureLength = 64;
    private const int MaximumPublicKeyLength = 512;
    private const string OfferDomain = "AstroLan handshake offer v1";
    private const string TranscriptDomain = "AstroLan handshake transcript v1";
    private const string SaltDomain = "AstroLan handshake salt v1";

    private readonly ECDiffieHellman _ephemeralKey;
    private readonly ulong _localPeerId;
    private readonly ulong _remotePeerId;
    private readonly ulong _sessionId;
    private readonly byte[] _localSalt;
    private readonly object _gate = new();
    private bool _completed;
    private bool _disposed;

    private PeerHandshake(
        ECDiffieHellman ephemeralKey,
        ulong localPeerId,
        ulong remotePeerId,
        ulong sessionId,
        byte[] localSalt,
        PeerHandshakeOffer localOffer)
    {
        _ephemeralKey = ephemeralKey;
        _localPeerId = localPeerId;
        _remotePeerId = remotePeerId;
        _sessionId = sessionId;
        _localSalt = localSalt;
        LocalOffer = localOffer;
    }

    public PeerHandshakeOffer LocalOffer { get; }

    public static PeerHandshake Create(
        ulong localPeerId,
        ulong remotePeerId,
        ulong sessionId,
        ECDsa localIdentity)
    {
        ArgumentNullException.ThrowIfNull(localIdentity);
        if (localPeerId == remotePeerId)
            throw new ArgumentException("Local and remote peer IDs must differ.");
        if (localIdentity.KeySize != 256)
            throw new ArgumentException("Peer identity keys must use ECDSA P-256.", nameof(localIdentity));

        ECDiffieHellman ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        byte[] salt = RandomNumberGenerator.GetBytes(SaltLength);
        byte[] identityPublicKey = localIdentity.ExportSubjectPublicKeyInfo();
        byte[] ephemeralPublicKey = ephemeral.ExportSubjectPublicKeyInfo();
        byte[] payload = BuildSigningPayload(
            localPeerId, remotePeerId, sessionId, salt, identityPublicKey, ephemeralPublicKey);

        byte[] signature = localIdentity.SignData(
            payload,
            HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        if (signature.Length != EcdsaP256SignatureLength)
        {
            ephemeral.Dispose();
            CryptographicOperations.ZeroMemory(salt);
            throw new CryptographicException("The identity key produced an invalid P-256 signature length.");
        }

        var offer = new PeerHandshakeOffer(
            localPeerId, remotePeerId, sessionId, salt, identityPublicKey,
            ephemeralPublicKey, signature, payload);
        return new PeerHandshake(ephemeral, localPeerId, remotePeerId, sessionId, salt, offer);
    }

    public PeerSessionKeys Complete(
        PeerHandshakeOffer remoteOffer,
        ReadOnlySpan<byte> trustedRemoteIdentityPublicKey)
    {
        lock (_gate)
            return CompleteCore(remoteOffer, trustedRemoteIdentityPublicKey);
    }

    private PeerSessionKeys CompleteCore(
        PeerHandshakeOffer remoteOffer,
        ReadOnlySpan<byte> trustedRemoteIdentityPublicKey)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(remoteOffer);

        if (_completed)
            throw new InvalidOperationException("This handshake has already completed.");
        if (remoteOffer.SenderPeerId != _remotePeerId ||
            remoteOffer.ReceiverPeerId != _localPeerId ||
            remoteOffer.SessionId != _sessionId)
            throw new CryptographicException("Handshake peer or session identifiers do not match.");
        if (trustedRemoteIdentityPublicKey.IsEmpty ||
            !CryptographicOperations.FixedTimeEquals(
                trustedRemoteIdentityPublicKey, remoteOffer.IdentityPublicKey.Span))
            throw new CryptographicException("Remote identity key does not match the trusted peer key.");
        if (remoteOffer.Salt.Length != SaltLength ||
            remoteOffer.Signature.Length != EcdsaP256SignatureLength ||
            remoteOffer.IdentityPublicKey.Length > MaximumPublicKeyLength ||
            remoteOffer.EphemeralPublicKey.Length > MaximumPublicKeyLength)
            throw new CryptographicException("Handshake offer contains invalid field lengths.");

        using ECDsa remoteIdentity = ECDsa.Create();
        remoteIdentity.ImportSubjectPublicKeyInfo(remoteOffer.IdentityPublicKey.Span, out int identityBytesRead);
        if (identityBytesRead != remoteOffer.IdentityPublicKey.Length || remoteIdentity.KeySize != 256 ||
            !remoteIdentity.VerifyData(
                remoteOffer.SigningPayload.Span,
                remoteOffer.Signature.Span,
                HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            throw new CryptographicException("Remote handshake offer signature is invalid.");

        using ECDiffieHellman remoteEphemeral = ECDiffieHellman.Create();
        remoteEphemeral.ImportSubjectPublicKeyInfo(remoteOffer.EphemeralPublicKey.Span, out int ephemeralBytesRead);
        if (ephemeralBytesRead != remoteOffer.EphemeralPublicKey.Length || remoteEphemeral.KeySize != 256)
            throw new CryptographicException("Remote ephemeral key is not a valid P-256 public key.");

        byte[] sharedSecret = _ephemeralKey.DeriveRawSecretAgreement(remoteEphemeral.PublicKey);
        byte[] transcriptHash = BuildTranscriptHash(LocalOffer, remoteOffer);
        byte[] salt = BuildJointSalt(LocalOffer, remoteOffer);
        try
        {
            PeerSessionKeys keys = PeerSessionKeys.Derive(
                sharedSecret, salt, transcriptHash, _sessionId, _localPeerId, _remotePeerId);
            _completed = true;
            return keys;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(sharedSecret);
            CryptographicOperations.ZeroMemory(transcriptHash);
            CryptographicOperations.ZeroMemory(salt);
        }
    }

    internal static byte[] BuildSigningPayload(
        ulong senderPeerId,
        ulong receiverPeerId,
        ulong sessionId,
        ReadOnlySpan<byte> salt,
        ReadOnlySpan<byte> identityPublicKey,
        ReadOnlySpan<byte> ephemeralPublicKey)
    {
        int domainLength = Encoding.ASCII.GetByteCount(OfferDomain);
        int length = domainLength + 1 + 1 + 8 * 3 + SaltLength + 2 + identityPublicKey.Length + 2 + ephemeralPublicKey.Length;
        byte[] payload = new byte[length];
        Span<byte> target = payload;
        int offset = Encoding.ASCII.GetBytes(OfferDomain, target);
        target[offset++] = 0;
        target[offset++] = ProtocolVersion;
        BinaryPrimitives.WriteUInt64BigEndian(target[offset..], senderPeerId);
        offset += 8;
        BinaryPrimitives.WriteUInt64BigEndian(target[offset..], receiverPeerId);
        offset += 8;
        BinaryPrimitives.WriteUInt64BigEndian(target[offset..], sessionId);
        offset += 8;
        salt.CopyTo(target[offset..]);
        offset += SaltLength;
        WriteLengthPrefixed(target, ref offset, identityPublicKey);
        WriteLengthPrefixed(target, ref offset, ephemeralPublicKey);
        return payload;
    }

    private static void WriteLengthPrefixed(Span<byte> target, ref int offset, ReadOnlySpan<byte> value)
    {
        if (value.Length > ushort.MaxValue)
            throw new CryptographicException("Handshake public key is too large.");
        BinaryPrimitives.WriteUInt16BigEndian(target[offset..], (ushort)value.Length);
        offset += 2;
        value.CopyTo(target[offset..]);
        offset += value.Length;
    }

    private static byte[] BuildTranscriptHash(PeerHandshakeOffer first, PeerHandshakeOffer second)
    {
        PeerHandshakeOffer lower = first.SenderPeerId < second.SenderPeerId ? first : second;
        PeerHandshakeOffer upper = ReferenceEquals(lower, first) ? second : first;
        using var transcript = new MemoryStream();
        WriteDomain(transcript, TranscriptDomain);
        WriteOffer(transcript, lower);
        WriteOffer(transcript, upper);
        return SHA256.HashData(transcript.GetBuffer().AsSpan(0, checked((int)transcript.Length)));
    }

    private static byte[] BuildJointSalt(PeerHandshakeOffer first, PeerHandshakeOffer second)
    {
        PeerHandshakeOffer lower = first.SenderPeerId < second.SenderPeerId ? first : second;
        PeerHandshakeOffer upper = ReferenceEquals(lower, first) ? second : first;
        byte[] material = new byte[Encoding.ASCII.GetByteCount(SaltDomain) + 1 + SaltLength * 2];
        int offset = Encoding.ASCII.GetBytes(SaltDomain, material);
        material[offset++] = 0;
        lower.Salt.Span.CopyTo(material.AsSpan(offset));
        offset += SaltLength;
        upper.Salt.Span.CopyTo(material.AsSpan(offset));
        byte[] jointSalt = SHA256.HashData(material);
        CryptographicOperations.ZeroMemory(material);
        return jointSalt;
    }

    private static void WriteDomain(Stream stream, string domain)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(domain);
        stream.Write(bytes);
        stream.WriteByte(0);
    }

    private static void WriteOffer(Stream stream, PeerHandshakeOffer offer)
    {
        int payloadLength = offer.SigningPayload.Length;
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, payloadLength);
        stream.Write(length);
        stream.Write(offer.SigningPayload.Span);
        stream.Write(offer.Signature.Span);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            _ephemeralKey.Dispose();
            CryptographicOperations.ZeroMemory(_localSalt);
            _disposed = true;
        }
    }
}
