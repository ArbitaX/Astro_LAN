namespace AstroLan.Signaling;

public sealed record PeerEndpointCandidate(string Address, int Port, string Kind);

public sealed record PeerSnapshot(ulong PeerId, PeerEndpointCandidate[] Candidates, string IdentityPublicKey,
    string? Avatar = null, string? Nickname = null);

/// <summary>JSON control-plane message shared by the signaling client and server.</summary>
public sealed record SignalingMessage
{
    public required string Type { get; init; }
    public string? NetworkId { get; init; }
    public ulong PeerId { get; init; }
    public string? Token { get; init; }
    public string? Offer { get; init; }
    public string? IdentityPublicKey { get; init; }
    public string? Avatar { get; init; }
    public string? Nickname { get; init; }
    public PeerEndpointCandidate? Candidate { get; init; }
    public PeerSnapshot[]? Peers { get; init; }
    public string? Error { get; init; }
}
