using System.Security.Cryptography;
using System.Text.Json;

namespace AstroLan.SignalingServer;

public sealed record RoomCredentialRequest(string Login, string Password);
public sealed record RoomCredentialGrant(string NetworkId, string JoinToken, string? OwnerToken = null);

/// <summary>Persistent room credentials. Passwords are stored only as salted PBKDF2 hashes.</summary>
public sealed class RoomCredentialStore
{
    private const int DocumentVersion = 1;
    private const int Pbkdf2Iterations = 600_000;
    private const int SaltLength = 16;
    private const int HashLength = 32;
    private const int MaximumRooms = 10_000;
    private const int MaximumDocumentBytes = 8 * 1024 * 1024;
    private const string TicketDomain = "AstroLan signaling room ticket v1\0";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly object _gate = new();
    private readonly string _path;
    private readonly byte[] _ticketSigningKey;
    private readonly Dictionary<string, RoomRecord> _byLogin = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RoomRecord> _byNetworkId = new(StringComparer.Ordinal);

    public RoomCredentialStore(ReadOnlySpan<byte> ticketSigningKey, string? path = null)
    {
        if (ticketSigningKey.Length < 32)
            throw new ArgumentException("A 32-byte server signing key is required for room tickets.", nameof(ticketSigningKey));
        _ticketSigningKey = ticketSigningKey.ToArray();
        _path = Path.GetFullPath(path ?? Environment.GetEnvironmentVariable("ASTROLAN_ROOM_STORE_PATH") ?? DefaultPath());
        Load();
    }

    public bool TryCreate(string? login, string? password, out RoomCredentialGrant? grant, out string? error)
    {
        grant = null;
        error = null;
        if (!TryNormalizeLogin(login, out string normalizedLogin, out error) || !ValidatePassword(password, out error))
            return false;

        byte[] salt = RandomNumberGenerator.GetBytes(SaltLength);
        byte[] passwordHash = Rfc2898DeriveBytes.Pbkdf2(password!, salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, HashLength);
        byte[] networkBytes = RandomNumberGenerator.GetBytes(16);
        string networkId = Convert.ToHexString(networkBytes).ToLowerInvariant();
        CryptographicOperations.ZeroMemory(networkBytes);
        byte[] ownerTokenBytes = RandomNumberGenerator.GetBytes(32);
        string ownerToken = ToBase64Url(ownerTokenBytes);
        byte[] ownerTokenHash = SHA256.HashData(ownerTokenBytes);
        CryptographicOperations.ZeroMemory(ownerTokenBytes);
        var room = new RoomRecord(normalizedLogin, networkId, salt, passwordHash, ownerTokenHash);
        lock (_gate)
        {
            if (_byLogin.ContainsKey(normalizedLogin))
            {
                room.Clear();
                error = "That room login is already in use. Choose another login.";
                return false;
            }
            if (_byLogin.Count >= MaximumRooms)
            {
                room.Clear();
                error = "The signaling server has reached its room limit.";
                return false;
            }

            _byLogin.Add(normalizedLogin, room);
            _byNetworkId.Add(networkId, room);
            try
            {
                Save();
                grant = new RoomCredentialGrant(networkId, CreateJoinToken(room), ownerToken);
                return true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _byLogin.Remove(normalizedLogin);
                _byNetworkId.Remove(networkId);
                room.Clear();
                error = "The signaling server could not save the room.";
                return false;
            }
        }
    }

