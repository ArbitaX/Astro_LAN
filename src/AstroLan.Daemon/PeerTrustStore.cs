using System.Security.Cryptography;
using System.Text.Json;

namespace AstroLan.Daemon;

/// <summary>Stores manually verified SHA-256 fingerprints for remote peer identities.</summary>
public sealed class PeerTrustStore
{
    private const int DocumentVersion = 1;
    private const int MaximumDocumentBytes = 128 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly string _path;
    private readonly Dictionary<ulong, byte[]> _fingerprints;

    private PeerTrustStore(string path, Dictionary<ulong, byte[]> fingerprints)
    {
        _path = path;
        _fingerprints = fingerprints;
    }

    public int TrustedPeerCount => _fingerprints.Count;

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AstroLan",
        "trusted-peers.json");

    public static PeerTrustStore Load(string? path = null)
    {
        string fullPath = Path.GetFullPath(path ?? DefaultPath);
        if (!File.Exists(fullPath))
            return new PeerTrustStore(fullPath, []);

        var fileInfo = new FileInfo(fullPath);
        if (fileInfo.Length is <= 0 or > MaximumDocumentBytes)
            throw new InvalidDataException("Peer trust store has an invalid size.");

        byte[] documentBytes = File.ReadAllBytes(fullPath);
        try
        {
            TrustDocument document = JsonSerializer.Deserialize<TrustDocument>(documentBytes, JsonOptions)
                ?? throw new InvalidDataException("Peer trust store is empty.");
            if (document.Version != DocumentVersion || document.Peers is null)
                throw new InvalidDataException("Peer trust store has an unsupported format.");

            var fingerprints = new Dictionary<ulong, byte[]>();
            foreach (TrustedPeer peer in document.Peers)
            {
                if (peer.PeerId == 0 || !TryDecodeFingerprint(peer.Fingerprint, out byte[]? fingerprint) ||
                    !fingerprints.TryAdd(peer.PeerId, fingerprint!))
                    throw new InvalidDataException("Peer trust store contains an invalid or duplicate peer entry.");
            }
            return new PeerTrustStore(fullPath, fingerprints);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Peer trust store is not valid JSON.", exception);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(documentBytes);
        }
    }

    public void TrustFingerprint(ulong peerId, string fingerprint)
    {
        if (peerId == 0)
            throw new ArgumentOutOfRangeException(nameof(peerId));
        if (!TryDecodeFingerprint(fingerprint, out byte[]? decoded))
            throw new ArgumentException("Fingerprint must be 64 hexadecimal characters (SHA-256).", nameof(fingerprint));

        if (_fingerprints.Remove(peerId, out byte[]? previous))
        {
            // Keep the prior value intact until the replacement is safely written.
        }
        _fingerprints.Add(peerId, decoded!);
        try
        {
            Save();
        }
        catch
        {
            CryptographicOperations.ZeroMemory(_fingerprints[peerId]);
            _fingerprints.Remove(peerId);
            if (previous is not null)
                _fingerprints.Add(peerId, previous);
            throw;
        }
        if (previous is not null)
            CryptographicOperations.ZeroMemory(previous);
    }

    public bool IsTrusted(ulong peerId, ReadOnlySpan<byte> publicKey)
    {
        if (!_fingerprints.TryGetValue(peerId, out byte[]? expected))
            return false;
        byte[] actual = SHA256.HashData(publicKey);
        try
        {
            return CryptographicOperations.FixedTimeEquals(expected, actual);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(actual);
        }
    }

    public bool ContainsPeer(ulong peerId) => _fingerprints.ContainsKey(peerId);

    private void Save()
    {
        string directory = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(directory);
        var peers = _fingerprints
            .OrderBy(static item => item.Key)
            .Select(static item => new TrustedPeer(item.Key, Convert.ToHexString(item.Value).ToLowerInvariant()))
            .ToArray();
        byte[] document = JsonSerializer.SerializeToUtf8Bytes(new TrustDocument(DocumentVersion, peers), JsonOptions);
        string temporaryPath = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporaryPath, document);
            File.Move(temporaryPath, _path, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(document);
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    private static bool TryDecodeFingerprint(string? text, out byte[]? fingerprint)
    {
        fingerprint = null;
        if (text is null || text.Length != 64)
            return false;
        try
        {
            byte[] decoded = Convert.FromHexString(text);
            if (decoded.Length != 32)
            {
                CryptographicOperations.ZeroMemory(decoded);
                return false;
            }
            fingerprint = decoded;
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private sealed record TrustDocument(int Version, TrustedPeer[]? Peers);
    private sealed record TrustedPeer(ulong PeerId, string Fingerprint);
}
