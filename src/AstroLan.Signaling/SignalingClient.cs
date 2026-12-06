using System.Buffers;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace AstroLan.Signaling;

/// <summary>WebSocket client for exchanging rendezvous control messages.</summary>
public sealed class SignalingClient : IAsyncDisposable
{
    private const int MaximumMessageBytes = 1_048_576;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly ClientWebSocket _socket = new();
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private int _disposed;

    public async Task<SignalingMessage> ConnectAsync(
        Uri signalingUri,
        string networkId,
        ulong peerId,
        string joinToken,
        string identityPublicKey,
        string? avatarBase64 = null,
        string? nickname = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(signalingUri);
        ArgumentException.ThrowIfNullOrWhiteSpace(networkId);
        ArgumentException.ThrowIfNullOrWhiteSpace(joinToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(identityPublicKey);
        if (peerId == 0)
            throw new ArgumentOutOfRangeException(nameof(peerId));
        if (signalingUri.Scheme is not ("ws" or "wss"))
            throw new ArgumentException("Signaling URI must use ws or wss.", nameof(signalingUri));

        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _socket.ConnectAsync(signalingUri, cancellationToken).ConfigureAwait(false);
        await SendAsync(new SignalingMessage
        {
            Type = "join",
            NetworkId = networkId,
            PeerId = peerId,
            Token = joinToken,
            IdentityPublicKey = identityPublicKey,
            Avatar = avatarBase64,
            Nickname = nickname
        }, cancellationToken).ConfigureAwait(false);

        SignalingMessage? response = await ReceiveAsync(cancellationToken).ConfigureAwait(false);
        if (response is null)
            throw new WebSocketException("Signaling server closed before acknowledging the join.");
        if (response.Type != "joined")
            throw new WebSocketException(response.Error ?? "Signaling server rejected the join request.");
        return response;
    }

    public Task PublishCandidateAsync(PeerEndpointCandidate candidate, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        return SendAsync(new SignalingMessage { Type = "candidate", Candidate = candidate }, cancellationToken);
    }

    public Task SendHandshakeOfferAsync(ulong peerId, string offerBase64, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(offerBase64);
        return SendAsync(new SignalingMessage
        {
            Type = "handshake-offer",
            PeerId = peerId,
            Offer = offerBase64
        }, cancellationToken);
    }

    public ValueTask<SignalingMessage?> ReceiveAsync(CancellationToken cancellationToken = default) =>
        ReceiveCoreAsync(cancellationToken);

    private async Task SendAsync(SignalingMessage message, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(message, JsonOptions);
        if (payload.Length > MaximumMessageBytes)
            throw new ArgumentException("Signaling message exceeds the protocol size limit.", nameof(message));

        await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_socket.State != WebSocketState.Open)
                throw new WebSocketException("Signaling socket is not open.");
            await _socket.SendAsync(payload.AsMemory(), WebSocketMessageType.Text, true, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _sendGate.Release();
            Array.Clear(payload);
        }
    }

    private async ValueTask<SignalingMessage?> ReceiveCoreAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        byte[] chunk = ArrayPool<byte>.Shared.Rent(1024);
        var message = new ArrayBufferWriter<byte>();
        try
        {
            while (true)
            {
                ValueWebSocketReceiveResult result = await _socket.ReceiveAsync(chunk.AsMemory(0, 1024), cancellationToken)
                    .ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                    return null;
                if (result.MessageType != WebSocketMessageType.Text)
                    throw new WebSocketException("Only text signaling messages are supported.");
                if (message.WrittenCount + result.Count > MaximumMessageBytes)
                    throw new WebSocketException("Signaling message exceeds the protocol size limit.");

                chunk.AsSpan(0, result.Count).CopyTo(message.GetSpan(result.Count));
                message.Advance(result.Count);
                if (result.EndOfMessage)
                    return JsonSerializer.Deserialize<SignalingMessage>(message.WrittenSpan, JsonOptions)
                        ?? throw new WebSocketException("Signaling server sent an empty message.");
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(chunk);
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        if (_socket.State == WebSocketState.Open)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "client shutdown", timeout.Token)
                    .ConfigureAwait(false);
            }
            catch (WebSocketException)
            {
                // The remote endpoint may already have closed the connection.
            }
            catch (OperationCanceledException)
            {
                // Shutdown is bounded so application exit cannot hang on the close handshake.
            }
        }
        _socket.Dispose();
        _sendGate.Dispose();
    }
}