    public bool TryDelete(string? networkId, string? ownerToken, out string? error)
    {
        error = "Room was not found or the owner token is invalid.";
        if (string.IsNullOrWhiteSpace(networkId) || networkId.Length != 32 || !networkId.All(Uri.IsHexDigit) ||
            string.IsNullOrWhiteSpace(ownerToken) || ownerToken.Length > 128 ||
            ownerToken.Any(static c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            return false;

        byte[] supplied;
        try { supplied = FromBase64Url(ownerToken); }
        catch (FormatException) { return false; }
        byte[] suppliedHash = SHA256.HashData(supplied);
        CryptographicOperations.ZeroMemory(supplied);
        try
        {
            lock (_gate)
            {
                string normalizedNetworkId = networkId.ToLowerInvariant();
                if (!_byNetworkId.TryGetValue(normalizedNetworkId, out RoomRecord? room) ||
                    room.OwnerTokenHash is not { } expectedHash ||
                    !CryptographicOperations.FixedTimeEquals(expectedHash, suppliedHash))
                    return false;

                _byNetworkId.Remove(normalizedNetworkId);
                _byLogin.Remove(room.Login);
                try
                {
                    Save();
                    room.Clear();
                    error = null;
                    return true;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    _byNetworkId.Add(normalizedNetworkId, room);
                    _byLogin.Add(room.Login, room);
                    error = "The signaling server could not delete the room.";
                    return false;
                }
            }
        }
        finally { CryptographicOperations.ZeroMemory(suppliedHash); }
    }

    public bool TryJoin(string? login, string? password, out RoomCredentialGrant? grant, out string? error)
    {
        grant = null;
        error = null;
        if (!TryNormalizeLogin(login, out string normalizedLogin, out _) || string.IsNullOrEmpty(password) || password.Length > 128)
        {
            error = "Room login or password is incorrect.";
            return false;
        }

        RoomRecord? room;
        lock (_gate)
        {
            if (!_byLogin.TryGetValue(normalizedLogin, out room))
            {
                error = "Room login or password is incorrect.";
                return false;
            }
        }

        byte[] suppliedHash = Rfc2898DeriveBytes.Pbkdf2(password, room.PasswordSalt,
            Pbkdf2Iterations, HashAlgorithmName.SHA256, HashLength);
        try
        {
            if (!CryptographicOperations.FixedTimeEquals(suppliedHash, room.PasswordHash))
            {
                error = "Room login or password is incorrect.";
                return false;
            }
            grant = new RoomCredentialGrant(room.NetworkId, CreateJoinToken(room));
            return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(suppliedHash);
        }
    }

    public bool IsJoinTokenValid(string? networkId, string? token)
    {
        if (string.IsNullOrEmpty(networkId) || string.IsNullOrEmpty(token) || token.Length > 128)
            return false;
        if (token.Any(static c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            return false;
        lock (_gate)
        {
            if (!_byNetworkId.TryGetValue(networkId, out RoomRecord? room))
                return false;
            byte[] expected = DeriveJoinTokenBytes(room);
            byte[] supplied;
            try
            {
                supplied = FromBase64Url(token);
            }
            catch (FormatException)
            {
                CryptographicOperations.ZeroMemory(expected);
                return false;
            }
            try
            {
                return CryptographicOperations.FixedTimeEquals(expected, supplied);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(expected);
                CryptographicOperations.ZeroMemory(supplied);
            }
        }
    }

    private static string DefaultPath()
    {
        string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(root))
            root = AppContext.BaseDirectory;
        return Path.Combine(root, "AstroLan", "rooms.json");
    }

    private static bool TryNormalizeLogin(string? login, out string normalized, out string? error)
    {
        normalized = string.Empty;
        error = null;
        if (string.IsNullOrWhiteSpace(login) || login.Length is < 3 or > 32 ||
            login.Any(static c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-')))
        {
            error = "Room login must be 3-32 letters, digits, dots, hyphens, or underscores.";
            return false;
        }
        normalized = login.ToLowerInvariant();
        return true;
    }

    private static bool ValidatePassword(string? password, out string? error)
    {
        error = null;
        if (password is null || password.Length is < 4 or > 128)
        {
            error = "Room password must contain 4-128 characters.";
            return false;
        }
        return true;
    }

    private string CreateJoinToken(RoomRecord room)
    {
        byte[] token = DeriveJoinTokenBytes(room);
        try { return ToBase64Url(token); }
        finally { CryptographicOperations.ZeroMemory(token); }
    }

    private byte[] DeriveJoinTokenBytes(RoomRecord room)
    {
        byte[] domain = System.Text.Encoding.UTF8.GetBytes(TicketDomain + room.NetworkId);
        byte[] material = new byte[domain.Length + room.PasswordHash.Length];
        try
        {
            domain.CopyTo(material, 0);
            room.PasswordHash.CopyTo(material, domain.Length);
            return HMACSHA256.HashData(_ticketSigningKey, material);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(domain);
            CryptographicOperations.ZeroMemory(material);
        }
    }

    private void Load()
    {
        if (!File.Exists(_path))
            return;
        var fileInfo = new FileInfo(_path);
        if (fileInfo.Length is <= 0 or > MaximumDocumentBytes)
            throw new InvalidDataException("Room credential store has an invalid size.");
        byte[] content = File.ReadAllBytes(_path);
        try
        {
            StoreDocument document = JsonSerializer.Deserialize<StoreDocument>(content, JsonOptions)
                ?? throw new InvalidDataException("Room credential store is empty.");
            if (document.Version != DocumentVersion || document.Rooms is null || document.Rooms.Length > MaximumRooms)
                throw new InvalidDataException("Room credential store format is unsupported.");
            foreach (StoredRoom item in document.Rooms)
            {
                if (!TryNormalizeLogin(item.Login, out string normalizedLogin, out _) ||
                    item.NetworkId.Length != 32 || !item.NetworkId.All(Uri.IsHexDigit))
                    throw new InvalidDataException("Room credential store contains an invalid room record.");
                byte[] salt = Convert.FromBase64String(item.PasswordSalt);
                byte[] hash = Convert.FromBase64String(item.PasswordHash);
                if (salt.Length != SaltLength || hash.Length != HashLength)
                {
                    CryptographicOperations.ZeroMemory(salt);
                    CryptographicOperations.ZeroMemory(hash);
                    throw new InvalidDataException("Room credential store contains invalid password hash data.");
                }
                byte[]? ownerTokenHash = item.OwnerTokenHash is null ? null : Convert.FromBase64String(item.OwnerTokenHash);
                if (ownerTokenHash is not null && ownerTokenHash.Length != 32)
                {
                    CryptographicOperations.ZeroMemory(salt);
                    CryptographicOperations.ZeroMemory(hash);
                    CryptographicOperations.ZeroMemory(ownerTokenHash);
                    throw new InvalidDataException("Room credential store contains invalid owner token data.");
                }
                var room = new RoomRecord(normalizedLogin, item.NetworkId.ToLowerInvariant(), salt, hash, ownerTokenHash);
                if (!_byLogin.TryAdd(normalizedLogin, room) || !_byNetworkId.TryAdd(room.NetworkId, room))
                {
                    room.Clear();
                    throw new InvalidDataException("Room credential store contains duplicate room identities.");
                }
            }
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Room credential store is not valid JSON.", exception);
        }
        catch (FormatException exception)
        {
            throw new InvalidDataException("Room credential store contains invalid base64 data.", exception);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(content);
        }
    }

    private void Save()
    {
        string directory = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(directory);
        var document = new StoreDocument(DocumentVersion, _byLogin.Values
            .OrderBy(static room => room.Login, StringComparer.Ordinal)
            .Select(static room => new StoredRoom(room.Login, room.NetworkId,
                Convert.ToBase64String(room.PasswordSalt), Convert.ToBase64String(room.PasswordHash),
                room.OwnerTokenHash is null ? null : Convert.ToBase64String(room.OwnerTokenHash)))
            .ToArray());
        byte[] content = JsonSerializer.SerializeToUtf8Bytes(document, JsonOptions);
        string temporaryPath = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporaryPath, content);
            File.Move(temporaryPath, _path, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(content);
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    private static string ToBase64Url(ReadOnlySpan<byte> value) =>
        Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string value)
    {
        string base64 = value.Replace('-', '+').Replace('_', '/');
        base64 = base64.PadRight((base64.Length + 3) / 4 * 4, '=');
        return Convert.FromBase64String(base64);
    }

    private sealed record StoreDocument(int Version, StoredRoom[]? Rooms);
    private sealed record StoredRoom(string Login, string NetworkId, string PasswordSalt, string PasswordHash, string? OwnerTokenHash = null);

    private sealed class RoomRecord(string login, string networkId, byte[] passwordSalt, byte[] passwordHash, byte[]? ownerTokenHash)
    {
        public string Login { get; } = login;
        public string NetworkId { get; } = networkId;
        public byte[] PasswordSalt { get; } = passwordSalt;
        public byte[] PasswordHash { get; } = passwordHash;
        public byte[]? OwnerTokenHash { get; } = ownerTokenHash;
        public void Clear()
        {
            CryptographicOperations.ZeroMemory(PasswordSalt);
            CryptographicOperations.ZeroMemory(PasswordHash);
            if (OwnerTokenHash is not null)
                CryptographicOperations.ZeroMemory(OwnerTokenHash);
        }
    }
}
