using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using AstroLan.Signaling;
using AstroLan.SignalingServer;

const int MaximumMessageBytes = 1_048_576;
var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
string? configuredToken = builderConfiguration();
if (string.IsNullOrWhiteSpace(configuredToken))
    throw new InvalidOperationException("Configure ASTROLAN_SIGNALING_TOKEN before starting the signaling server.");
byte[] expectedToken = Encoding.UTF8.GetBytes(configuredToken);
if (expectedToken.Length < 32)
    throw new InvalidOperationException("ASTROLAN_SIGNALING_TOKEN must be at least 32 UTF-8 bytes.");

var rooms = new ConcurrentDictionary<string, NetworkRoom>(StringComparer.Ordinal);
var roomCredentialStore = new RoomCredentialStore(expectedToken);
var builder = WebApplication.CreateBuilder(args);
string? portValue = Environment.GetEnvironmentVariable("PORT");
if (!string.IsNullOrWhiteSpace(portValue))
{
    if (!int.TryParse(portValue, out int port) || port is < 1 or > ushort.MaxValue)
        throw new InvalidOperationException("PORT must be a valid TCP port number.");
    builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
}
builder.Services.AddRateLimiter(options => options.AddPolicy("room-auth", context =>
    RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        static _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 8,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
            AutoReplenishment = true
        })));
var app = builder.Build();
if (string.Equals(Environment.GetEnvironmentVariable("ASTROLAN_TRUST_FORWARDED_HEADERS"), "true", StringComparison.OrdinalIgnoreCase))
{
    var forwardedHeaders = new ForwardedHeadersOptions
    {
        ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
        ForwardLimit = 1
    };
    forwardedHeaders.KnownIPNetworks.Clear();
    forwardedHeaders.KnownProxies.Clear();
    app.UseForwardedHeaders(forwardedHeaders);
}
app.UseRouting();
app.UseRateLimiter();
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });

app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));
app.MapPost("/rooms/create", (HttpContext context, RoomCredentialRequest request) =>
{
    if (!IsCredentialsTransportSecure(context))
        return Results.BadRequest(new { error = "HTTPS is required for room credentials outside localhost." });
    return roomCredentialStore.TryCreate(request.Login, request.Password, out RoomCredentialGrant? grant, out string? error)
        ? Results.Ok(grant)
        : Results.BadRequest(new { error });
}).RequireRateLimiting("room-auth");
app.MapPost("/rooms/join", (HttpContext context, RoomCredentialRequest request) =>
{
    if (!IsCredentialsTransportSecure(context))
        return Results.BadRequest(new { error = "HTTPS is required for room credentials outside localhost." });
    return roomCredentialStore.TryJoin(request.Login, request.Password, out RoomCredentialGrant? grant, out string? error)
        ? Results.Ok(grant)
        : Results.BadRequest(new { error });
}).RequireRateLimiting("room-auth");
app.MapPost("/rooms/delete", async (HttpContext context, RoomDeleteRequest request) =>
{
    if (!IsCredentialsTransportSecure(context))
        return Results.BadRequest(new { error = "HTTPS is required for room credentials outside localhost." });
    if (!roomCredentialStore.TryDelete(request.NetworkId, request.OwnerToken, out string? error))
        return Results.BadRequest(new { error });
    if (rooms.TryRemove(request.NetworkId!, out NetworkRoom? room))
        await room.CloseAllAsync();
    return Results.Ok(new { deleted = true });
}).RequireRateLimiting("room-auth");
app.Map("/signal", HandleWebSocketAsync);
app.Run();

string? builderConfiguration() =>
    Environment.GetEnvironmentVariable("ASTROLAN_SIGNALING_TOKEN") ??
    Environment.GetEnvironmentVariable("Signaling__JoinToken");

