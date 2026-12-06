using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using AstroLan.Core;

namespace AstroLan.Daemon;

/// <summary>Owns one local P-256 identity key and exposes only its public key and signing operations.</summary>
public sealed class PeerIdentity : IDisposable
{
    private readonly ECDsa _signingKey;
    private readonly byte[] _publicKey;
    private readonly object _gate = new();
    private bool _disposed;

    internal PeerIdentity(ECDsa signingKey, byte[] publicKey)
    {
        _signingKey = signingKey;
        _publicKey = publicKey;
    }

    public ReadOnlyMemory<byte> PublicKey => _publicKey;
    public string Fingerprint => Convert.ToHexString(SHA256.HashData(_publicKey)).ToLowerInvariant();

    public PeerHandshake CreateHandshake(ulong localPeerId, ulong remotePeerId, ulong sessionId)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return PeerHandshake.Create(localPeerId, remotePeerId, sessionId, _signingKey);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _signingKey.Dispose();
            CryptographicOperations.ZeroMemory(_publicKey);
            _disposed = true;
        }
    }
}

/// <summary>
/// Loads or creates a local signing identity. On Windows, the PKCS#8 private key is protected
/// with DPAPI for the current user. Keep the public-key fingerprint in a trusted peer directory.
/// </summary>
public static class PeerIdentityStore
{
    private const int DocumentVersion = 1;
    private const int MaximumDocumentBytes = 32 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AstroLan",
        "peer-identity.json");

    public static PeerIdentity LoadOrCreate(string? path = null)
    {
        string identityPath = Path.GetFullPath(path ?? DefaultPath);
        if (File.Exists(identityPath))
            return Load(identityPath);

        string directory = Path.GetDirectoryName(identityPath)!;
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(directory);
        else
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using ECDsa signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] privateKey = signingKey.ExportPkcs8PrivateKey();
        byte[] publicKey = signingKey.ExportSubjectPublicKeyInfo();
        byte[] protectedPrivateKey;
        try
        {
            protectedPrivateKey = PlatformKeyProtection.Protect(privateKey);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(privateKey);
        }

        byte[] document = JsonSerializer.SerializeToUtf8Bytes(
            new IdentityDocument(DocumentVersion, Convert.ToBase64String(publicKey), Convert.ToBase64String(protectedPrivateKey)),
            JsonOptions);
        string temporaryPath = identityPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            WriteOwnerOnly(temporaryPath, document);
            try
            {
                File.Move(temporaryPath, identityPath, overwrite: false);
            }
            catch (IOException) when (File.Exists(identityPath))
            {
                // Another process initialized the identity first; load the winner's file below.
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(document);
            CryptographicOperations.ZeroMemory(publicKey);
            CryptographicOperations.ZeroMemory(protectedPrivateKey);
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }

        return Load(identityPath);
    }

    private static PeerIdentity Load(string identityPath)
    {
        var fileInfo = new FileInfo(identityPath);
        if (fileInfo.Length is <= 0 or > MaximumDocumentBytes)
            throw new InvalidDataException("Peer identity document has an invalid size.");

        byte[] documentBytes = File.ReadAllBytes(identityPath);
        byte[]? protectedPrivateKey = null;
        byte[]? privateKey = null;
        byte[]? publicKey = null;
        var signingKey = ECDsa.Create();
        try
        {
            IdentityDocument document = JsonSerializer.Deserialize<IdentityDocument>(documentBytes, JsonOptions)
                ?? throw new InvalidDataException("Peer identity document is empty.");
            if (document.Version != DocumentVersion)
                throw new InvalidDataException($"Unsupported peer identity document version {document.Version}.");

            publicKey = Convert.FromBase64String(document.PublicKey);
            protectedPrivateKey = Convert.FromBase64String(document.ProtectedPrivateKey);
            privateKey = PlatformKeyProtection.Unprotect(protectedPrivateKey);
            signingKey.ImportPkcs8PrivateKey(privateKey, out int bytesRead);
            if (bytesRead != privateKey.Length || signingKey.KeySize != 256)
                throw new CryptographicException("Stored peer identity is not a complete ECDSA P-256 private key.");

            byte[] derivedPublicKey = signingKey.ExportSubjectPublicKeyInfo();
            try
            {
                if (!CryptographicOperations.FixedTimeEquals(derivedPublicKey, publicKey))
                    throw new CryptographicException("Stored public key does not match the protected private key.");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(derivedPublicKey);
            }

            var identity = new PeerIdentity(signingKey, publicKey);
            signingKey = null!;
            publicKey = null;
            return identity;
        }
        catch (FormatException exception)
        {
            throw new InvalidDataException("Peer identity document contains invalid base64 data.", exception);
        }
        finally
        {
            signingKey?.Dispose();
            CryptographicOperations.ZeroMemory(documentBytes);
            if (protectedPrivateKey is not null)
                CryptographicOperations.ZeroMemory(protectedPrivateKey);
            if (privateKey is not null)
                CryptographicOperations.ZeroMemory(privateKey);
            if (publicKey is not null)
                CryptographicOperations.ZeroMemory(publicKey);
        }
    }

    private sealed record IdentityDocument(int Version, string PublicKey, string ProtectedPrivateKey);

    private static void WriteOwnerOnly(string path, byte[] content)
    {
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllBytes(path, content);
            return;
        }
        // Linux/macOS: create the file as 0600 from the start, like ~/.ssh keys.
        using var stream = new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        });
        stream.Write(content);
    }

    /// <summary>
    /// Windows encrypts the private key with DPAPI for the current user. Other systems have no equivalent
    /// built into .NET, so the key is stored as-is in a file only its owner can read (mode 0600).
    /// </summary>
    private static class PlatformKeyProtection
    {
        public static byte[] Protect(ReadOnlySpan<byte> privateKey) =>
            OperatingSystem.IsWindows() ? WindowsDataProtection.Protect(privateKey) : privateKey.ToArray();

        public static byte[] Unprotect(ReadOnlySpan<byte> stored) =>
            OperatingSystem.IsWindows() ? WindowsDataProtection.Unprotect(stored) : stored.ToArray();
    }

    private static class WindowsDataProtection
    {
        private const uint CryptProtectUiForbidden = 0x00000001;
        private static readonly byte[] Entropy = "AstroLan.PeerIdentity.v1"u8.ToArray();

        public static byte[] Protect(ReadOnlySpan<byte> plaintext) => Transform(plaintext, protect: true);
        public static byte[] Unprotect(ReadOnlySpan<byte> ciphertext) => Transform(ciphertext, protect: false);

        private static byte[] Transform(ReadOnlySpan<byte> input, bool protect)
        {
            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException("DPAPI is available only on Windows.");
            if (input.IsEmpty)
                throw new ArgumentException("Data to protect cannot be empty.", nameof(input));

            IntPtr inputBuffer = Marshal.AllocHGlobal(input.Length);
            IntPtr entropyBuffer = Marshal.AllocHGlobal(Entropy.Length);
            IntPtr outputBuffer = IntPtr.Zero;
            int outputLength = 0;
            IntPtr description = IntPtr.Zero;
            byte[] inputCopy = input.ToArray();
            byte[] zeroBuffer = new byte[input.Length];
            try
            {
                Marshal.Copy(inputCopy, 0, inputBuffer, input.Length);
                Marshal.Copy(Entropy, 0, entropyBuffer, Entropy.Length);
                var inputBlob = new DataBlob(input.Length, inputBuffer);
                var entropyBlob = new DataBlob(Entropy.Length, entropyBuffer);
                DataBlob outputBlob;
                bool success = protect
                    ? CryptProtectData(ref inputBlob, "AstroLan peer identity", ref entropyBlob,
                        IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outputBlob)
                    : CryptUnprotectData(ref inputBlob, out description, ref entropyBlob,
                        IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outputBlob);
                if (!success)
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError(),
                        protect ? "DPAPI could not protect the peer identity." : "DPAPI could not unlock the peer identity.");

                outputBuffer = outputBlob.Data;
                outputLength = outputBlob.Length;
                if (outputBuffer == IntPtr.Zero || outputLength <= 0)
                    throw new CryptographicException("DPAPI returned an invalid data buffer.");
                byte[] output = new byte[outputBlob.Length];
                Marshal.Copy(outputBlob.Data, output, 0, outputBlob.Length);
                return output;
            }
            finally
            {
                Marshal.Copy(zeroBuffer, 0, inputBuffer, zeroBuffer.Length);
                Marshal.Copy(new byte[Entropy.Length], 0, entropyBuffer, Entropy.Length);
                CryptographicOperations.ZeroMemory(inputCopy);
                Marshal.FreeHGlobal(inputBuffer);
                Marshal.FreeHGlobal(entropyBuffer);
                if (outputBuffer != IntPtr.Zero)
                {
                    Marshal.Copy(new byte[outputLength], 0, outputBuffer, outputLength);
                    LocalFree(outputBuffer);
                }
                if (description != IntPtr.Zero)
                    LocalFree(description);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DataBlob(int length, IntPtr data)
        {
            public int Length = length;
            public IntPtr Data = data;
        }

        [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CryptProtectData(
            ref DataBlob dataIn, string description, ref DataBlob optionalEntropy,
            IntPtr reserved, IntPtr prompt, uint flags, out DataBlob dataOut);

        [DllImport("crypt32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CryptUnprotectData(
            ref DataBlob dataIn, out IntPtr description, ref DataBlob optionalEntropy,
            IntPtr reserved, IntPtr prompt, uint flags, out DataBlob dataOut);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr memory);

    }
}
