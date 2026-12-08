using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Buffers.Binary;
using AstroLan.Core;
using AstroLan.Signaling;
using AstroLan.Transport;
using AstroLan.Tun;

namespace AstroLan.Daemon;

/// <summary>Coordinates trusted candidate-based UDP sessions while leaving socket reads to UdpPeerHub.</summary>
public sealed class PeerConnectionCoordinator : IAsyncDisposable
{
    private static readonly TimeSpan CandidateTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan CandidateRetryDelay = TimeSpan.FromSeconds(3);

    private readonly ulong _localPeerId;
    private readonly string _networkId;
    private readonly PeerIdentity _identity;
    private readonly PeerTrustStore _trustStore;
    private readonly IReadOnlyDictionary<AddressFamily, UdpPeerHub> _hubs;
    private readonly Action<string> _log;
    private readonly VirtualNetworkHost? _virtualNetwork;
    private readonly IReadOnlyDictionary<ulong, IPAddress> _virtualPeerAddresses;
    private readonly CancellationToken _lifetimeToken;
    private readonly Action<ulong, ReadOnlyMemory<byte>>? _onApplicationMessage;
    private readonly bool _trustNewRoomMembers;
    private readonly bool _autoVirtualAddresses;
    private readonly ConcurrentDictionary<ulong, PeerState> _peers = new();

    public PeerConnectionCoordinator(
        ulong localPeerId,
        string networkId,
        PeerIdentity identity,
        PeerTrustStore trustStore,
        IReadOnlyDictionary<AddressFamily, UdpPeerHub> hubs,
        Action<string> log,
        VirtualNetworkHost? virtualNetwork = null,
        IReadOnlyDictionary<ulong, IPAddress>? virtualPeerAddresses = null,
        CancellationToken lifetimeToken = default,
        Action<ulong, ReadOnlyMemory<byte>>? onApplicationMessage = null,
        bool trustNewRoomMembers = false,
        bool autoVirtualAddresses = false)
    {
        if (localPeerId == 0)
            throw new ArgumentOutOfRangeException(nameof(localPeerId));
        ArgumentException.ThrowIfNullOrWhiteSpace(networkId);
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(trustStore);
        ArgumentNullException.ThrowIfNull(hubs);
        ArgumentNullException.ThrowIfNull(log);
        _localPeerId = localPeerId;
        _networkId = networkId;
        _identity = identity;
        _trustStore = trustStore;
        _hubs = hubs;
        _log = log;
        _virtualNetwork = virtualNetwork;
        _virtualPeerAddresses = virtualPeerAddresses ?? new Dictionary<ulong, IPAddress>();
        _lifetimeToken = lifetimeToken;
        _onApplicationMessage = onApplicationMessage;
        _trustNewRoomMembers = trustNewRoomMembers;
        _autoVirtualAddresses = autoVirtualAddresses;
        foreach (UdpPeerHub hub in hubs.Values)
            hub.UnknownOfferReceived = OnUnknownOffer;
    }

    /// <summary>
    /// A known peer's offer arrived from an address it did not announce: its NAT (often a mobile network) gives every
    /// destination its own port, so its announced addresses are useless to us, but this one reaches it. Try it as a
    /// candidate. Only peers whose identity is already pinned are considered, and the session verifies the signature.
    /// </summary>
    private void OnUnknownOffer(IPEndPoint source, ReadOnlyMemory<byte> datagram)
    {
        const int MaximumCandidates = 32;
        if (!PeerHandshakeOfferCodec.TryDecode(datagram.Span, out PeerHandshakeOffer? offer) || offer is null ||
            offer.ReceiverPeerId != _localPeerId || !_peers.TryGetValue(offer.SenderPeerId, out PeerState? state))
            return;
        lock (state.Gate)
        {
            if (state.Disposed || state.Connected || state.PublicKey is null ||
                !CryptographicOperations.FixedTimeEquals(state.PublicKey, offer.IdentityPublicKey.Span) ||
                state.Candidates.Contains(source) || state.Candidates.Count >= MaximumCandidates)
                return;
            state.Candidates.Add(source);
            _log($"Peer {offer.SenderPeerId} reached us from {source}, an address it did not announce; trying it.");
            StartWorkerIfNeeded(offer.SenderPeerId, state);
            if (state.WorkerRunning)
                state.CandidateSignal.Release();
        }
    }

    /// <summary>Raised (on a worker thread) each time an encrypted session with a peer is established.</summary>
    public event Action<ulong>? PeerConnected;

