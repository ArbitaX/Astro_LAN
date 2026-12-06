using System.Security.Cryptography;
using System.Text;

namespace AstroLan.Daemon;

/// <summary>
/// Sends this peer's nickname and avatar over each newly established encrypted session, so profiles work
/// without the signaling server (invite-code mode). The avatar is split into chunks that fit one application
/// message and the whole profile is repeated a few times, because UDP may drop datagrams.
/// </summary>
internal sealed class ProfileExchange
{
    // Chat payloads start with a nickname, which can never contain control characters, so 0x01 marks a profile chunk.
    private const char Marker = '\u0001';
    private const int ChunkChars = 2400;
    private const int MaximumAvatarBytes = 65_536;
    private const int MaximumChunks = 64;
    private static readonly TimeSpan[] SendDelays = [TimeSpan.Zero, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(6)];

    private readonly string _nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(8));
    private readonly string[] _chunks;
    private readonly object _gate = new();
    private readonly Dictionary<ulong, Assembly> _incoming = new();
    private readonly Action<ulong, string, string?> _onProfile;

    public ProfileExchange(string nickname, string? avatarBase64, Action<ulong, string, string?> onProfile)
    {
        _onProfile = onProfile;
        string nicknameBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(nickname));
        string avatar = avatarBase64 ?? string.Empty;
        int count = Math.Max(1, (avatar.Length + ChunkChars - 1) / ChunkChars);
        _chunks = Enumerable.Range(0, count)
            .Select(index => $"{Marker}P\n{_nonce}\n{index}\n{count}\n{nicknameBase64}\n" +
                avatar.Substring(index * ChunkChars, Math.Min(ChunkChars, Math.Max(0, avatar.Length - index * ChunkChars))))
            .ToArray();
    }

    public static bool IsProfileMessage(ReadOnlySpan<byte> payload) => payload.Length > 2 && payload[0] == (byte)Marker && payload[1] == (byte)'P';

    public async Task SendAsync(Func<ReadOnlyMemory<byte>, Task> send, CancellationToken cancellationToken)
    {
        try
        {
            foreach (TimeSpan delay in SendDelays)
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                foreach (string chunk in _chunks)
                {
                    await send(Encoding.UTF8.GetBytes(chunk)).ConfigureAwait(false);
                    await Task.Delay(15, cancellationToken).ConfigureAwait(false); // Avoid bursting the NAT/receiver.
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    public void Receive(ulong peerId, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > 4096)
            return;
        string[] parts = Encoding.UTF8.GetString(payload).Split('\n', 6);
        if (parts.Length != 6 || parts[0] != $"{Marker}P" || parts[1].Length is 0 or > 32 ||
            !int.TryParse(parts[2], out int index) || !int.TryParse(parts[3], out int count) ||
            count is < 1 or > MaximumChunks || index < 0 || index >= count || parts[4].Length > 64 || parts[5].Length > ChunkChars)
            return;

        string? completedAvatar;
        string nicknameBase64;
        lock (_gate)
        {
            if (!_incoming.TryGetValue(peerId, out Assembly? assembly) || assembly.Nonce != parts[1] || assembly.Chunks.Length != count)
                _incoming[peerId] = assembly = new Assembly(parts[1], new string?[count]);
            if (assembly.Delivered || assembly.Chunks[index] is not null)
                return;
            assembly.Chunks[index] = parts[5];
            if (assembly.Chunks.Any(static chunk => chunk is null))
                return;
            assembly.Delivered = true;
            completedAvatar = string.Concat(assembly.Chunks);
            nicknameBase64 = parts[4];
        }

        string nickname;
        try
        {
            nickname = Encoding.UTF8.GetString(Convert.FromBase64String(nicknameBase64));
            if (completedAvatar.Length > 0)
            {
                byte[] avatarBytes = Convert.FromBase64String(completedAvatar);
                if (avatarBytes.Length > MaximumAvatarBytes)
                    completedAvatar = null;
            }
        }
        catch (FormatException)
        {
            return;
        }
        if (string.IsNullOrWhiteSpace(nickname) || nickname.Length > 24 || nickname.Any(char.IsControl))
            return;
        _onProfile(peerId, nickname, string.IsNullOrEmpty(completedAvatar) ? null : completedAvatar);
    }

    private sealed class Assembly(string nonce, string?[] chunks)
    {
        public string Nonce { get; } = nonce;
        public string?[] Chunks { get; } = chunks;
        public bool Delivered { get; set; }
    }
}
