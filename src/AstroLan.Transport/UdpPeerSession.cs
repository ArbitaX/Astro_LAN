using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using AstroLan.Core;

namespace AstroLan.Transport;

/// <summary>
/// Exchanges authenticated handshake offers and encrypted IP packets with one known UDP endpoint.
/// The socket is owned by this session. The caller must bind it and obtain the remote endpoint
/// through a trusted rendezvous/signaling process before connecting.
/// </summary>
public sealed class UdpPeerSession : IAsyncDisposable
{
    private const int ReceiveBufferSize = 9000;
    private static readonly TimeSpan HandshakeRetryInterval = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(15);

    private readonly Socket _socket;
    private readonly bool _ownsSocket;
    private readonly IPEndPoint _remoteEndpoint;
    private readonly PeerHandshake _handshake;
    private readonly byte[] _trustedRemoteIdentityPublicKey;
    private readonly Func<ReadOnlyMemory<byte>, ValueTask> _onIpPacket;
    private readonly Func<ReadOnlyMemory<byte>, ValueTask>? _onApplicationMessage;
    private readonly object _establishGate = new();
    private readonly CancellationTokenSource _shutdown = new();
    private CancellationTokenSource? _connectionCancellation;
    private Task? _receiveTask;
    private Task? _keepAliveTask;
    private SecureDatagramProtector? _protector;
    private readonly Action? _onRemoteRestarted;
    private byte[]? _acceptedRemoteOffer;
    private long _lastOfferReplyTicks;
    private int _started;
    private int _disposed;

    public UdpPeerSession(
        Socket socket,
        IPEndPoint remoteEndpoint,
        PeerHandshake handshake,
        ReadOnlySpan<byte> trustedRemoteIdentityPublicKey,
        Func<ReadOnlyMemory<byte>, ValueTask> onIpPacket,
        bool ownsSocket = true,
        Func<ReadOnlyMemory<byte>, ValueTask>? onApplicationMessage = null,
        Action? onRemoteRestarted = null)
    {
        ArgumentNullException.ThrowIfNull(socket);
        ArgumentNullException.ThrowIfNull(remoteEndpoint);
        ArgumentNullException.ThrowIfNull(handshake);
        ArgumentNullException.ThrowIfNull(onIpPacket);
        if (socket.SocketType != SocketType.Dgram || socket.ProtocolType != ProtocolType.Udp)
            throw new ArgumentException("A UDP datagram socket is required.", nameof(socket));
        if (socket.AddressFamily != remoteEndpoint.AddressFamily)
            throw new ArgumentException("Socket and remote endpoint address families must match.", nameof(remoteEndpoint));
        if (trustedRemoteIdentityPublicKey.IsEmpty)
            throw new ArgumentException("A trusted remote identity public key is required.", nameof(trustedRemoteIdentityPublicKey));

        _socket = socket;
        _ownsSocket = ownsSocket;
        _remoteEndpoint = remoteEndpoint;
        _handshake = handshake;
        _trustedRemoteIdentityPublicKey = trustedRemoteIdentityPublicKey.ToArray();
        _onIpPacket = onIpPacket;
        _onApplicationMessage = onApplicationMessage;
        _onRemoteRestarted = onRemoteRestarted;
    }

    public bool IsEstablished => Volatile.Read(ref _protector) is not null;
    public IPEndPoint RemoteEndpoint => new(_remoteEndpoint.Address, _remoteEndpoint.Port);