    public async Task<bool> SendApplicationMessageToAsync(ulong peerId, ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default)
    {
        if (!_peers.TryGetValue(peerId, out PeerState? state))
            return false;
        UdpPeerSession? session;
        lock (state.Gate) session = state.Session;
        if (session is null || !session.IsEstablished)
            return false;
        try
        {
            await session.SendApplicationMessageAsync(message, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException or SocketException)
        {
            return false;
        }
    }

    public async Task<int> SendApplicationMessageAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_lifetimeToken.IsCancellationRequested, this);
        KeyValuePair<ulong, PeerState>[] connected = _peers.ToArray()
            .Where(static pair => pair.Value.Session is { IsEstablished: true }).ToArray();
        int sentCount = 0;
        foreach ((ulong peerId, PeerState state) in connected)
        {
            cancellationToken.ThrowIfCancellationRequested();
            UdpPeerSession? session;
            lock (state.Gate) session = state.Session;
            if (session is null || !session.IsEstablished)
                continue;
            try
            {
                await session.SendApplicationMessageAsync(message, cancellationToken).ConfigureAwait(false);
                sentCount++;
            }
            catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException or SocketException)
            {
                _log($"Could not send an encrypted message to peer {peerId}: {exception.Message}");
            }
        }
        return sentCount;
    }

    public bool UpdatePeerIdentity(ulong peerId, string encodedPublicKey)
    {
        if (peerId == 0 || peerId == _localPeerId || string.IsNullOrWhiteSpace(encodedPublicKey) || encodedPublicKey.Length > 256)
            return false;

        byte[] publicKey;
        try
        {
            publicKey = Convert.FromBase64String(encodedPublicKey);
        }
        catch (FormatException)
        {
            return false;
        }

        try
        {
            if (!_trustStore.ContainsPeer(peerId) && _trustNewRoomMembers)
            {
                string fingerprint = Convert.ToHexString(SHA256.HashData(publicKey)).ToLowerInvariant();
                _trustStore.TrustFingerprint(peerId, fingerprint);
                _log($"First-seen key for room peer {peerId} was trusted automatically (SHA-256 {fingerprint}).");
            }

            if (!_trustStore.IsTrusted(peerId, publicKey))
            {
                _log($"Peer {peerId} identity is not pinned; direct connection is disabled.");
                return false;
            }

            PeerState state = _peers.GetOrAdd(peerId, static _ => new PeerState());
            lock (state.Gate)
            {
                if (state.Disposed)
                    return false;
                if (state.PublicKey is not null && !CryptographicOperations.FixedTimeEquals(state.PublicKey, publicKey))
                {
                    _log($"Peer {peerId} changed identity during this run; refusing its candidates.");
                    return false;
                }
                state.PublicKey ??= publicKey.ToArray();
                StartWorkerIfNeeded(peerId, state);
                if (state.WorkerRunning)
                    state.CandidateSignal.Release();
            }
            return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(publicKey);
        }
    }

    public void UpdateCandidate(ulong peerId, PeerEndpointCandidate candidate)
    {
        if (peerId == 0 || peerId == _localPeerId || !TryParseCandidate(candidate, out IPEndPoint? endpoint))
            return;
        PeerState state = _peers.GetOrAdd(peerId, static _ => new PeerState());
        lock (state.Gate)
        {
            if (state.Disposed || state.Connected || state.Candidates.Contains(endpoint!))
                return;
            state.Candidates.Add(endpoint!);
            StartWorkerIfNeeded(peerId, state);
            if (state.WorkerRunning)
                state.CandidateSignal.Release();
        }
    }

    private void StartWorkerIfNeeded(ulong peerId, PeerState state)
    {
        if (state.Disposed || state.WorkerRunning || state.Connected || state.PublicKey is null || state.Candidates.Count == 0)
            return;
        state.WorkerRunning = true;
        state.WorkerTask = Task.Run(() => RunCandidateWorkerAsync(peerId, state));
    }

    private async Task RunCandidateWorkerAsync(ulong peerId, PeerState state)
    {
        using var workerCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeToken, state.Lifetime.Token);
        using var raceCancellation = CancellationTokenSource.CreateLinkedTokenSource(workerCancellation.Token);
        CancellationToken token = workerCancellation.Token;
        var attemptedThisRound = new HashSet<IPEndPoint>();
        var active = new List<Task<CandidateConnection?>>();
        Task waitSignalTask = state.CandidateSignal.WaitAsync(token);
        CandidateConnection? winner = null;
        bool keepWinner = false;

        try
        {
            while (!token.IsCancellationRequested)
            {
                IPEndPoint[] newCandidates;
                byte[]? remoteIdentity;
                lock (state.Gate)
                {
                    if (state.Connected || state.Disposed || state.PublicKey is null)
                        return;
                    remoteIdentity = state.PublicKey.ToArray();
                    newCandidates = state.Candidates
                        .Where(candidate => _hubs.ContainsKey(candidate.AddressFamily) && !attemptedThisRound.Contains(candidate))
                        .ToArray();
                    attemptedThisRound.UnionWith(newCandidates);
                }

                try
                {
                    foreach (IPEndPoint candidate in newCandidates)
                    {
                        byte[] identityCopy = remoteIdentity.ToArray();
                        // Attempts are not cancelled when another candidate wins (see AdoptExtraSessionsAsync),
                        // only when the peer is removed.
                        active.Add(TryConnectCandidateWithCleanupAsync(peerId, candidate, identityCopy, state.Lifetime.Token));
                    }
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(remoteIdentity);
                }

                if (active.Count == 0)
                {
                    Task delayTask = Task.Delay(CandidateRetryDelay, token);
                    Task completed = await Task.WhenAny(waitSignalTask, delayTask).ConfigureAwait(false);
                    if (completed == waitSignalTask)
                    {
                        await waitSignalTask.ConfigureAwait(false);
                        waitSignalTask = state.CandidateSignal.WaitAsync(token);
                    }
                    else
                    {
                        attemptedThisRound.Clear();
                    }
                    continue;
                }

                var waitList = new List<Task>(active.Count + 1);
                waitList.AddRange(active);
                waitList.Add(waitSignalTask);
                Task finished = await Task.WhenAny(waitList).ConfigureAwait(false);
                if (finished == waitSignalTask)
                {
                    await waitSignalTask.ConfigureAwait(false);
                    waitSignalTask = state.CandidateSignal.WaitAsync(token);
                    continue;
                }

                var finishedAttempt = (Task<CandidateConnection?>)finished;
                active.Remove(finishedAttempt);
                winner = await finishedAttempt.ConfigureAwait(false);
                if (winner is null)
                    continue;

                token.ThrowIfCancellationRequested();
                // Each side picks its winner independently, so the two winners can be different paths
                // (for example IPv6 one way and IPv4 the other). Let the other attempts finish and keep every
                // session that completes: then the path the peer sends on is also open on this side.
                Task<CandidateConnection?>[] stragglers = active.ToArray();
                active.Clear();


                bool addedToMesh = false;
                if (_virtualNetwork is not null)
                {
                    if (!_virtualPeerAddresses.TryGetValue(peerId, out IPAddress? virtualAddress) && _autoVirtualAddresses)
                        virtualAddress = VirtualAddressPlan.ForPeer(peerId);
                    if (virtualAddress is null)
                    {
                        _log($"Peer {peerId} has no --peer-ip mapping; its encrypted session will not carry LAN packets.");
                    }
                    else if (!_virtualNetwork.TryAddEstablishedPeer(peerId, virtualAddress, winner.Session))
                    {
                        _log($"Peer {peerId} could not be added to the virtual IPv4 mesh (address {virtualAddress} may already be in use).");
                    }
                    else
                    {
                        addedToMesh = true;
                        _log($"Peer {peerId} is reachable at virtual address {virtualAddress}.");
                    }
                }

                lock (state.Gate)
                {
                    state.Connected = true;
                    state.ConnectedEndpoint = winner.Endpoint;
                    state.Session = winner.Session;
                    state.WorkerRunning = false;
                }
                keepWinner = true;
                _ = AdoptExtraSessionsAsync(state, stragglers);
                string stateDescription = _virtualNetwork is null
                    ? "TUN is disabled"
                    : addedToMesh ? "virtual IPv4 forwarding is active" : "no virtual route is installed";
                _log($"Secure UDP peer session established with peer {peerId} at {winner.Endpoint}; {stateDescription}.");
                PeerConnected?.Invoke(peerId);
                return;
            }
        }
        catch (Exception exception) when (exception is CryptographicException or ObjectDisposedException)
        {
            _log($"Peer {peerId} connection setup failed: {exception.Message}");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Expected when a peer leaves or the daemon shuts down.
        }
        catch (Exception exception)
        {
            _log($"Peer {peerId} connection worker failed: {exception.Message}");
        }
        finally
        {
            raceCancellation.Cancel();
            if (active.Count > 0)
            {
                try
                {
                    CandidateConnection?[] completed = await Task.WhenAll(active).ConfigureAwait(false);
                    foreach (CandidateConnection? duplicate in completed)
                        if (duplicate is not null)
                            await _hubs[duplicate.Endpoint.AddressFamily].RemoveAsync(duplicate.Endpoint).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (raceCancellation.IsCancellationRequested)
                {
                    // Losing candidate checks are expected to stop after a winner or shutdown.
                }
            }
            if (winner is not null && !keepWinner)
                await _hubs[winner.Endpoint.AddressFamily].RemoveAsync(winner.Endpoint).ConfigureAwait(false);
            try { await waitSignalTask.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            lock (state.Gate)
            {
                if (!state.Connected)
                    state.WorkerRunning = false;
            }
        }
    }

    private async Task AdoptExtraSessionsAsync(PeerState state, Task<CandidateConnection?>[] attempts)
    {
        foreach (Task<CandidateConnection?> attempt in attempts)
        {
            CandidateConnection? connection;
            try { connection = await attempt.ConfigureAwait(false); }
            catch (Exception) { continue; }
            if (connection is null)
                continue;
            bool keep;
            lock (state.Gate)
            {
                keep = !state.Disposed && state.Connected && !connection.Endpoint.Equals(state.ConnectedEndpoint);
                if (keep)
                    state.ExtraEndpoints.Add(connection.Endpoint);
            }
            if (!keep && _hubs.TryGetValue(connection.Endpoint.AddressFamily, out UdpPeerHub? hub))
            {
                try { await hub.RemoveAsync(connection.Endpoint).ConfigureAwait(false); }
                catch (ObjectDisposedException) { }
            }
        }
    }

    private async Task RemoveExtraSessionsAsync(PeerState state)
    {
        IPEndPoint[] extras;
        lock (state.Gate)
        {
            extras = state.ExtraEndpoints.ToArray();
            state.ExtraEndpoints.Clear();
        }
        foreach (IPEndPoint extra in extras)
        {
            if (!_hubs.TryGetValue(extra.AddressFamily, out UdpPeerHub? hub))
                continue;
            try { await hub.RemoveAsync(extra).ConfigureAwait(false); }
            catch (ObjectDisposedException) { }
        }
    }

    private async Task<CandidateConnection?> TryConnectCandidateWithCleanupAsync(
        ulong peerId,
        IPEndPoint endpoint,
        byte[] remoteIdentity,
        CancellationToken cancellationToken)
    {
        try
        {
            return await TryConnectCandidateAsync(peerId, endpoint, remoteIdentity, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(remoteIdentity);
        }
    }

    private async Task<CandidateConnection?> TryConnectCandidateAsync(
        ulong peerId,
        IPEndPoint endpoint,
        byte[] remoteIdentity,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!_hubs.TryGetValue(endpoint.AddressFamily, out UdpPeerHub? hub))
                return null;
            PeerHandshake handshake = _identity.CreateHandshake(
                _localPeerId, peerId, CreatePairSessionId(_networkId, _localPeerId, peerId));
                        Func<ReadOnlyMemory<byte>, ValueTask> packetHandler = _virtualNetwork is null
                ? static _ => ValueTask.CompletedTask
                : _virtualNetwork.CreatePeerPacketHandler(peerId);
            UdpPeerSession session = hub.CreateSession(endpoint, handshake, remoteIdentity, packetHandler,
                payload =>
                {
                    _onApplicationMessage?.Invoke(peerId, payload);
                    return ValueTask.CompletedTask;
                },
                () => _ = Task.Run(() => ReconnectPeerAsync(peerId, endpoint)));
            await hub.ConnectAsync(session, CandidateTimeout, cancellationToken).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested)
            {
                await hub.RemoveAsync(endpoint).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }
            return new CandidateConnection(endpoint, session);
        }
        catch (Exception exception) when (exception is TimeoutException or SocketException or OperationCanceledException or InvalidOperationException or CryptographicException or ArgumentException)
        {
            if (exception is not OperationCanceledException)
                _log($"Direct candidate {endpoint} for peer {peerId} failed: {exception.Message}");
            return null;
        }
    }

    /// <summary>Drops a stale established session after the peer restarted its handshake, then reconnects.</summary>
    private async Task ReconnectPeerAsync(ulong peerId, IPEndPoint endpoint)
    {
        if (!_peers.TryGetValue(peerId, out PeerState? state))
            return;
        lock (state.Gate)
        {
            if (state.Disposed || !state.Connected || !endpoint.Equals(state.ConnectedEndpoint))
                return;
            state.Connected = false;
            state.ConnectedEndpoint = null;
            state.Session = null;
        }
        _log($"Peer {peerId} restarted its handshake; reconnecting.");
        await RemoveExtraSessionsAsync(state).ConfigureAwait(false);
        try
        {
            if (_virtualNetwork is not null)
                await _virtualNetwork.Mesh.RemovePeerAsync(peerId).ConfigureAwait(false);
            if (_hubs.TryGetValue(endpoint.AddressFamily, out UdpPeerHub? hub))
                await hub.RemoveAsync(endpoint).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException)
        {
            return;
        }
        lock (state.Gate)
        {
            if (state.Disposed)
                return;
            StartWorkerIfNeeded(peerId, state);
        }
    }

    public async ValueTask RemovePeerAsync(ulong peerId)
    {
        if (!_peers.TryRemove(peerId, out PeerState? state))
            return;
        Task? workerTask;
        lock (state.Gate)
        {
            state.Disposed = true;
            workerTask = state.WorkerTask;
        }
        state.Lifetime.Cancel();
        IPEndPoint? connectedEndpoint;
        if (workerTask is not null)
            await workerTask.ConfigureAwait(false);
        lock (state.Gate)
        {
            connectedEndpoint = state.ConnectedEndpoint;
            state.Session = null;
        }
        if (_virtualNetwork is not null)
            await _virtualNetwork.Mesh.RemovePeerAsync(peerId).ConfigureAwait(false);
        await RemoveExtraSessionsAsync(state).ConfigureAwait(false);
        if (connectedEndpoint is not null && _hubs.TryGetValue(connectedEndpoint.AddressFamily, out UdpPeerHub? hub))
            await hub.RemoveAsync(connectedEndpoint).ConfigureAwait(false);
        lock (state.Gate)
        {
            if (state.PublicKey is not null)
                CryptographicOperations.ZeroMemory(state.PublicKey);
            state.PublicKey = null;
        }
        state.CandidateSignal.Dispose();
        state.Lifetime.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (ulong peerId in _peers.Keys)
            await RemovePeerAsync(peerId).ConfigureAwait(false);
    }

    private static bool TryParseCandidate(PeerEndpointCandidate candidate, out IPEndPoint? endpoint)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        endpoint = null;
        if (candidate.Port is < 1 or > ushort.MaxValue || candidate.Kind is not ("host" or "server-reflexive") ||
            !IPAddress.TryParse(candidate.Address, out IPAddress? address) || IPAddress.IsLoopback(address) ||
            address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) || address.IsIPv6Multicast || address.IsIPv6LinkLocal)
            return false;
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            byte[] bytes = address.GetAddressBytes();
            if (bytes[0] is >= 224 and <= 239 || bytes[0] == 169 && bytes[1] == 254)
                return false;
        }
        endpoint = new IPEndPoint(address, candidate.Port);
        return true;
    }

    private static ulong CreatePairSessionId(string networkId, ulong firstPeerId, ulong secondPeerId)
    {
        byte[] network = Encoding.UTF8.GetBytes(networkId);
        byte[] material = new byte[network.Length + 1 + sizeof(ulong) * 2];
        network.CopyTo(material, 0);
        int offset = network.Length + 1;
        BinaryPrimitives.WriteUInt64BigEndian(material.AsSpan(offset), Math.Min(firstPeerId, secondPeerId));
        BinaryPrimitives.WriteUInt64BigEndian(material.AsSpan(offset + sizeof(ulong)), Math.Max(firstPeerId, secondPeerId));
        byte[] hash = SHA256.HashData(material);
        try
        {
            ulong sessionId = BinaryPrimitives.ReadUInt64BigEndian(hash);
            return sessionId == 0 ? 1UL : sessionId;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(material);
            CryptographicOperations.ZeroMemory(hash);
            CryptographicOperations.ZeroMemory(network);
        }
    }

    private sealed class PeerState
    {
        public object Gate { get; } = new();
        public List<IPEndPoint> Candidates { get; } = [];
        public SemaphoreSlim CandidateSignal { get; } = new(0);
        public byte[]? PublicKey { get; set; }
        public bool WorkerRunning { get; set; }
        public bool Connected { get; set; }
        public bool Disposed { get; set; }
        public IPEndPoint? ConnectedEndpoint { get; set; }
        public List<IPEndPoint> ExtraEndpoints { get; } = [];
        public UdpPeerSession? Session { get; set; }
        public CancellationTokenSource Lifetime { get; } = new();
        public Task? WorkerTask { get; set; }
    }

    private sealed record CandidateConnection(IPEndPoint Endpoint, UdpPeerSession Session);
}
