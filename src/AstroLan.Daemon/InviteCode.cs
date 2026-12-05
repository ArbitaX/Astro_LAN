using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AstroLan.Signaling;

namespace AstroLan.Daemon;

/// <summary>
/// Serverless invite: everything a peer needs to reach this daemon directly (network, identity key, UDP candidates).
/// It carries no secrets; it is authenticated by being exchanged over a channel the users already trust (a messenger).
/// </summary>
public sealed record InviteCode(
    [property: JsonPropertyName("v")] int Version,
    [property: JsonPropertyName("n")] string NetworkId,
    [property: JsonPropertyName("p")] ulong PeerId,
    [property: JsonPropertyName("k")] string IdentityPublicKey,
    [property: JsonPropertyName("m")] string Nickname,
    [property: JsonPropertyName("c")] InviteCandidate[] Candidates)
{
    public const string Prefix = "ASTRO-";
    private const int CurrentVersion = 1;
    private const int MaximumEncodedLength = 4096;
    private const int MaximumCandidates = 16;

    public static InviteCode Create(string networkId, ulong peerId, ReadOnlySpan<byte> publicKey, string nickname,
        IEnumerable<PeerEndpointCandidate> candidates) =>
        new(CurrentVersion, networkId, peerId, Convert.ToBase64String(publicKey), nickname,
            candidates
                // Server-reflexive (public) addresses first: they are what a friend over the internet needs.
                .OrderBy(static candidate => candidate.Kind == "server-reflexive" ? 0 : 1)
                .Take(MaximumCandidates)
                .Select(static candidate => new InviteCandidate(candidate.Address, candidate.Port, candidate.Kind == "server-reflexive" ? "s" : "h"))
                .ToArray());

    public IEnumerable<PeerEndpointCandidate> ToCandidates() =>
        Candidates.Select(static candidate => new PeerEndpointCandidate(candidate.Address, candidate.Port,
            candidate.Kind == "s" ? "server-reflexive" : "host"));

    public string Encode()
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(this);
        using var output = new MemoryStream();
        using (var deflate = new DeflateStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
            deflate.Write(json);
        return Prefix + Convert.ToBase64String(output.ToArray()).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public static bool TryDecode(string? text, out InviteCode? invite, out string? error)
    {
        invite = null;
        error = "This is not a valid Astro LAN invite code.";
        text = text?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length > MaximumEncodedLength || !text.StartsWith(Prefix, StringComparison.Ordinal))
            return false;

        try
        {
            string base64 = text[Prefix.Length..].Replace('-', '+').Replace('_', '/');
            base64 = base64.PadRight(base64.Length + (4 - base64.Length % 4) % 4, '=');
            byte[] compressed = Convert.FromBase64String(base64);
            using var input = new DeflateStream(new MemoryStream(compressed), CompressionMode.Decompress);
            using var json = new MemoryStream();
            byte[] buffer = new byte[1024];
            int read;
            while ((read = input.Read(buffer)) > 0)
            {
                json.Write(buffer, 0, read);
                if (json.Length > 16_384)
                    return false;
            }

            InviteCode? decoded = JsonSerializer.Deserialize<InviteCode>(json.ToArray());
            if (decoded is null)
                return false;
            if (decoded.Version != CurrentVersion)
            {
                error = "This invite code was made by a different Astro LAN version.";
                return false;
            }
            if (!IsValidNetworkId(decoded.NetworkId) || decoded.PeerId == 0 ||
                string.IsNullOrWhiteSpace(decoded.Nickname) || decoded.Nickname.Length > 24 || decoded.Nickname.Any(char.IsControl) ||
                decoded.IdentityPublicKey is null || decoded.IdentityPublicKey.Length > 256 ||
                decoded.Candidates is null || decoded.Candidates.Length is 0 or > MaximumCandidates ||
                decoded.Candidates.Any(static candidate => candidate is null || !IPAddress.TryParse(candidate.Address, out _) ||
                    candidate.Port is < 1 or > 65535 || candidate.Kind is not ("s" or "h")))
                return false;
            _ = Convert.FromBase64String(decoded.IdentityPublicKey);

            invite = decoded;
            error = null;
            return true;
        }
        catch (Exception exception) when (exception is FormatException or InvalidDataException or JsonException or NotSupportedException)
        {
            return false;
        }
    }

    public static bool IsValidNetworkId(string? networkId) =>
        !string.IsNullOrWhiteSpace(networkId) && networkId.Length <= 64 &&
        networkId.All(static character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');
}

public sealed record InviteCandidate(
    [property: JsonPropertyName("a")] string Address,
    [property: JsonPropertyName("o")] int Port,
    [property: JsonPropertyName("t")] string Kind);
