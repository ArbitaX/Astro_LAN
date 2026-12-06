using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace AstroLan.Core;

/// <summary>
/// Derives and owns directional traffic keys for one authenticated peer session.
/// The caller must authenticate the key exchange and transcript before using this schedule.
/// </summary>
public sealed class PeerSessionKeys : IDisposable
{
    private const int KeyLength = 32;
    private const int NoncePrefixLength = 4;
    private const int MaterialLength = KeyLength + NoncePrefixLength;
    private const int TranscriptHashLength = 32;
    private const string Domain = "AstroLan traffic v1";

    private readonly byte[] _sendMaterial;
    private readonly byte[] _receiveMaterial;
    private readonly object _gate = new();
    private bool _disposed;

    private PeerSessionKeys(
        ulong sessionId,
        ulong localPeerId,
        ulong remotePeerId,
        byte[] sendMaterial,
        byte[] receiveMaterial)
    {
        SessionId = sessionId;
        LocalPeerId = localPeerId;
        RemotePeerId = remotePeerId;
        _sendMaterial = sendMaterial;
        _receiveMaterial = receiveMaterial;
    }

    public ulong SessionId { get; }
    public ulong LocalPeerId { get; }
    public ulong RemotePeerId { get; }

    /// <summary>
    /// Derives send and receive material from an ECDH shared secret. transcriptHash must be
    /// SHA-256 over the canonical, authenticated handshake transcript shared by both peers.
    /// </summary>
    public static PeerSessionKeys Derive(
        ReadOnlySpan<byte> sharedSecret,
        ReadOnlySpan<byte> salt,
        ReadOnlySpan<byte> transcriptHash,
        ulong sessionId,
        ulong localPeerId,
        ulong remotePeerId)
    {
        if (sharedSecret.Length < 32)
            throw new ArgumentException("The shared secret must contain at least 32 bytes.", nameof(sharedSecret));
        if (salt.Length < 16)
            throw new ArgumentException("Use at least 16 bytes of fresh handshake salt.", nameof(salt));
        if (transcriptHash.Length != TranscriptHashLength)
            throw new ArgumentException("The transcript hash must be 32 bytes (SHA-256).", nameof(transcriptHash));
        if (localPeerId == remotePeerId)
            throw new ArgumentException("Local and remote peer IDs must differ.");

        Span<byte> firstToSecond = stackalloc byte[MaterialLength];
        Span<byte> secondToFirst = stackalloc byte[MaterialLength];
        DeriveDirection(sharedSecret, salt, transcriptHash, sessionId,
            Math.Min(localPeerId, remotePeerId), Math.Max(localPeerId, remotePeerId), firstToSecond);
        DeriveDirection(sharedSecret, salt, transcriptHash, sessionId,
            Math.Max(localPeerId, remotePeerId), Math.Min(localPeerId, remotePeerId), secondToFirst);

        byte[] sendMaterial = (localPeerId < remotePeerId ? firstToSecond : secondToFirst).ToArray();
        byte[] receiveMaterial = (localPeerId < remotePeerId ? secondToFirst : firstToSecond).ToArray();
        CryptographicOperations.ZeroMemory(firstToSecond);
        CryptographicOperations.ZeroMemory(secondToFirst);

        return new PeerSessionKeys(sessionId, localPeerId, remotePeerId, sendMaterial, receiveMaterial);
    }

    public SecureDatagramProtector CreateProtector()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return new SecureDatagramProtector(
                _sendMaterial.AsSpan(0, KeyLength),
                _sendMaterial.AsSpan(KeyLength, NoncePrefixLength),
                _receiveMaterial.AsSpan(0, KeyLength),
                _receiveMaterial.AsSpan(KeyLength, NoncePrefixLength),
                SessionId,
                LocalPeerId,
                RemotePeerId);
        }
    }

    private static void DeriveDirection(
        ReadOnlySpan<byte> sharedSecret,
        ReadOnlySpan<byte> salt,
        ReadOnlySpan<byte> transcriptHash,
        ulong sessionId,
        ulong senderId,
        ulong receiverId,
        Span<byte> output)
    {
        byte[] info = new byte[Encoding.ASCII.GetByteCount(Domain) + 1 + 8 + 8 + 8 + TranscriptHashLength];
        int offset = Encoding.ASCII.GetBytes(Domain, info);
        info[offset++] = 0;
        BinaryPrimitives.WriteUInt64BigEndian(info.AsSpan(offset), sessionId);
        offset += 8;
        BinaryPrimitives.WriteUInt64BigEndian(info.AsSpan(offset), senderId);
        offset += 8;
        BinaryPrimitives.WriteUInt64BigEndian(info.AsSpan(offset), receiverId);
        offset += 8;
        transcriptHash.CopyTo(info.AsSpan(offset));

        HKDF.DeriveKey(HashAlgorithmName.SHA256, sharedSecret, output, salt, info);
        CryptographicOperations.ZeroMemory(info);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            CryptographicOperations.ZeroMemory(_sendMaterial);
            CryptographicOperations.ZeroMemory(_receiveMaterial);
            _disposed = true;
        }
    }
}