async Task HandleWebSocketAsync(HttpContext context)
{
    if (!context.WebSockets.IsWebSocketRequest)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }
    bool isLoopback = context.Connection.RemoteIpAddress is { } remoteAddress && IPAddress.IsLoopback(remoteAddress);
    if (!context.Request.IsHttps && !isLoopback)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        await context.Response.WriteAsync("wss is required outside localhost.");
        return;
    }

    using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync();
    NetworkRoom? room = null;
    PeerConnection? connection = null;
    try
    {
        SignalingMessage? join = await ReceiveMessageAsync(socket, context.RequestAborted);
        string? joinError = join switch
        {
            null => "Join message is missing.",
            { Type: not "join" } => "Expected a join message.",
            { NetworkId: var networkId } when !IsValidNetworkId(networkId) => "Network ID is invalid.",
            { PeerId: 0 } => "Peer ID must be nonzero.",
            { Token: var token, NetworkId: var networkId } when !IsValidToken(token, networkId) => "Signaling token does not match the server configuration or room.",
            { IdentityPublicKey: var publicKey } when !IsValidIdentityPublicKey(publicKey) => "Peer identity public key is invalid.",
            { Avatar: var avatar } when !IsValidAvatar(avatar) => "Avatar must be valid base64 PNG data no larger than 64 KiB.",
            { Nickname: var nickname } when !IsValidNickname(nickname) => "Nickname must contain 1-24 characters and cannot contain control characters.",
            _ => null
        };
        if (join is null || joinError is not null)
        {
            await SendMessageAsync(socket, new SignalingMessage { Type = "error", Error = joinError ?? "Join message is missing." }, context.RequestAborted);
            await CloseAsync(socket, WebSocketCloseStatus.PolicyViolation, "invalid join");
            return;
        }

        room = rooms.GetOrAdd(join.NetworkId!, static _ => new NetworkRoom());
        connection = new PeerConnection(join.PeerId, socket, join.IdentityPublicKey!, join.Avatar, join.Nickname ?? $"Peer {join.PeerId}");
        if (!room.TryJoin(connection, out PeerSnapshot[] existingPeers))
        {
            await SendMessageAsync(socket, new SignalingMessage { Type = "error", Error = "Peer is already connected or the network is full." }, context.RequestAborted);
            await CloseAsync(socket, WebSocketCloseStatus.PolicyViolation, "join rejected");
            return;
        }

        await SendMessageAsync(socket, new SignalingMessage
        {
            Type = "joined",
            NetworkId = join.NetworkId,
            PeerId = join.PeerId,
            Peers = existingPeers
        }, context.RequestAborted);
        await room.BroadcastAsync(
            new SignalingMessage
            {
                Type = "peer-joined",
                PeerId = connection.PeerId,
                IdentityPublicKey = connection.IdentityPublicKey,
                Avatar = connection.Avatar,
                Nickname = connection.Nickname
            },
            exceptPeerId: connection.PeerId,
            context.RequestAborted);

        while (socket.State == WebSocketState.Open && !context.RequestAborted.IsCancellationRequested)
        {
            SignalingMessage? message = await ReceiveMessageAsync(socket, context.RequestAborted);
            if (message is null)
                break;

            if (message.Type == "candidate" && IsValidCandidate(message.Candidate))
            {
                room.SetCandidate(connection, message.Candidate!);
                await room.BroadcastAsync(new SignalingMessage
                {
                    Type = "candidate",
                    PeerId = connection.PeerId,
                    Candidate = message.Candidate
                }, exceptPeerId: connection.PeerId, context.RequestAborted);
            }
            else if (message.Type == "handshake-offer" && message.PeerId != 0 &&
                message.PeerId != connection.PeerId && IsValidOffer(message.Offer))
            {
                await room.SendToPeerAsync(message.PeerId, new SignalingMessage
                {
                    Type = "handshake-offer",
                    PeerId = connection.PeerId,
                    Offer = message.Offer
                }, context.RequestAborted);
            }
            else
            {
                await connection.SendAsync(
                    new SignalingMessage { Type = "error", Error = "Unsupported or invalid signaling message." },
                    context.RequestAborted);
            }
        }
    }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
    {
        // Normal disconnect during application shutdown or client cancellation.
    }
    catch (WebSocketException)
    {
        // The connection is already unusable; cleanup below removes the peer.
    }
    finally
    {
        if (room is not null && connection is not null && room.Remove(connection))
        {
            await room.BroadcastAsync(
                new SignalingMessage { Type = "peer-left", PeerId = connection.PeerId },
                exceptPeerId: connection.PeerId,
                CancellationToken.None);
        }
        if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            await CloseAsync(socket, WebSocketCloseStatus.NormalClosure, "disconnected");
    }
}

bool IsValidToken(string? suppliedToken, string? networkId)
{
    if (suppliedToken is null)
        return false;
    byte[] supplied = Encoding.UTF8.GetBytes(suppliedToken);
    try
    {
        bool isGlobalToken = supplied.Length == expectedToken.Length &&
            CryptographicOperations.FixedTimeEquals(supplied, expectedToken);
        return isGlobalToken || roomCredentialStore.IsJoinTokenValid(networkId, suppliedToken);
    }
    finally
    {
        CryptographicOperations.ZeroMemory(supplied);
    }
}

static bool IsCredentialsTransportSecure(HttpContext context) =>
    context.Request.IsHttps || context.Connection.RemoteIpAddress is { } address && IPAddress.IsLoopback(address);

