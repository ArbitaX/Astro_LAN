using System.Buffers.Binary;
using System.Security.Cryptography;

namespace AstroLan.Core;

/// <summary>
/// Protects packets for one sender-to-receiver direction. Construct the sender and receiver
/// instances with the same directional key and nonce prefix, and with matching sender IDs.
/// Use a different key and prefix for the reverse direction.
/// </summary>
public sealed class SecureDatagramProtector : IDisposable
{
    private const ushort Magic = 0x414C; // "AL"
    private const byte Version = 1;
    private const int HeaderLength = 28;
    private const int NonceLength = 12;
    private const int TagLength = 16;
    private const long MaximumSequence = long.MaxValue;

    private readonly ChaCha20Poly1305 _sendCipher;
    private readonly ChaCha20Poly1305 _receiveCipher;
    private readonly object _sendGate = new();
    private readonly object _receiveGate = new();
    private readonly byte[] _sendNoncePrefix;
    private readonly byte[] _receiveNoncePrefix;
    private readonly ulong _sessionId;
    private readonly ulong _senderId;
    private readonly ulong _expectedSenderId;
    private readonly ReplayWindow _replayWindow = new();
    private long _sendSequence;
    private bool _disposed;

    public SecureDatagramProtector(
        ReadOnlySpan<byte> sendKey,
        ReadOnlySpan<byte> sendNoncePrefix,
        ReadOnlySpan<byte> receiveKey,
        ReadOnlySpan<byte> receiveNoncePrefix,
        ulong sessionId,
        ulong localPeerId,
        ulong remotePeerId)
    {
        if (sendKey.Length != 32)
            throw new ArgumentException("ChaCha20-Poly1305 requires a 32-byte send key.", nameof(sendKey));
        if (receiveKey.Length != 32)
            throw new ArgumentException("ChaCha20-Poly1305 requires a 32-byte receive key.", nameof(receiveKey));
        if (sendNoncePrefix.Length != 4)
            throw new ArgumentException("The send nonce prefix must be 4 bytes.", nameof(sendNoncePrefix));
        if (receiveNoncePrefix.Length != 4)
            throw new ArgumentException("The receive nonce prefix must be 4 bytes.", nameof(receiveNoncePrefix));
        if (localPeerId == remotePeerId)
            throw new ArgumentException("Local and remote peer IDs must differ.");

        _sendCipher = new ChaCha20Poly1305(sendKey);
        _receiveCipher = new ChaCha20Poly1305(receiveKey);
        _sendNoncePrefix = sendNoncePrefix.ToArray();
        _receiveNoncePrefix = receiveNoncePrefix.ToArray();
        _sessionId = sessionId;
        _senderId = localPeerId;
        _expectedSenderId = remotePeerId;
    }

    public const int Overhead = HeaderLength + TagLength;

    /// <summary>Encrypts one IP packet into destination and returns the datagram length.</summary>
    public int Protect(ReadOnlySpan<byte> ipPacket, Span<byte> destination)
    {
        lock (_sendGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (ipPacket.IsEmpty)
                throw new ArgumentException("An IP packet cannot be empty.", nameof(ipPacket));
            if (destination.Length < ipPacket.Length + Overhead)
                throw new ArgumentException("Destination is too small for the protected datagram.", nameof(destination));

            long sequence = Interlocked.Increment(ref _sendSequence);
            if (sequence <= 0 || sequence > MaximumSequence)
                throw new CryptographicException("Sequence space exhausted; establish a new session before sending more packets.");

            Span<byte> header = destination[..HeaderLength];
            BinaryPrimitives.WriteUInt16BigEndian(header, Magic);
            header[2] = Version;
            header[3] = 0; // Reserved flags; reject nonzero values until negotiated.
            BinaryPrimitives.WriteUInt64BigEndian(header[4..], _sessionId);
            BinaryPrimitives.WriteUInt64BigEndian(header[12..], _senderId);
            BinaryPrimitives.WriteUInt64BigEndian(header[20..], (ulong)sequence);

            Span<byte> nonce = stackalloc byte[NonceLength];
            BuildNonce(_sendNoncePrefix, (ulong)sequence, nonce);
            Span<byte> ciphertext = destination.Slice(HeaderLength, ipPacket.Length);
            Span<byte> tag = destination.Slice(HeaderLength + ipPacket.Length, TagLength);
            _sendCipher.Encrypt(nonce, ipPacket, ciphertext, tag, header);
            return ipPacket.Length + Overhead;
        }
    }

