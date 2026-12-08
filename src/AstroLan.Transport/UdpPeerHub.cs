using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace AstroLan.Transport;

/// <summary>
/// Owns one bound UDP socket and its sole receive loop, dispatching datagrams to sessions by
/// exact remote endpoint. Use one hub per address family so concurrent peers never race reads.
/// </summary>
public sealed class UdpPeerHub : IAsyncDisposable
{
    private const int ReceiveBufferSize = 9000;

    private readonly Socket _socket;
    private readonly ConcurrentDictionary<IPEndPoint, UdpPeerSession> _sessions = new();
    private readonly CancellationTokenSource _shutdown = new();
    private const int UnknownOffersPerSecond = 20;
    private long _unknownOfferWindowStart;
    private int _unknownOffersInWindow;
    private CancellationTokenRegistration _lifetimeRegistration;
    private Task? _receiveTask;
    private int _started;
    private int _disposed;

    public UdpPeerHub(Socket boundSocket)
    {
        ArgumentNullException.ThrowIfNull(boundSocket);
        if (boundSocket.SocketType != SocketType.Dgram || boundSocket.ProtocolType != ProtocolType.Udp ||
            boundSocket.LocalEndPoint is not IPEndPoint)
            throw new ArgumentException("A bound UDP socket is required.", nameof(boundSocket));
        _socket = boundSocket;
    }

    public int SessionCount => _sessions.Count;

    /// <summary>
    /// Called with a handshake offer that came from an address no session is registered for: the remote side's NAT
    /// gave its packets an address it could not announce (a peer-reflexive candidate, as in ICE). The receiver may add
    /// that address as a candidate; the session it then creates still verifies the offer's signature. Rate-limited, and
    /// called on the receive loop, so it must return quickly.
    /// </summary>
    public Action<IPEndPoint, ReadOnlyMemory<byte>>? UnknownOfferReceived { get; set; }

    public UdpPeerSession CreateSession(
        IPEndPoint remoteEndpoint,
        AstroLan.Core.PeerHandshake handshake,
        ReadOnlySpan<byte> trustedRemoteIdentityPublicKey,
        Func<ReadOnlyMemory<byte>, ValueTask> onIpPacket,
        Func<ReadOnlyMemory<byte>, ValueTask>? onApplicationMessage = null,
        Action? onRemoteRestarted = null)
    {
        ArgumentNullException.ThrowIfNull(remoteEndpoint);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return new UdpPeerSession(_socket, remoteEndpoint, handshake, trustedRemoteIdentityPublicKey,
            onIpPacket, ownsSocket: false, onApplicationMessage, onRemoteRestarted);
    }

    public void Start(CancellationToken lifetimeToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Interlocked.Exchange(ref _started, 1) != 0)
            throw new InvalidOperationException("UDP peer hub has already been started.");
        if (lifetimeToken.CanBeCanceled)
            _lifetimeRegistration = lifetimeToken.Register(static state => ((CancellationTokenSource)state!).Cancel(), _shutdown);
        _receiveTask = ReceiveLoopAsync(_shutdown.Token);
    }

    /// <summary>Registers a session and performs its repeated authenticated UDP hole-punch offers.</summary>
    public async Task ConnectAsync(UdpPeerSession session, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Volatile.Read(ref _started) == 0)
            throw new InvalidOperationException("Start the UDP peer hub before connecting sessions.");
        IPEndPoint remote = session.RemoteEndpoint;
        if (!_sessions.TryAdd(remote, session))
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw new InvalidOperationException($"A UDP session for {remote} is already registered.");
        }
        try
        {
            await session.ConnectAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _sessions.TryRemove(new KeyValuePair<IPEndPoint, UdpPeerSession>(remote, session));
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async ValueTask<bool> RemoveAsync(IPEndPoint remoteEndpoint)
    {
        ArgumentNullException.ThrowIfNull(remoteEndpoint);
        if (!_sessions.TryRemove(remoteEndpoint, out UdpPeerSession? session))
            return false;
        await session.DisposeAsync().ConfigureAwait(false);
        return true;
    }

    private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        byte[] receiveBuffer = new byte[ReceiveBufferSize];
        EndPoint sourceTemplate = _socket.AddressFamily == AddressFamily.InterNetworkV6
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
                        receiveBuffer.AsMemory(), SocketFlags.None, sourceTemplate, cancellationToken).ConfigureAwait(false);
                }
                catch (SocketException exception) when (exception.SocketErrorCode == SocketError.MessageSize)
                {
                    continue;
                }

                if (result.RemoteEndPoint is not IPEndPoint remote)
                    continue;
                if (!_sessions.TryGetValue(remote, out UdpPeerSession? session))
                {
                    ReadOnlyMemory<byte> datagram = receiveBuffer.AsMemory(0, result.ReceivedBytes);
                    if (UnknownOfferReceived is { } onUnknownOffer && UdpPeerSession.IsHandshakeOffer(datagram.Span) &&
                        TakeUnknownOfferSlot())
                        onUnknownOffer(remote, datagram.ToArray()); // A copy: the buffer is reused for the next datagram.
                    continue;
                }
                await session.ProcessDatagramAsync(
                    receiveBuffer.AsMemory(0, result.ReceivedBytes), remote, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Expected during hub shutdown.
        }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
        {
            // Closing the owned socket unblocks ReceiveFromAsync.
        }
        finally
        {
            Array.Clear(receiveBuffer);
        }
    }

    /// <summary>Allows at most <see cref="UnknownOffersPerSecond"/> unknown-address offers per second.</summary>
    private bool TakeUnknownOfferSlot()
    {
        long now = Environment.TickCount64;
        if (now - _unknownOfferWindowStart >= 1000)
        {
            _unknownOfferWindowStart = now;
            _unknownOffersInWindow = 0;
        }
        return ++_unknownOffersInWindow <= UnknownOffersPerSecond;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _shutdown.Cancel();
        _lifetimeRegistration.Dispose();
        _socket.Dispose();
        if (_receiveTask is not null)
        {
            try
            {
                await _receiveTask.ConfigureAwait(false);
            }
            catch (SocketException) when (_shutdown.IsCancellationRequested)
            {
                // Closing a socket can surface as a platform-specific cancellation error.
            }
        }
        foreach (KeyValuePair<IPEndPoint, UdpPeerSession> item in _sessions.ToArray())
            if (_sessions.TryRemove(item))
                await item.Value.DisposeAsync().ConfigureAwait(false);
        _shutdown.Dispose();
    }
}