static bool IsValidNetworkId(string? networkId) =>
    !string.IsNullOrWhiteSpace(networkId) && networkId.Length <= 64 &&
    networkId.All(static character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

static bool IsValidIdentityPublicKey(string? encodedKey)
{
    if (string.IsNullOrWhiteSpace(encodedKey) || encodedKey.Length > 256)
        return false;
    try
    {
        byte[] encoded = Convert.FromBase64String(encodedKey);
        try
        {
            using ECDsa key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(encoded, out int bytesRead);
            ECParameters parameters = key.ExportParameters(includePrivateParameters: false);
            return bytesRead == encoded.Length && key.KeySize == 256 &&
                parameters.Curve.Oid.Value == "1.2.840.10045.3.1.7";
        }
        finally
        {
            CryptographicOperations.ZeroMemory(encoded);
        }
    }
    catch (Exception exception) when (exception is FormatException or CryptographicException)
    {
        return false;
    }
}

static bool IsValidAvatar(string? avatar)
{
    if (avatar is null)
        return true;
    if (avatar.Length is 0 or > 87_384)
        return false;
    try
    {
        byte[] decoded = Convert.FromBase64String(avatar);
        try
        {
            if (decoded.Length is < 24 or > 65_536 ||
                !decoded.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
                !decoded.AsSpan(12, 4).SequenceEqual("IHDR"u8))
                return false;
            uint width = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(decoded.AsSpan(16, 4));
            uint height = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(decoded.AsSpan(20, 4));
            return width is > 0 and <= 128 && height is > 0 and <= 128;
        }
        finally { CryptographicOperations.ZeroMemory(decoded); }
    }
    catch (FormatException)
    {
        return false;
    }
}

static bool IsValidNickname(string? nickname) =>
    nickname is null || (nickname.Length is > 0 and <= 24 && !nickname.Any(char.IsControl));

static bool IsValidCandidate(PeerEndpointCandidate? candidate)
{
    if (candidate is null || candidate.Port is < 1 or > ushort.MaxValue ||
        candidate.Kind is not ("host" or "server-reflexive") ||
        !IPAddress.TryParse(candidate.Address, out IPAddress? address))
        return false;
    byte[] addressBytes = address.GetAddressBytes();
    bool multicast = address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
        ? addressBytes[0] is >= 224 and <= 239
        : address.IsIPv6Multicast;
    bool broadcast = address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && addressBytes.All(static value => value == 255);
    return !multicast && !broadcast && !IPAddress.IsLoopback(address) &&
        !address.Equals(IPAddress.Any) && !address.Equals(IPAddress.IPv6Any);
}

static bool IsValidOffer(string? offer)
{
    if (string.IsNullOrWhiteSpace(offer) || offer.Length > 1600)
        return false;
    try
    {
        byte[] decoded = Convert.FromBase64String(offer);
        try
        {
            return decoded.Length <= 1200 && AstroLan.Core.PeerHandshakeOfferCodec.TryDecode(decoded, out _);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(decoded);
        }
    }
    catch (FormatException)
    {
        return false;
    }
}

async Task<SignalingMessage?> ReceiveMessageAsync(WebSocket socket, CancellationToken cancellationToken)
{
    byte[] chunk = new byte[1024];
    using var message = new MemoryStream();
    while (true)
    {
        ValueWebSocketReceiveResult result = await socket.ReceiveAsync(chunk.AsMemory(), cancellationToken);
        if (result.MessageType == WebSocketMessageType.Close)
            return null;
        if (result.MessageType != WebSocketMessageType.Text || message.Length + result.Count > MaximumMessageBytes)
            throw new WebSocketException("Invalid or oversized signaling message.");
        message.Write(chunk, 0, result.Count);
        if (result.EndOfMessage)
            return JsonSerializer.Deserialize<SignalingMessage>(message.GetBuffer().AsSpan(0, (int)message.Length), jsonOptions)
                ?? throw new WebSocketException("Empty signaling message.");
    }
}

static async Task SendMessageAsync(WebSocket socket, SignalingMessage message, CancellationToken cancellationToken)
{
    if (socket.State != WebSocketState.Open)
        return;
    byte[] payload = JsonSerializer.SerializeToUtf8Bytes(message, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    try
    {
        if (payload.Length > MaximumMessageBytes)
            throw new WebSocketException("Outbound signaling message exceeds protocol limit.");
        await socket.SendAsync(payload.AsMemory(), WebSocketMessageType.Text, true, cancellationToken);
    }
    finally
    {
        CryptographicOperations.ZeroMemory(payload);
    }
}

static async Task CloseAsync(WebSocket socket, WebSocketCloseStatus status, string description)
{
    if (socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived))
        return;
    try
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        await socket.CloseAsync(status, description, timeout.Token);
    }
    catch (OperationCanceledException) { }
    catch (WebSocketException) { }
}

