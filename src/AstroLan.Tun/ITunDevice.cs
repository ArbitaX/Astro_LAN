namespace AstroLan.Tun;

/// <summary>A layer-3 virtual network interface carrying raw IP packets (Wintun on Windows, /dev/net/tun on Linux).</summary>
public interface ITunDevice : IAsyncDisposable
{
    /// <summary>Reads packets until cancelled. Packet memory is valid only until the callback completes.</summary>
    Task ReadPacketsAsync(Func<ReadOnlyMemory<byte>, ValueTask> onPacket, CancellationToken cancellationToken = default);

    /// <summary>Queues one IP packet towards the local operating system. Returns false if it was dropped.</summary>
    bool TryWritePacket(ReadOnlySpan<byte> packet);
}
