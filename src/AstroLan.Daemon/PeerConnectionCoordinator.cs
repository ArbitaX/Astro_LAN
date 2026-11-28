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
    private static readonly TimeSpan CandidateTimeout = TimeSpan.FromSeconds(6);

    private readonly ulong _localPeerId;
    private readonly string _networkId;
    private readonly PeerIdentity _identity;
    private readonly PeerTrustStore _trustStore;
    private readonly IReadOnlyDictionary<AddressFamily, UdpPeerHub> _hubs;
    private readonly Action<string> _log;
    private readonly WindowsVirtualNetworkHost? _virtualNetwork;
    private readonly IReadOnlyDictionary<ulong, IPAddress> _virtualPeerAddresses;
    private readonly CancellationToken _lifetimeToken;
    private readonly ConcurrentDictionary<ulong, PeerState> _peers = new();

    public PeerConnectionCoordinator(
        ulong localPeerId,
        string networkId,
        PeerIdentity identity,
        PeerTrustStore trustStore,
        IReadOnlyDictionary<AddressFamily, UdpPeerHub> hubs,
        Action<string> log,
        WindowsVirtualNetworkHost? virtualNetwork = null,
        IReadOnlyDictionary<ulong, IPAddress>? virtualPeerAddresses = null,
        CancellationToken lifetimeToken = default)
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
            if (!_trustStore.IsTrusted(peerId, publicKey))
            {
                _log($"Peer {peerId} identity is not pinned; direct connection is disabled.");
                return false;
            }

            PeerState state = _peers.GetOrAdd(peerId, static _ => new PeerState());
            lock (state.Gate)
            {
                if (state.PublicKey is not null && !CryptographicOperations.FixedTimeEquals(state.PublicKey, publicKey))
                {
                    _log($"Peer {peerId} changed identity during this run; refusing its candidates.");
                    return false;
                }
                state.PublicKey ??= publicKey.ToArray();
                StartWorkerIfNeeded(peerId, state);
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
            if (state.Connected || state.Candidates.Contains(endpoint!))
                return;
            state.Candidates.Add(endpoint!);
            StartWorkerIfNeeded(peerId, state);
        }
    }

    private void StartWorkerIfNeeded(ulong peerId, PeerState state)
    {
        if (state.WorkerRunning || state.Connected || state.PublicKey is null || state.Candidates.Count == 0)
            return;
        state.WorkerRunning = true;
        state.WorkerTask = Task.Run(() => RunCandidateWorkerAsync(peerId, state));
    }

    private async Task RunCandidateWorkerAsync(ulong peerId, PeerState state)
    {
        var attempted = new HashSet<IPEndPoint>();
        try
        {
            while (true)
            {
                IPEndPoint[] candidates;
                byte[]? remoteIdentity;
                lock (state.Gate)
                {
                    candidates = state.Candidates.Where(candidate => !attempted.Contains(candidate)).ToArray();
                    remoteIdentity = state.PublicKey?.ToArray();
                    if (candidates.Length == 0 || remoteIdentity is null)
                    {
                        state.WorkerRunning = false;
                        return;
                    }
                    attempted.UnionWith(candidates);
                }

                using var raceCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeToken, state.Lifetime.Token);
                var attempts = candidates
                    .Where(candidate => _hubs.ContainsKey(candidate.AddressFamily))
                    .Select(candidate => TryConnectCandidateAsync(peerId, candidate, remoteIdentity, raceCancellation.Token))
                    .ToList();
                CandidateConnection? winner = null;
                bool keepWinner = false;
                try
                {
                    while (attempts.Count > 0 && winner is null)
                    {
                        Task<CandidateConnection?> completed = await Task.WhenAny(attempts).ConfigureAwait(false);
                        attempts.Remove(completed);
                        winner = await completed.ConfigureAwait(false);
                    }

                    if (winner is not null)
                    {
                        raceCancellation.Token.ThrowIfCancellationRequested();
                        raceCancellation.Cancel();
                        CandidateConnection?[] remaining = await Task.WhenAll(attempts).ConfigureAwait(false);
                        foreach (CandidateConnection? duplicate in remaining)
                            if (duplicate is not null)
                                await _hubs[duplicate.Endpoint.AddressFamily].RemoveAsync(duplicate.Endpoint).ConfigureAwait(false);

                        bool addedToMesh = false;
                        if (_virtualNetwork is not null)
                        {
                            if (!_virtualPeerAddresses.TryGetValue(peerId, out IPAddress? virtualAddress))
                            {
                                _log($"Peer {peerId} has no --peer-ip mapping; its encrypted session will not carry LAN packets.");
                            }
                            else if (!_virtualNetwork.TryAddEstablishedPeer(peerId, virtualAddress, winner.Session))
                            {
                                _log($"Peer {peerId} could not be added to the virtual IPv4 mesh.");
                            }
                            else
                            {
                                addedToMesh = true;
                            }
                        }

                        lock (state.Gate)
                        {
                            state.Connected = true;
                            state.ConnectedEndpoint = winner.Endpoint;
                            state.WorkerRunning = false;
                        }
                        keepWinner = true;
                        string stateDescription = _virtualNetwork is null
                            ? "TUN is disabled"
                            : addedToMesh ? "virtual IPv4 forwarding is active" : "no virtual route is installed";
                        _log($"Secure UDP peer session established with peer {peerId} at {winner.Endpoint}; {stateDescription}.");
                        return;
                    }
                }
                finally
                {
                    raceCancellation.Cancel();
                    if (attempts.Count > 0)
                    {
                        try
                        {
                            CandidateConnection?[] completed = await Task.WhenAll(attempts).ConfigureAwait(false);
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
                    CryptographicOperations.ZeroMemory(remoteIdentity);
                }
            }
        }
        catch (Exception exception) when (exception is CryptographicException or ObjectDisposedException)
        {
            _log($"Peer {peerId} connection setup failed: {exception.Message}");
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested || state.Lifetime.IsCancellationRequested)
        {
            // Expected when a peer leaves or the daemon shuts down.
        }
        catch (Exception exception)
        {
            _log($"Peer {peerId} connection worker failed: {exception.Message}");
        }
        finally
        {
            lock (state.Gate)
            {
                if (!state.Connected)
                    state.WorkerRunning = false;
            }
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
            UdpPeerSession session = hub.CreateSession(endpoint, handshake, remoteIdentity, packetHandler);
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

    public async ValueTask RemovePeerAsync(ulong peerId)
    {
        if (!_peers.TryRemove(peerId, out PeerState? state))
            return;
        state.Lifetime.Cancel();
        IPEndPoint? connectedEndpoint;
        if (state.WorkerTask is not null)
            await state.WorkerTask.ConfigureAwait(false);
        lock (state.Gate)
            connectedEndpoint = state.ConnectedEndpoint;
        if (_virtualNetwork is not null)
            await _virtualNetwork.Mesh.RemovePeerAsync(peerId).ConfigureAwait(false);
        if (connectedEndpoint is not null && _hubs.TryGetValue(connectedEndpoint.AddressFamily, out UdpPeerHub? hub))
            await hub.RemoveAsync(connectedEndpoint).ConfigureAwait(false);
        lock (state.Gate)
        {
            if (state.PublicKey is not null)
                CryptographicOperations.ZeroMemory(state.PublicKey);
            state.PublicKey = null;
        }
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
        public byte[]? PublicKey { get; set; }
        public bool WorkerRunning { get; set; }
        public bool Connected { get; set; }
        public IPEndPoint? ConnectedEndpoint { get; set; }
        public CancellationTokenSource Lifetime { get; } = new();
        public Task? WorkerTask { get; set; }
    }

    private sealed record CandidateConnection(IPEndPoint Endpoint, UdpPeerSession Session);
}