    /// <summary>Returns the signed local handshake offer for forwarding through signaling.</summary>
    public string GetLocalHandshakeOfferBase64()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        byte[] encoded = PeerHandshakeOfferCodec.Encode(_handshake.LocalOffer);
        try
        {
            return Convert.ToBase64String(encoded);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(encoded);
        }
    }

    /// <summary>
    /// Accepts a base64 handshake offer received from the signaling channel.
    /// Returns false if it is malformed or not signed by the trusted peer identity.
    /// </summary>
    public bool TryAcceptSignaledHandshakeOffer(string offerBase64)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(offerBase64);
        if (offerBase64.Length > 1600)
            return false;

        byte[] encoded;
        try
        {
            encoded = Convert.FromBase64String(offerBase64);
        }
        catch (FormatException)
        {
            return false;
        }

        try
        {
            return TryAcceptHandshakeOffer(encoded);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(encoded);
        }
    }

    /// <summary>
    /// Sends repeated handshake offers to open the peer's NAT mapping while receiving its offer.
    /// This method returns once keys are established; the receive loop remains active until disposal
    /// or cancellation of lifetimeToken. The supplied socket remains owned by this object.
    /// The IP packet memory passed to onIpPacket is valid only until that callback completes.
    /// </summary>
    public async Task ConnectAsync(TimeSpan timeout, CancellationToken lifetimeToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout));
        if (Interlocked.Exchange(ref _started, 1) != 0)
            throw new InvalidOperationException("This UDP peer session has already been started.");

        _connectionCancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken, _shutdown.Token);
        CancellationToken cancellationToken = _connectionCancellation.Token;
        _receiveTask = _ownsSocket ? ReceiveLoopAsync(cancellationToken) : Task.CompletedTask;

        byte[] offer = PeerHandshakeOfferCodec.Encode(_handshake.LocalOffer);
        var stopwatch = Stopwatch.StartNew();
        try
        {
            while (!IsEstablished)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_receiveTask.IsFaulted)
                    await _receiveTask.ConfigureAwait(false);
                if (stopwatch.Elapsed >= timeout)
                    throw new TimeoutException("Peer handshake did not complete before the timeout.");

                int sent = await _socket.SendToAsync(
                    offer.AsMemory(), SocketFlags.None, _remoteEndpoint, cancellationToken).ConfigureAwait(false);
                if (sent != offer.Length)
                    throw new SocketException((int)SocketError.MessageSize);

                // Sending can use up the last of the time; a negative delay would throw, so let the check above report the timeout.
                TimeSpan remaining = timeout - stopwatch.Elapsed;
                if (remaining <= TimeSpan.Zero)
                    continue;
                await Task.Delay(remaining < HandshakeRetryInterval ? remaining : HandshakeRetryInterval,
                    cancellationToken).ConfigureAwait(false);
            }
            _keepAliveTask = KeepAliveLoopAsync(cancellationToken);
        }
        catch
        {
            _connectionCancellation.Cancel();
            await ObserveReceiveTaskAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(offer);
        }
    }

    /// <summary>Sends one IP packet through the established encrypted UDP session.</summary>
    public async ValueTask SendIpPacketAsync(ReadOnlyMemory<byte> ipPacket, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        SecureDatagramProtector protector = Volatile.Read(ref _protector)
            ?? throw new InvalidOperationException("Peer handshake has not completed.");
        if (ipPacket.IsEmpty)
            throw new ArgumentException("An IP packet cannot be empty.", nameof(ipPacket));
        if (ipPacket.Length > ReceiveBufferSize - SecureDatagramProtector.Overhead)
            throw new ArgumentOutOfRangeException(nameof(ipPacket), "IP packet exceeds this transport's configured datagram limit.");

        byte[] datagram = ArrayPool<byte>.Shared.Rent(checked(ipPacket.Length + SecureDatagramProtector.Overhead));
        try
        {
            int datagramLength = protector.Protect(ipPacket.Span, datagram);
            int sent = await _socket.SendToAsync(
                datagram.AsMemory(0, datagramLength), SocketFlags.None, _remoteEndpoint, cancellationToken)
                .ConfigureAwait(false);
            if (sent != datagramLength)
                throw new SocketException((int)SocketError.MessageSize);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(datagram);
            ArrayPool<byte>.Shared.Return(datagram);
        }
    }

    /// <summary>Sends a small authenticated application message through the encrypted peer session.</summary>
    public async ValueTask SendApplicationMessageAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        SecureDatagramProtector protector = Volatile.Read(ref _protector)
            ?? throw new InvalidOperationException("Peer handshake has not completed.");
        if (message.IsEmpty || message.Length > 4096)
            throw new ArgumentOutOfRangeException(nameof(message), "Application messages must contain 1-4096 bytes.");

        byte[] plaintext = ArrayPool<byte>.Shared.Rent(message.Length + 4);
        byte[] datagram = ArrayPool<byte>.Shared.Rent(message.Length + 4 + SecureDatagramProtector.Overhead);
        try
        {
            plaintext[0] = 0x41; plaintext[1] = 0x4c; plaintext[2] = 0x43; plaintext[3] = 1;
            message.Span.CopyTo(plaintext.AsSpan(4));
            int datagramLength = protector.Protect(plaintext.AsSpan(0, message.Length + 4), datagram);
            int sent = await _socket.SendToAsync(datagram.AsMemory(0, datagramLength), SocketFlags.None,
                _remoteEndpoint, cancellationToken).ConfigureAwait(false);
            if (sent != datagramLength)
                throw new SocketException((int)SocketError.MessageSize);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            CryptographicOperations.ZeroMemory(datagram);
            ArrayPool<byte>.Shared.Return(plaintext);
            ArrayPool<byte>.Shared.Return(datagram);
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        byte[] receiveBuffer = ArrayPool<byte>.Shared.Rent(ReceiveBufferSize);
        EndPoint sourceTemplate = _remoteEndpoint.AddressFamily == AddressFamily.InterNetworkV6
            ? new IPEndPoint(IPAddress.IPv6Any, 0)
            : new IPEndPoint(IPAddress.Any, 0);
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                SocketReceiveFromResult result;
                try
                {
                    result = await _socket.ReceiveFromAsync(
                        receiveBuffer.AsMemory(0, ReceiveBufferSize),
                        SocketFlags.None,
                        sourceTemplate,
                        cancellationToken).ConfigureAwait(false);
                }
                catch (SocketException exception) when (exception.SocketErrorCode == SocketError.MessageSize)
                {
                    continue;
                }

                if (result.RemoteEndPoint is not IPEndPoint source || !source.Equals(_remoteEndpoint))
                    continue;

                await ProcessDatagramAsync(
                    receiveBuffer.AsMemory(0, result.ReceivedBytes),
                    result.RemoteEndPoint as IPEndPoint,
                    cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Expected during shutdown.
        }
        finally
        {
            CryptographicOperations.ZeroMemory(receiveBuffer);
            ArrayPool<byte>.Shared.Return(receiveBuffer);
        }
    }

    /// <summary>Processes one datagram dispatched by a shared-socket owner.</summary>
    public async ValueTask<bool> ProcessDatagramAsync(
        ReadOnlyMemory<byte> datagramMemory,
        IPEndPoint? source,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (source is null || !source.Equals(_remoteEndpoint) || datagramMemory.IsEmpty)
            return false;

        if (IsHandshakeOffer(datagramMemory.Span))
            return TryAcceptHandshakeOffer(datagramMemory.Span);

        SecureDatagramProtector? protector = Volatile.Read(ref _protector);
        if (protector is null || datagramMemory.Length <= SecureDatagramProtector.Overhead)
            return false;

        byte[] plaintext = ArrayPool<byte>.Shared.Rent(datagramMemory.Length - SecureDatagramProtector.Overhead);
        try
        {
            if (!protector.TryUnprotect(datagramMemory.Span, plaintext, out int plaintextLength))
                return false;
            if (plaintextLength == 1 && plaintext[0] == 0)
                return true;
            cancellationToken.ThrowIfCancellationRequested();
            if (plaintextLength > 4 && plaintext[0] == 0x41 && plaintext[1] == 0x4c && plaintext[2] == 0x43 && plaintext[3] == 1)
            {
                if (_onApplicationMessage is null)
                    return false;
                await _onApplicationMessage(plaintext.AsMemory(4, plaintextLength - 4)).ConfigureAwait(false);
                return true;
            }
            await _onIpPacket(plaintext.AsMemory(0, plaintextLength)).ConfigureAwait(false);
            return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            ArrayPool<byte>.Shared.Return(plaintext);
        }
    }

    private async Task KeepAliveLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(KeepAliveInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
                await SendKeepAliveAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Expected during session shutdown.
        }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
        {
            // The owning hub can close the socket while stopping the session.
        }
        catch (SocketException) when (cancellationToken.IsCancellationRequested)
        {
            // The socket is being closed as part of session shutdown.
        }
    }

    private async ValueTask SendKeepAliveAsync(CancellationToken cancellationToken)
    {
        SecureDatagramProtector? protector = Volatile.Read(ref _protector);
        if (protector is null)
            return;
        byte[] datagram = ArrayPool<byte>.Shared.Rent(SecureDatagramProtector.Overhead + 1);
        try
        {
            int length = protector.Protect([0], datagram);
            int sent = await _socket.SendToAsync(
                datagram.AsMemory(0, length), SocketFlags.None, _remoteEndpoint, cancellationToken).ConfigureAwait(false);
            if (sent != length)
                throw new SocketException((int)SocketError.MessageSize);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(datagram);
            ArrayPool<byte>.Shared.Return(datagram);
        }
    }

    internal static bool IsHandshakeOffer(ReadOnlySpan<byte> datagram) =>
        datagram.Length >= 4 && datagram[0] == 0x41 && datagram[1] == 0x4C && datagram[2] == 1 && datagram[3] == 1;

    private bool TryAcceptHandshakeOffer(ReadOnlySpan<byte> encoded)
    {
        lock (_establishGate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (IsEstablished)
            {
                // The handshake is symmetric and each side stops sending offers once it is established.
                // A repeated copy of the offer we accepted means the peer has not received ours yet: answer it.
                if (_acceptedRemoteOffer is not null && encoded.SequenceEqual(_acceptedRemoteOffer))
                {
                    ReplyWithLocalOffer();
                    return true;
                }
                // A different offer means the peer started a new handshake (its old attempt timed out),
                // so the keys of this session are stale on its side.
                if (PeerHandshakeOfferCodec.TryDecode(encoded, out _))
                    _onRemoteRestarted?.Invoke();
                return false;
            }
            if (!PeerHandshakeOfferCodec.TryDecode(encoded, out PeerHandshakeOffer? remoteOffer) || remoteOffer is null)
                return false;

            try
            {
                using PeerSessionKeys keys = _handshake.Complete(remoteOffer, _trustedRemoteIdentityPublicKey);
                Volatile.Write(ref _protector, keys.CreateProtector());
                _acceptedRemoteOffer = encoded.ToArray();
                ReplyWithLocalOffer();
                return true;
            }
            catch (CryptographicException)
            {
                // Ignore unauthenticated offers. UDP retries or signaling can deliver another copy.
                return false;
            }
        }
    }

    private void ReplyWithLocalOffer()
    {
        long now = Stopwatch.GetTimestamp();
        long last = Interlocked.Read(ref _lastOfferReplyTicks);
        if (last != 0 && Stopwatch.GetElapsedTime(last, now) < HandshakeRetryInterval)
            return;
        Interlocked.Exchange(ref _lastOfferReplyTicks, now);
        byte[] offer = PeerHandshakeOfferCodec.Encode(_handshake.LocalOffer);
        _ = SendOfferAsync(offer);

        async Task SendOfferAsync(byte[] datagram)
        {
            try
            {
                await _socket.SendToAsync(datagram, SocketFlags.None, _remoteEndpoint, _shutdown.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is SocketException or ObjectDisposedException or OperationCanceledException)
            {
                // Best effort: the peer retransmits its offer, which triggers another reply.
            }
            finally
            {
                CryptographicOperations.ZeroMemory(datagram);
            }
        }
    }

    private async Task ObserveReceiveTaskAsync()
    {
        if (_receiveTask is null)
            return;
        try
        {
            await _receiveTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected after cancellation.
        }
        catch (ObjectDisposedException)
        {
            // Expected when disposal closes the socket to unblock receive.
        }
        catch (SocketException) when (Volatile.Read(ref _disposed) != 0)
        {
            // Closing a socket can surface as a platform-specific socket error.
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _shutdown.Cancel();
        _connectionCancellation?.Cancel();
        if (_ownsSocket)
            _socket.Dispose();
        await ObserveReceiveTaskAsync().ConfigureAwait(false);
        if (_keepAliveTask is not null)
        {
            try
            {
                await _keepAliveTask.ConfigureAwait(false);
            }
            catch (SocketException) when (Volatile.Read(ref _disposed) != 0)
            {
                // Closing a socket can surface as a platform-specific send error.
            }
        }
        lock (_establishGate)
        {
            Interlocked.Exchange(ref _protector, null)?.Dispose();
            _handshake.Dispose();
        }
        CryptographicOperations.ZeroMemory(_trustedRemoteIdentityPublicKey);
        _connectionCancellation?.Dispose();
        _shutdown.Dispose();
    }
}
