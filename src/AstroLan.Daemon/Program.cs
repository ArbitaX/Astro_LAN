using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.ComponentModel;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using AstroLan.Core;
using AstroLan.Daemon;
using AstroLan.Signaling;
using AstroLan.Transport;
using AstroLan.Tun;

if (args.Length == 0 || args.Contains("--help", StringComparer.OrdinalIgnoreCase))
{
    PrintUsage();
    return 0;
}

if (!Arguments.TryParse(args, out Arguments? options, out string? error) || options is null)
{
    Console.Error.WriteLine($"Error: {error}");
    PrintUsage();
    return 2;
}

string? joinToken = Environment.GetEnvironmentVariable("ASTROLAN_SIGNALING_TOKEN");
if (!options.Direct && string.IsNullOrWhiteSpace(joinToken))
{
    Console.Error.WriteLine("Set ASTROLAN_SIGNALING_TOKEN to the same value configured on the signaling server.");
    return 2;
}

PeerIdentity loadedIdentity;
try
{
    loadedIdentity = PeerIdentityStore.LoadOrCreate(options.IdentityPath);
}
catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException or PlatformNotSupportedException)
{
    Console.Error.WriteLine($"Could not load local peer identity: {exception.Message}");
    return 1;
}
using PeerIdentity identity = loadedIdentity;
PeerTrustStore trustStore;
try
{
    trustStore = PeerTrustStore.Load(options.TrustStorePath);
    foreach (PeerFingerprintPin pin in options.TrustedPeers)
        trustStore.TrustFingerprint(pin.PeerId, pin.Fingerprint);
}
catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
{
    Console.Error.WriteLine($"Could not load or update peer trust store: {exception.Message}");
    return 1;
}
Console.WriteLine($"Local peer identity fingerprint (SHA-256): {identity.Fingerprint}");
Console.WriteLine($"Trusted peers in local store: {trustStore.TrustedPeerCount}; trust store: {options.TrustStorePath ?? PeerTrustStore.DefaultPath}");