    /// <summary>
    /// Authenticates and decrypts a datagram. Returns false for malformed, unauthenticated,
    /// wrong-session, wrong-sender, or replayed datagrams.
    /// </summary>
    public bool TryUnprotect(ReadOnlySpan<byte> datagram, Span<byte> destination, out int plaintextLength)
    {
        lock (_receiveGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            plaintextLength = 0;
            if (datagram.Length < Overhead + 1)
                return false;

            ReadOnlySpan<byte> header = datagram[..HeaderLength];
            if (BinaryPrimitives.ReadUInt16BigEndian(header) != Magic ||
                header[2] != Version || header[3] != 0 ||
                BinaryPrimitives.ReadUInt64BigEndian(header[4..]) != _sessionId ||
                BinaryPrimitives.ReadUInt64BigEndian(header[12..]) != _expectedSenderId)
                return false;

            ulong sequence = BinaryPrimitives.ReadUInt64BigEndian(header[20..]);
            if (sequence == 0 || sequence > MaximumSequence)
                return false;

            int encryptedLength = datagram.Length - Overhead;
            if (destination.Length < encryptedLength)
                return false;

            Span<byte> nonce = stackalloc byte[NonceLength];
            BuildNonce(_receiveNoncePrefix, sequence, nonce);
            ReadOnlySpan<byte> ciphertext = datagram.Slice(HeaderLength, encryptedLength);
            ReadOnlySpan<byte> tag = datagram[^TagLength..];
            Span<byte> plaintext = destination[..encryptedLength];

            try
            {
                _receiveCipher.Decrypt(nonce, ciphertext, tag, plaintext, header);
            }
            catch (CryptographicException)
            {
                CryptographicOperations.ZeroMemory(plaintext);
                return false;
            }

            if (!_replayWindow.TryAccept(sequence))
            {
                CryptographicOperations.ZeroMemory(plaintext);
                return false;
            }

            plaintextLength = encryptedLength;
            return true;
        }
    }

    private static void BuildNonce(ReadOnlySpan<byte> prefix, ulong sequence, Span<byte> nonce)
    {
        prefix.CopyTo(nonce);
        BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], sequence);
    }

    public void Dispose()
    {
        lock (_sendGate)
        lock (_receiveGate)
        {
            if (_disposed)
                return;

            _sendCipher.Dispose();
            _receiveCipher.Dispose();
            CryptographicOperations.ZeroMemory(_sendNoncePrefix);
            CryptographicOperations.ZeroMemory(_receiveNoncePrefix);
            _disposed = true;
        }
    }

    private sealed class ReplayWindow
    {
        private const int Width = 64;
        private readonly object _gate = new();
        private ulong _highestSequence;
        private ulong _bitmap;

        public bool TryAccept(ulong sequence)
        {
            lock (_gate)
            {
                if (sequence > _highestSequence)
                {
                    ulong shift = sequence - _highestSequence;
                    _bitmap = shift >= Width ? 1UL : (_bitmap << (int)shift) | 1UL;
                    _highestSequence = sequence;
                    return true;
                }

                ulong distance = _highestSequence - sequence;
                if (distance >= Width)
                    return false;

                ulong mask = 1UL << (int)distance;
                if ((_bitmap & mask) != 0)
                    return false;

                _bitmap |= mask;
                return true;
            }
        }
    }
}