sealed class PeerConnection(ulong peerId, WebSocket socket, string identityPublicKey, string? avatar, string nickname)
{
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly List<PeerEndpointCandidate> _candidates = [];

    public ulong PeerId { get; } = peerId;
    public WebSocket Socket { get; } = socket;
    public string IdentityPublicKey { get; } = identityPublicKey;
    public string? Avatar { get; } = avatar;
    public string Nickname { get; } = nickname;

    public PeerSnapshot Snapshot()
    {
        lock (_candidates)
            return new PeerSnapshot(PeerId, _candidates.ToArray(), IdentityPublicKey, Avatar, Nickname);
    }

    public void SetCandidate(PeerEndpointCandidate candidate)
    {
        lock (_candidates)
        {
            _candidates.RemoveAll(existing => existing.Address == candidate.Address && existing.Port == candidate.Port && existing.Kind == candidate.Kind);
            if (_candidates.Count >= 16)
                _candidates.RemoveAt(0);
            _candidates.Add(candidate);
        }
    }

    public async Task SendAsync(SignalingMessage message, CancellationToken cancellationToken)
    {
        await _sendGate.WaitAsync(cancellationToken);
        try
        {
        await SignalWire.SendMessageAsync(Socket, message, cancellationToken);
        }
        finally
        {
            _sendGate.Release();
        }
    }
}

sealed class NetworkRoom
{
    private readonly object _gate = new();
    private readonly Dictionary<ulong, PeerConnection> _peers = [];

    public bool TryJoin(PeerConnection connection, out PeerSnapshot[] existingPeers)
    {
        lock (_gate)
        {
            if (_peers.ContainsKey(connection.PeerId) || _peers.Count >= 256)
            {
                existingPeers = [];
                return false;
            }
            existingPeers = _peers.Values.Select(static peer => peer.Snapshot()).ToArray();
            _peers.Add(connection.PeerId, connection);
            return true;
        }
    }

    public void SetCandidate(PeerConnection connection, PeerEndpointCandidate candidate)
    {
        lock (_gate)
        {
            if (_peers.TryGetValue(connection.PeerId, out PeerConnection? registered) && ReferenceEquals(registered, connection))
                connection.SetCandidate(candidate);
        }
    }

    public bool Remove(PeerConnection connection)
    {
        lock (_gate)
        {
            if (!_peers.TryGetValue(connection.PeerId, out PeerConnection? registered) || !ReferenceEquals(registered, connection))
                return false;
            return _peers.Remove(connection.PeerId);
        }
    }

    public Task BroadcastAsync(SignalingMessage message, ulong exceptPeerId, CancellationToken cancellationToken)
    {
        PeerConnection[] recipients;
        lock (_gate)
            recipients = _peers.Values.Where(peer => peer.PeerId != exceptPeerId).ToArray();
        return Task.WhenAll(recipients.Select(peer => peer.SendAsync(message, cancellationToken)));
    }

    public Task SendToPeerAsync(ulong peerId, SignalingMessage message, CancellationToken cancellationToken)
    {
        PeerConnection? peer;
        lock (_gate)
            _peers.TryGetValue(peerId, out peer);
        return peer is null ? Task.CompletedTask : peer.SendAsync(message, cancellationToken);
    }

    public async Task CloseAllAsync()
    {
        PeerConnection[] peers;
        lock (_gate)
        {
            peers = _peers.Values.ToArray();
            _peers.Clear();
        }
        await Task.WhenAll(peers.Select(static async peer =>
        {
            if (peer.Socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived))
                return;
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await peer.Socket.CloseAsync(WebSocketCloseStatus.PolicyViolation,
                    "Room owner deleted this room.", timeout.Token);
            }
            catch (OperationCanceledException) { }
            catch (WebSocketException) { }
        }));
    }
}

sealed record RoomDeleteRequest(string? NetworkId, string? OwnerToken);

static class SignalWire
{
    private const int MaximumMessageBytes = 1_048_576;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static async Task SendMessageAsync(WebSocket socket, SignalingMessage message, CancellationToken cancellationToken)
    {
        if (socket.State != WebSocketState.Open)
            return;
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(message, JsonOptions);
        try
        {
            if (payload.Length > MaximumMessageBytes)
                throw new WebSocketException("Outbound signaling message exceeds protocol limit.");
            await socket.SendAsync(payload.AsMemory(), WebSocketMessageType.Text, true, cancellationToken);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(payload);
        }
    }
}