using var shutdown = new CancellationTokenSource();
using NamedPipeServerStream? controlPipe = options.ControlPipeName is null
    ? null
    : new NamedPipeServerStream(options.ControlPipeName, PipeDirection.In, 1,
        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
Task? controlPipeTask = controlPipe is null ? null : ListenForStopAsync(controlPipe, shutdown);
Task? chatInputTask = null;
try
{
    Console.CancelKeyPress += (_, eventArgs) =>
    {
        eventArgs.Cancel = true;
        shutdown.Cancel();
    };
}
catch (PlatformNotSupportedException)
{
    // Hosted inside an app (Android) there is no console; the control pipe stops the daemon.
}

var sockets = new List<Socket>();
var hubs = new List<UdpPeerHub>();
VirtualNetworkHost? virtualNetwork = null;
Task? virtualNetworkTask = null;
PeerConnectionCoordinator? peerCoordinator = null;
try
{
    if (options.LocalVirtualAddress is not null)
    {
        virtualNetwork = await VirtualNetworkHost.StartAsync(
            $"AstroLan-{options.PeerId}", options.LocalVirtualAddress, options.VirtualPrefixLength,
            options.DiscoveryUdpPorts, shutdown.Token);
        virtualNetworkTask = virtualNetwork.RunAsync(shutdown.Token);
        Console.WriteLine($"Virtual network is active at {options.LocalVirtualAddress}/{options.VirtualPrefixLength}.");
    }

    Socket ipv4Socket = CreateBoundSocket(AddressFamily.InterNetwork);
    sockets.Add(ipv4Socket);
    Socket ipv6Socket = CreateBoundSocket(AddressFamily.InterNetworkV6);
    sockets.Add(ipv6Socket);

    List<PeerEndpointCandidate> candidates = GatherHostCandidates(ipv4Socket, ipv6Socket);
    IPEndPoint? stunKeepAliveEndpoint = null;
    foreach (StunServerEndpoint stunServer in options.StunServers)
    {
        IPAddress[] resolvedAddresses;
        try
        {
            resolvedAddresses = IPAddress.TryParse(stunServer.Host, out IPAddress? numericAddress)
                ? [numericAddress]
                : await Dns.GetHostAddressesAsync(stunServer.Host, shutdown.Token);
        }
        catch (Exception exception) when (exception is SocketException ||
            exception is OperationCanceledException && !shutdown.IsCancellationRequested)
        {
            Console.Error.WriteLine($"STUN host {stunServer.Host} could not be resolved: {exception.Message}");
            continue;
        }

        stunKeepAliveEndpoint ??= resolvedAddresses
            .Where(static address => address.AddressFamily == AddressFamily.InterNetwork)
            .Select(address => new IPEndPoint(address, stunServer.Port))
            .FirstOrDefault();
        Task<PeerEndpointCandidate?>[] discoveryTasks = resolvedAddresses
            .Where(static address => address.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
            .Distinct()
            .GroupBy(static address => address.AddressFamily)
            .Select(group => DiscoverStunCandidateAsync(
                group.Key == AddressFamily.InterNetwork ? ipv4Socket : ipv6Socket,
                new IPEndPoint(group.First(), stunServer.Port), shutdown.Token))
            .ToArray();
        foreach (PeerEndpointCandidate? candidate in await Task.WhenAll(discoveryTasks))
            if (candidate is not null)
                candidates.Add(candidate);
    }

    candidates = candidates
        .DistinctBy(static candidate => (candidate.Address, candidate.Port, candidate.Kind))
        .ToList();

    await using var signaling = new SignalingClient();
    string? avatarBase64 = null;
    if (options.AvatarFilePath is { } avatarPath)
    {
        byte[] avatarBytes = await File.ReadAllBytesAsync(avatarPath, shutdown.Token);
        try
        {
            if (avatarBytes.Length is 0 or > 65_536)
                throw new InvalidDataException("Avatar PNG must be no larger than 64 KiB.");
            avatarBase64 = Convert.ToBase64String(avatarBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(avatarBytes);
        }
    }

    var ipv4Hub = new UdpPeerHub(ipv4Socket);
    var ipv6Hub = new UdpPeerHub(ipv6Socket);
    hubs.Add(ipv4Hub);
    hubs.Add(ipv6Hub);
    ipv4Hub.Start(shutdown.Token);
    ipv6Hub.Start(shutdown.Token);
    var profiles = new ProfileExchange(options.Nickname, avatarBase64,
        (peerId, nickname, avatar) => PrintPeerProfile(peerId, nickname, avatar));
    var latency = new LatencyProbe((peerId, milliseconds) => Console.WriteLine($"Peer ping: {peerId}|{milliseconds}"));
    peerCoordinator = new PeerConnectionCoordinator(
        options.PeerId,
        options.NetworkId,
        identity,
        trustStore,
        new Dictionary<AddressFamily, UdpPeerHub>
        {
            [AddressFamily.InterNetwork] = ipv4Hub,
            [AddressFamily.InterNetworkV6] = ipv6Hub
        },
        Console.WriteLine,
        virtualNetwork,
        options.VirtualPeerAddresses,
        shutdown.Token,
        (peerId, payload) =>
        {
            if (LatencyProbe.IsProbeMessage(payload.Span))
                latency.Receive(peerId, payload.Span,
                    (target, message) => peerCoordinator!.SendApplicationMessageToAsync(target, message, shutdown.Token));
            else if (ProfileExchange.IsProfileMessage(payload.Span))
                profiles.Receive(peerId, payload.Span);
            else
                PrintChatMessage(peerId, payload);
        },
        options.TrustNewRoomMembers,
        options.AutoVirtualAddresses);
    PeerConnectionCoordinator coordinator = peerCoordinator;
    // Share nickname and avatar directly over every new encrypted session (needed when there is no server).
    coordinator.PeerConnected += peerId => _ = profiles.SendAsync(
        message => coordinator.SendApplicationMessageToAsync(peerId, message, shutdown.Token), shutdown.Token);
    Action<string>? addInvite = options.Direct
        ? code => { lock (trustStore) AddInvitePeer(code, options, coordinator, trustStore); }
        : null;
    // Console.In.ReadLineAsync blocks synchronously on redirected stdin, so it must not run on the startup path.
    chatInputTask = Task.Run(() => ListenForChatAsync(coordinator, addInvite, shutdown.Token));
    _ = latency.RunAsync(message => coordinator.SendApplicationMessageAsync(message, shutdown.Token), shutdown.Token);

    if (options.Direct)
    {
        string ownInvite = InviteCode.Create(options.NetworkId, options.PeerId, identity.PublicKey.Span, options.Nickname, candidates).Encode();
        Console.WriteLine($"Invite code: {ownInvite}");
        Console.WriteLine($"Direct mode ready as peer {options.PeerId} in network '{options.NetworkId}' (no signaling server).");
        if (options.Invite is not null)
            lock (trustStore) AddInvitePeer(options.Invite, options, coordinator, trustStore);
        await KeepNatMappingAliveAsync(ipv4Socket, stunKeepAliveEndpoint, shutdown.Token);
        return 0;
    }

    SignalingMessage joined = await signaling.ConnectAsync(
        options.SignalingUri!, options.NetworkId, options.PeerId, joinToken!,
        Convert.ToBase64String(identity.PublicKey.Span), avatarBase64, options.Nickname, shutdown.Token);

    Console.WriteLine($"Connected to signaling as peer {options.PeerId} in network '{options.NetworkId}'.");
    Console.WriteLine($"Existing peers: {joined.Peers?.Length ?? 0}");
    foreach (PeerSnapshot peer in joined.Peers ?? [])
    {
        peerCoordinator.UpdatePeerIdentity(peer.PeerId, peer.IdentityPublicKey);
        PrintPeerIdentity(peer.PeerId, peer.IdentityPublicKey, trustStore);
        PrintPeerProfile(peer.PeerId, peer.Nickname, peer.Avatar);
        foreach (PeerEndpointCandidate candidate in peer.Candidates)
            peerCoordinator.UpdateCandidate(peer.PeerId, candidate);
    }
    foreach (PeerEndpointCandidate candidate in candidates)
    {
        await signaling.PublishCandidateAsync(candidate, shutdown.Token);
        Console.WriteLine($"Published {candidate.Kind} candidate {candidate.Address}:{candidate.Port}");
    }
    Console.WriteLine("Waiting for peer and candidate updates. Press Ctrl+C to stop.");

    while (!shutdown.IsCancellationRequested)
    {
        SignalingMessage? message = await signaling.ReceiveAsync(shutdown.Token);
        if (message is null)
        {
            Console.WriteLine("Signaling connection closed by the server.");
            return 1;
        }

        switch (message.Type)
        {
            case "peer-joined":
                Console.WriteLine($"Peer {message.PeerId} joined.");
                PrintPeerProfile(message.PeerId, message.Nickname, message.Avatar);
                if (message.IdentityPublicKey is not null)
                {
                    peerCoordinator.UpdatePeerIdentity(message.PeerId, message.IdentityPublicKey);
                    PrintPeerIdentity(message.PeerId, message.IdentityPublicKey, trustStore);
                }
                break;
            case "peer-left":
                Console.WriteLine($"Peer {message.PeerId} left.");
                await peerCoordinator.RemovePeerAsync(message.PeerId);
                break;
            case "candidate" when message.Candidate is not null:
                Console.WriteLine($"Peer {message.PeerId} candidate: {message.Candidate.Kind} {message.Candidate.Address}:{message.Candidate.Port}");
                peerCoordinator.UpdateCandidate(message.PeerId, message.Candidate);
                break;
            case "handshake-offer":
                Console.WriteLine($"Peer {message.PeerId} sent a signed handshake offer ({message.Offer?.Length ?? 0} base64 chars).");
                break;
            case "error":
                Console.Error.WriteLine($"Signaling error: {message.Error}");
                break;
        }
    }

    return 0;
}
catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
{
    return 0;
}
catch (Exception exception) when (exception is SocketException or WebSocketException or TimeoutException or IOException or Win32Exception or UnauthorizedAccessException or InvalidOperationException)
{
    Console.Error.WriteLine($"Network startup failed: {exception.Message}");
    return 1;
}
finally
{
    shutdown.Cancel();
    if (controlPipeTask is not null)
    {
        try { await controlPipeTask; }
        catch (OperationCanceledException) { }
        catch (IOException) { }
    }
    // Console input can remain pending after cancellation on some Windows runtimes.
    // Do not hold network shutdown open while waiting for another chat command.
    if (peerCoordinator is not null)
    {
        try { await peerCoordinator.DisposeAsync(); }
        catch (Exception exception) { Console.Error.WriteLine($"Peer coordinator cleanup failed: {exception.Message}"); }
    }
    foreach (UdpPeerHub hub in hubs)
    {
        try { await hub.DisposeAsync(); }
        catch (Exception exception) { Console.Error.WriteLine($"UDP hub cleanup failed: {exception.Message}"); }
    }
    if (virtualNetwork is not null)
    {
        if (virtualNetworkTask is not null)
        {
            try { await virtualNetworkTask; }
            catch (OperationCanceledException) { }
            catch (Exception exception) { Console.Error.WriteLine($"Virtual network stopped with an error: {exception.Message}"); }
        }
        try { await virtualNetwork.DisposeAsync(); }
        catch (Exception exception) { Console.Error.WriteLine($"Virtual network cleanup failed: {exception.Message}"); }
    }
    foreach (Socket socket in sockets)
        socket.Dispose();
}

static Socket CreateBoundSocket(AddressFamily family)
{
    var socket = new Socket(family, SocketType.Dgram, ProtocolType.Udp);
    if (family == AddressFamily.InterNetworkV6)
        socket.DualMode = false;
    socket.Bind(new IPEndPoint(family == AddressFamily.InterNetwork ? IPAddress.Any : IPAddress.IPv6Any, 0));
    return socket;
}

static async Task<PeerEndpointCandidate?> DiscoverStunCandidateAsync(
    Socket socket,
    IPEndPoint stunServer,
    CancellationToken cancellationToken)
{
    try
    {
        IPEndPoint mapped = await StunBindingClient.DiscoverMappedEndpointAsync(
            socket, stunServer, TimeSpan.FromSeconds(5), cancellationToken);
        Console.WriteLine($"STUN mapped {stunServer} to {mapped}");
        return new PeerEndpointCandidate(mapped.Address.ToString(), mapped.Port, "server-reflexive");
    }
    catch (Exception exception) when (exception is SocketException or TimeoutException or IOException)
    {
        Console.Error.WriteLine($"STUN request to {stunServer} failed; continuing with other candidates: {exception.Message}");
        return null;
    }
}

static async Task ListenForStopAsync(NamedPipeServerStream pipe, CancellationTokenSource shutdown)
{
    try
    {
        await pipe.WaitForConnectionAsync(shutdown.Token);
        using var reader = new StreamReader(pipe);
        string? command = await reader.ReadLineAsync(shutdown.Token);
        if (string.Equals(command, "STOP", StringComparison.Ordinal))
            shutdown.Cancel();
    }
    catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
    {
        // Normal daemon shutdown before the UI sent a stop request.
    }
    catch (IOException)
    {
        // The local UI disconnected; let the daemon continue so a transient UI restart is safe.
    }
}

static void AddInvitePeer(object inviteOrCode, Arguments options, PeerConnectionCoordinator coordinator, PeerTrustStore trustStore)
{
    InviteCode? invite = inviteOrCode as InviteCode;
    if (invite is null && !InviteCode.TryDecode(inviteOrCode as string, out invite, out string? error))
    {
        Console.Error.WriteLine($"Invite error: {error}");
        return;
    }
    if (invite!.NetworkId != options.NetworkId)
    {
        Console.Error.WriteLine("Invite error: this code belongs to a different invite. Ask your friend for the reply code to YOUR invite.");
        return;
    }
    if (invite.PeerId == options.PeerId)
    {
        Console.Error.WriteLine("Invite error: this is your own code. Paste your friend's code instead.");
        return;
    }

    // The code was pasted explicitly by the user from a trusted channel, so it pins the friend's key.
    byte[] publicKey = Convert.FromBase64String(invite.IdentityPublicKey);
    string fingerprint = Convert.ToHexString(SHA256.HashData(publicKey)).ToLowerInvariant();
    CryptographicOperations.ZeroMemory(publicKey);
    try
    {
        trustStore.TrustFingerprint(invite.PeerId, fingerprint);
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
    {
        Console.Error.WriteLine($"Invite error: could not save the friend's key: {exception.Message}");
        return;
    }

    Console.WriteLine($"Invite accepted for peer {invite.PeerId}; connecting directly.");
    PrintPeerProfile(invite.PeerId, invite.Nickname, null);
    PrintPeerIdentity(invite.PeerId, invite.IdentityPublicKey, trustStore);
    coordinator.UpdatePeerIdentity(invite.PeerId, invite.IdentityPublicKey);
    foreach (PeerEndpointCandidate candidate in invite.ToCandidates())
        coordinator.UpdateCandidate(invite.PeerId, candidate);
}

static async Task KeepNatMappingAliveAsync(Socket socket, IPEndPoint? stunServer, CancellationToken cancellationToken)
{
    // Without a server, the public port printed in the invite must stay open while the code travels through a messenger.
    // A STUN binding request every 15 seconds refreshes the NAT mapping; the UDP hub ignores the replies.
    byte[] request = new byte[20];
    while (!cancellationToken.IsCancellationRequested)
    {
        await Task.Delay(TimeSpan.FromSeconds(15), cancellationToken);
        if (stunServer is null)
            continue;
        request[0] = 0x00; request[1] = 0x01; // Binding request
        request[2] = 0x00; request[3] = 0x00; // No attributes
        request[4] = 0x21; request[5] = 0x12; request[6] = 0xA4; request[7] = 0x42; // Magic cookie
        RandomNumberGenerator.Fill(request.AsSpan(8, 12));
        try { await socket.SendToAsync(request, SocketFlags.None, stunServer, cancellationToken); }
        catch (SocketException) { }
    }
}

static async Task ListenForChatAsync(PeerConnectionCoordinator coordinator, Action<string>? onInviteCode, CancellationToken cancellationToken)
{
    while (!cancellationToken.IsCancellationRequested)
    {
        string? command = await (DaemonHost.Input ?? Console.In).ReadLineAsync(cancellationToken);
        if (command is null)
            return;
        command = command.TrimStart('﻿');
        if (onInviteCode is not null && command.StartsWith("PEER|", StringComparison.Ordinal) && command.Length <= 5000)
        {
            onInviteCode(command[5..]);
            continue;
        }
        if (!command.StartsWith("CHAT|", StringComparison.Ordinal) || command.Length > 6000)
            continue;
        byte[] payload;
        try { payload = Convert.FromBase64String(command[5..]); }
        catch (FormatException) { continue; }
        try
        {
            if (payload.Length is >= 1 and <= 4096)
            {
                int sent = await coordinator.SendApplicationMessageAsync(payload, cancellationToken);
                if (sent == 0)
                    Console.WriteLine("Chat status: no trusted peer connection is available; message was not sent.");
            }
        }
        finally { CryptographicOperations.ZeroMemory(payload); }
    }
}

static void PrintChatMessage(ulong peerId, ReadOnlyMemory<byte> payload)
{
    string message = Encoding.UTF8.GetString(payload.Span);
    int separator = message.IndexOf('\n');
    if (separator <= 0 || separator == message.Length - 1)
        return;
    string nickname = message[..separator];
    string text = message[(separator + 1)..];
    if (nickname.Length > 24 || text.Length > 2000 || text.Any(static character =>
            char.IsControl(character) && character is not ('\n' or '\r' or '\t')))
        return;
    Console.WriteLine($"Chat message: {peerId}|{Convert.ToBase64String(Encoding.UTF8.GetBytes(nickname))}|{Convert.ToBase64String(Encoding.UTF8.GetBytes(text))}");
}

static List<PeerEndpointCandidate> GatherHostCandidates(Socket ipv4Socket, Socket ipv6Socket)
{
    var ports = new Dictionary<AddressFamily, int>
    {
        [AddressFamily.InterNetwork] = ((IPEndPoint)ipv4Socket.LocalEndPoint!).Port,
        [AddressFamily.InterNetworkV6] = ((IPEndPoint)ipv6Socket.LocalEndPoint!).Port
    };

    return NetworkInterface.GetAllNetworkInterfaces()
        .Where(static adapter => adapter.OperationalStatus == OperationalStatus.Up)
        .SelectMany(static adapter => adapter.GetIPProperties().UnicastAddresses)
        .Select(static unicast => unicast.Address)
        .Where(address => ports.ContainsKey(address.AddressFamily) && IsUsableHostCandidate(address))
        .Distinct()
        .Select(address => new PeerEndpointCandidate(address.ToString(), ports[address.AddressFamily], "host"))
        .ToList();
}

static bool IsUsableHostCandidate(IPAddress address)
{
    if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
        return false;
    if (address.AddressFamily == AddressFamily.InterNetworkV6)
        return !address.IsIPv6Multicast && !address.IsIPv6LinkLocal;

    byte[] bytes = address.GetAddressBytes();
    bool multicast = bytes[0] is >= 224 and <= 239;
    bool broadcast = bytes.All(static value => value == 255);
    bool linkLocal = bytes[0] == 169 && bytes[1] == 254;
    return !multicast && !broadcast && !linkLocal;
}

static void PrintPeerIdentity(ulong peerId, string encodedPublicKey, PeerTrustStore trustStore)
{
    try
    {
        byte[] publicKey = Convert.FromBase64String(encodedPublicKey);
        try
        {
            string fingerprint = Convert.ToHexString(SHA256.HashData(publicKey)).ToLowerInvariant();
            string trust = trustStore.IsTrusted(peerId, publicKey) ? "TRUSTED" : "UNTRUSTED";
            Console.WriteLine($"Peer {peerId} [{trust}] identity fingerprint (SHA-256): {fingerprint}");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(publicKey);
        }
    }
    catch (FormatException)
    {
        Console.WriteLine($"Peer {peerId} supplied an invalid identity key encoding.");
    }
}

static void PrintPeerProfile(ulong peerId, string? nickname, string? encodedAvatar)
{
    string encodedNickname = Convert.ToBase64String(Encoding.UTF8.GetBytes(nickname ?? $"Peer {peerId}"));
    Console.WriteLine($"Peer profile: {peerId}|{encodedNickname}|{encodedAvatar ?? string.Empty}");
}

static void PrintUsage()
{
    Console.WriteLine("AstroLan.Daemon - signaling and UDP candidate diagnostic host");
    Console.WriteLine("Usage: AstroLan.Daemon --signal <ws[s]://host/signal> --network <id> --peer-id <number> [--nickname <name>] [--identity <file>] [--trust-store <file>] [--trust-peer <id>=<sha256>] [--tun-ip <ipv4/prefix> --peer-ip <id>=<ipv4> ...] [--discovery-port <udp-port> ...] [--stun <host-or-ip:port> ...] [--control-pipe <name>]");
    Console.WriteLine("   or: AstroLan.Daemon --direct --network <id> --peer-id <number> [...]   (serverless host: prints an invite code)");
    Console.WriteLine("   or: AstroLan.Daemon --invite <ASTRO-code> --peer-id <number> [...]     (serverless guest: joins from a friend's code)");
    Console.WriteLine("In serverless mode, write PEER|<code> to stdin to add a friend's reply code.");
    Console.WriteLine("Set ASTROLAN_SIGNALING_TOKEN in the environment for signaling mode. STUN accepts DNS names or numeric IP endpoints.");
    Console.WriteLine("--tun-ip <ipv4/prefix|auto> activates the virtual network: Wintun on Windows (Administrator), /dev/net/tun on Linux (CAP_NET_ADMIN).");
}

sealed record PeerFingerprintPin(ulong PeerId, string Fingerprint);
sealed record PeerVirtualAddress(ulong PeerId, IPAddress Address);
sealed record StunServerEndpoint(string Host, int Port)
{
    public static bool TryParse(string? value, out StunServerEndpoint? endpoint)
    {
        endpoint = null;
        if (string.IsNullOrWhiteSpace(value))
            return false;
        if (IPEndPoint.TryParse(value, out IPEndPoint? numericEndpoint))
        {
            endpoint = new StunServerEndpoint(numericEndpoint.Address.ToString(), numericEndpoint.Port);
            return true;
        }

        int separator = value.LastIndexOf(':');
        if (separator <= 0 || separator == value.Length - 1 || value.AsSpan(0, separator).Contains(':') ||
            !ushort.TryParse(value.AsSpan(separator + 1), out ushort port) || port == 0)
            return false;
        string host = value[..separator].Trim();
        if (Uri.CheckHostName(host) != UriHostNameType.Dns)
            return false;
        endpoint = new StunServerEndpoint(host, port);
        return true;
    }
}

sealed record Arguments(Uri? SignalingUri, string NetworkId, ulong PeerId, StunServerEndpoint[] StunServers,
    string? IdentityPath, string? TrustStorePath, PeerFingerprintPin[] TrustedPeers,
    IPAddress? LocalVirtualAddress, int VirtualPrefixLength,
    Dictionary<ulong, IPAddress> VirtualPeerAddresses, ushort[] DiscoveryUdpPorts, string? ControlPipeName,
    string? AvatarFilePath, string Nickname, bool TrustNewRoomMembers, bool Direct, InviteCode? Invite, bool AutoVirtualAddresses)
{
    public static bool TryParse(string[] args, out Arguments? result, out string? error)
    {
        result = null;
        error = null;
        string? signal = null;
        string? network = null;
        ulong peerId = 0;
        string? identityPath = null;
        string? trustStorePath = null;
        var stunServers = new List<StunServerEndpoint>();
        var trustedPeers = new List<PeerFingerprintPin>();
        var virtualPeerAddresses = new Dictionary<ulong, IPAddress>();
        var discoveryUdpPorts = new HashSet<ushort>();
        IPAddress? localVirtualAddress = null;
        int virtualPrefixLength = 24;
        string? controlPipeName = null;
        string? avatarFilePath = null;
        string nickname = "Player";
        bool trustNewRoomMembers = false;
        bool direct = false;
        bool autoVirtualAddresses = false;
        InviteCode? invite = null;

        for (int index = 0; index < args.Length; index++)
        {
            string option = args[index];
            if (option == "--direct")
            {
                direct = true;
                continue;
            }
            if (option == "--invite")
            {
                if (++index >= args.Length)
                {
                    error = "--invite expects an invite code.";
                    return false;
                }
                if (!InviteCode.TryDecode(args[index], out invite, out string? inviteError))
                {
                    error = inviteError;
                    return false;
                }
                direct = true;
                continue;
            }
            if (option == "--trust-room-members")
            {
                trustNewRoomMembers = true;
                continue;
            }
            if (option == "--stun")
            {
                if (++index >= args.Length || !StunServerEndpoint.TryParse(args[index], out StunServerEndpoint? endpoint))
                {
                    error = "--stun expects host:port, IPv4:port, or [IPv6]:port, such as stun.l.google.com:19302.";
                    return false;
                }
                stunServers.Add(endpoint!);
                continue;
            }

            if (option == "--identity")
            {
                if (++index >= args.Length || string.IsNullOrWhiteSpace(args[index]))
                {
                    error = "--identity expects a file path.";
                    return false;
                }
                identityPath = args[index];
                continue;
            }

            if (option == "--trust-store")
            {
                if (++index >= args.Length || string.IsNullOrWhiteSpace(args[index]))
                {
                    error = "--trust-store expects a file path.";
                    return false;
                }
                trustStorePath = args[index];
                continue;
            }

            if (option == "--trust-peer")
            {
                if (++index >= args.Length)
                {
                    error = "--trust-peer expects <peer-id>=<64-character-sha256-fingerprint>.";
                    return false;
                }
                string[] parts = args[index].Split('=', 2);
                if (parts.Length != 2 || !ulong.TryParse(parts[0], out ulong trustedPeerId) || trustedPeerId == 0 || parts[1].Length != 64 ||
                    !parts[1].All(Uri.IsHexDigit))
                {
                    error = "--trust-peer expects <nonzero-peer-id>=<64-character-hex-sha256-fingerprint>.";
                    return false;
                }
                trustedPeers.Add(new PeerFingerprintPin(trustedPeerId, parts[1].ToLowerInvariant()));
                continue;
            }

            if (option == "--discovery-port")
            {
                if (++index >= args.Length || !ushort.TryParse(args[index], out ushort port) || port == 0)
                {
                    error = "--discovery-port expects a UDP port from 1 to 65535.";
                    return false;
                }
                discoveryUdpPorts.Add(port);
                continue;
            }

            if (option == "--control-pipe")
            {
                if (++index >= args.Length || args[index].Length > 128 ||
                    args[index].Length == 0 || !args[index].All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                {
                    error = "--control-pipe expects a 1-128 character pipe name using letters, digits, hyphens, or underscores.";
                    return false;
                }
                controlPipeName = args[index];
                continue;
            }

            if (index + 1 >= args.Length)
            {
                error = $"Missing value for {option}.";
                return false;
            }

            string value = args[++index];
            switch (option)
            {
                case "--signal": signal = value; break;
                case "--network": network = value; break;
                case "--avatar-file":
                    if (string.IsNullOrWhiteSpace(value))
                    {
                        error = "--avatar-file expects a file path.";
                        return false;
                    }
                    avatarFilePath = value;
                    break;
                case "--nickname":
                    nickname = value.Trim();
                    break;
                case "--peer-id":
                    if (!ulong.TryParse(value, out peerId) || peerId == 0)
                    {
                        error = "--peer-id must be a nonzero unsigned integer.";
                        return false;
                    }
                    break;
                case "--tun-ip" when value.Equals("auto", StringComparison.OrdinalIgnoreCase):
                    autoVirtualAddresses = true;
                    break;
                case "--tun-ip":
                    string[] addressParts = value.Split('/', 2);
                    if (addressParts.Length != 2 || !IPAddress.TryParse(addressParts[0], out localVirtualAddress) ||
                        localVirtualAddress.AddressFamily != AddressFamily.InterNetwork ||
                        !int.TryParse(addressParts[1], out virtualPrefixLength) || virtualPrefixLength is < 1 or > 30)
                    {
                        error = "--tun-ip expects an IPv4 address and prefix such as 10.77.0.101/24.";
                        return false;
                    }
                    break;
                case "--peer-ip":
                    string[] peerParts = value.Split('=', 2);
                    if (peerParts.Length != 2 || !ulong.TryParse(peerParts[0], out ulong virtualPeerId) || virtualPeerId == 0 ||
                        !IPAddress.TryParse(peerParts[1], out IPAddress? virtualAddress) ||
                        virtualAddress.AddressFamily != AddressFamily.InterNetwork ||
                        !virtualPeerAddresses.TryAdd(virtualPeerId, virtualAddress))
                    {
                        error = "--peer-ip expects a unique <nonzero-peer-id>=<ipv4-address>.";
                        return false;
                    }
                    break;
                default:
                    error = $"Unknown option: {option}.";
                    return false;
            }
        }

        if (invite is not null)
        {
            if (network is not null && network != invite.NetworkId)
            {
                error = "--network does not match the invite code.";
                return false;
            }
            network = invite.NetworkId;
        }
        Uri? uri = null;
        if (!direct && (!Uri.TryCreate(signal, UriKind.Absolute, out uri) || uri.Scheme is not ("ws" or "wss")))
        {
            error = "--signal must be a ws or wss URL.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(network) || network.Length > 64 ||
            network.Any(static character => !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_')))
        {
            error = "--network must be 1-64 ASCII letters, digits, hyphens, or underscores.";
            return false;
        }
        if (peerId == 0)
        {
            error = "--peer-id is required.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(nickname) || nickname.Length > 24 || nickname.Any(char.IsControl))
        {
            error = "--nickname must contain 1-24 characters and cannot contain control characters.";
            return false;
        }

        if (autoVirtualAddresses)
        {
            // Every peer derives the same address for the same peer ID, so no --peer-ip mapping is needed.
            localVirtualAddress = VirtualAddressPlan.ForPeer(peerId);
            virtualPrefixLength = VirtualAddressPlan.PrefixLength;
        }
        if (virtualPeerAddresses.Count > 0 && localVirtualAddress is null)
        {
            error = "--peer-ip requires --tun-ip to enable the virtual interface.";
            return false;
        }
        if (localVirtualAddress is not null && virtualPeerAddresses.Values.Append(localVirtualAddress).Distinct().Count() != virtualPeerAddresses.Count + 1)
        {
            error = "Local and remote virtual IPv4 addresses must be unique.";
            return false;
        }
        if (localVirtualAddress is not null)
        {
            uint mask = uint.MaxValue << (32 - virtualPrefixLength);
            uint networkAddress = Ipv4Packet.ToUInt32(localVirtualAddress) & mask;
            uint broadcastAddress = networkAddress | ~mask;
            foreach (IPAddress address in virtualPeerAddresses.Values)
            {
                uint value = Ipv4Packet.ToUInt32(address);
                if ((value & mask) != networkAddress || value == networkAddress || value == broadcastAddress)
                {
                    error = "Every --peer-ip address must be a usable host address in the --tun-ip subnet.";
                    return false;
                }
            }
        }

        result = new Arguments(uri, network, peerId, stunServers.ToArray(), identityPath, trustStorePath,
            trustedPeers.ToArray(), localVirtualAddress, virtualPrefixLength, virtualPeerAddresses, discoveryUdpPorts.ToArray(), controlPipeName, avatarFilePath, nickname, trustNewRoomMembers, direct, invite, autoVirtualAddresses);
        return true;
    }
}
