using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace AstroLan.Daemon;

/// <summary>
/// Measures the round-trip time to every connected peer with small encrypted application messages: a probe
/// ("\u0001I" + token) is broadcast every few seconds and each peer echoes the token back ("\u0001O" + token).
/// The messages contain no line break, so older versions treat them as malformed chat and drop them; their
/// ping simply stays unknown.
/// </summary>
internal sealed class LatencyProbe
{
    private const byte Marker = 0x01;
    private const byte Probe = (byte)'I';
    private const byte Echo = (byte)'O';
    private const int TokenChars = 16;
    private const int MessageLength = 2 + TokenChars;
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan TokenLifetime = TimeSpan.FromSeconds(20);

    private readonly ConcurrentDictionary<string, long> _sentTimestamps = new(StringComparer.Ordinal);
    private readonly Action<ulong, int> _onRoundTrip;

    public LatencyProbe(Action<ulong, int> onRoundTrip) => _onRoundTrip = onRoundTrip;

    public static bool IsProbeMessage(ReadOnlySpan<byte> payload) =>
        payload.Length == MessageLength && payload[0] == Marker && payload[1] is Probe or Echo;

    /// <summary>Broadcasts a probe every few seconds until cancelled.</summary>
    public async Task RunAsync(Func<ReadOnlyMemory<byte>, Task<int>> broadcast, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(Interval);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                long now = Stopwatch.GetTimestamp();
                foreach ((string oldToken, long sentAt) in _sentTimestamps)
                    if (Stopwatch.GetElapsedTime(sentAt, now) > TokenLifetime)
                        _sentTimestamps.TryRemove(oldToken, out _);

                string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(TokenChars / 2));
                _sentTimestamps[token] = now;
                await broadcast(Create(Probe, token)).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException)
        {
            // The coordinator is shutting down.
        }
    }

    /// <summary>Answers a peer's probe, or records the round trip of an echo of one of ours.</summary>
    public void Receive(ulong peerId, ReadOnlySpan<byte> payload, Func<ulong, ReadOnlyMemory<byte>, Task<bool>> sendTo)
    {
        if (!IsProbeMessage(payload))
            return;
        string token = Encoding.ASCII.GetString(payload[2..]);
        if (!token.All(Uri.IsHexDigit))
            return;
        if (payload[1] == Probe)
        {
            _ = ReplyAsync(peerId, token, sendTo);
            return;
        }
        if (_sentTimestamps.TryGetValue(token, out long sentAt))
            _onRoundTrip(peerId, (int)Math.Min(int.MaxValue, Math.Round(Stopwatch.GetElapsedTime(sentAt).TotalMilliseconds)));
    }

    private static async Task ReplyAsync(ulong peerId, string token, Func<ulong, ReadOnlyMemory<byte>, Task<bool>> sendTo)
    {
        try
        {
            await sendTo(peerId, Create(Echo, token)).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException
                                              or System.Net.Sockets.SocketException or CryptographicException)
        {
            // The session is going away; the next probe will tell.
        }
    }

    private static byte[] Create(byte kind, string token)
    {
        byte[] message = new byte[MessageLength];
        message[0] = Marker;
        message[1] = kind;
        Encoding.ASCII.GetBytes(token, message.AsSpan(2));
        return message;
    }
}
