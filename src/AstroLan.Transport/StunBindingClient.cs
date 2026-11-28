using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace AstroLan.Transport;

/// <summary>Performs an RFC 8489 STUN Binding transaction on an already-bound UDP socket.</summary>
public static class StunBindingClient
{
    private const uint MagicCookie = 0x2112A442;
    private const ushort BindingRequest = 0x0001;
    private const ushort BindingSuccessResponse = 0x0101;
    private const ushort BindingErrorResponse = 0x0111;
    private const ushort XorMappedAddress = 0x0020;
    private const int HeaderLength = 20;
    private const int TransactionIdLength = 12;
    private const int MaximumResponseLength = 2048;
    private static readonly TimeSpan InitialRto = TimeSpan.FromMilliseconds(500);

    private static readonly HashSet<ushort> KnownAttributes =
    [
        0x0001, 0x0002, 0x0003, 0x0004, 0x0005, 0x0006, 0x0008, 0x0009, 0x000A,
        0x0014, 0x0015, 0x001C, 0x001D, 0x001E, 0x0020, 0x0024, 0x0025,
        0x8022, 0x8023, 0x8028
    ];

    /// <summary>
    /// Gets the server-reflexive endpoint for the socket's current local binding.
    /// Run this before starting another receive loop on the same socket.
    /// </summary>
    public static async Task<IPEndPoint> DiscoverMappedEndpointAsync(
        Socket socket,
        IPEndPoint stunServer,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(socket);
        ArgumentNullException.ThrowIfNull(stunServer);
        if (socket.SocketType != SocketType.Dgram || socket.ProtocolType != ProtocolType.Udp)
            throw new ArgumentException("A UDP datagram socket is required.", nameof(socket));
        if (socket.LocalEndPoint is null)
            throw new ArgumentException("Bind the UDP socket before STUN discovery.", nameof(socket));
        if (socket.AddressFamily != stunServer.AddressFamily)
            throw new ArgumentException("Socket and STUN server address families must match.", nameof(stunServer));
        if (timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout));

        byte[] transactionId = RandomNumberGenerator.GetBytes(TransactionIdLength);
        byte[] request = new byte[HeaderLength];
        BinaryPrimitives.WriteUInt16BigEndian(request, BindingRequest);
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(2), 0);
        BinaryPrimitives.WriteUInt32BigEndian(request.AsSpan(4), MagicCookie);
        transactionId.CopyTo(request.AsSpan(8));

        byte[] receiveBuffer = ArrayPool<byte>.Shared.Rent(MaximumResponseLength);
        var stopwatch = Stopwatch.StartNew();
        TimeSpan rto = InitialRto;
        try
        {
            while (stopwatch.Elapsed < timeout)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await socket.SendToAsync(request.AsMemory(), SocketFlags.None, stunServer, cancellationToken)
                    .ConfigureAwait(false);

                TimeSpan attemptDuration = rto < timeout - stopwatch.Elapsed ? rto : timeout - stopwatch.Elapsed;
                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                attemptCts.CancelAfter(attemptDuration);
                while (!attemptCts.IsCancellationRequested)
                {
                    SocketReceiveFromResult result;
                    EndPoint template = stunServer.AddressFamily == AddressFamily.InterNetworkV6
                        ? new IPEndPoint(IPAddress.IPv6Any, 0)
                        : new IPEndPoint(IPAddress.Any, 0);
                    try
                    {
                        result = await socket.ReceiveFromAsync(
                            receiveBuffer.AsMemory(0, MaximumResponseLength),
                            SocketFlags.None,
                            template,
                            attemptCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (SocketException exception) when (
                        exception.SocketErrorCode == SocketError.MessageSize && !cancellationToken.IsCancellationRequested)
                    {
                        continue;
                    }

                    if (result.RemoteEndPoint is not IPEndPoint source || !source.Equals(stunServer))
                        continue;

                    ReadOnlySpan<byte> response = receiveBuffer.AsSpan(0, result.ReceivedBytes);
                    if (!TryParseResponse(response, transactionId, out IPEndPoint? mappedEndpoint, out bool isError))
                        continue;
                    if (isError)
                        throw new IOException("STUN server returned a Binding error response.");
                    if (mappedEndpoint is not null)
                        return mappedEndpoint;
                }

                rto = TimeSpan.FromTicks(Math.Min(rto.Ticks * 2, TimeSpan.FromSeconds(4).Ticks));
            }

            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException("STUN Binding transaction timed out.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(transactionId);
            CryptographicOperations.ZeroMemory(request);
            CryptographicOperations.ZeroMemory(receiveBuffer);
            ArrayPool<byte>.Shared.Return(receiveBuffer);
        }
    }

    private static bool TryParseResponse(
        ReadOnlySpan<byte> message,
        ReadOnlySpan<byte> transactionId,
        out IPEndPoint? mappedEndpoint,
        out bool isError)
    {
        mappedEndpoint = null;
        isError = false;
        if (message.Length < HeaderLength || (message[0] & 0xC0) != 0 ||
            BinaryPrimitives.ReadUInt32BigEndian(message[4..]) != MagicCookie ||
            !CryptographicOperations.FixedTimeEquals(message.Slice(8, TransactionIdLength), transactionId))
            return false;

        ushort messageType = BinaryPrimitives.ReadUInt16BigEndian(message);
        if (messageType != BindingSuccessResponse && messageType != BindingErrorResponse)
            return false;

        int attributeBytes = BinaryPrimitives.ReadUInt16BigEndian(message[2..]);
        if ((attributeBytes & 3) != 0 || message.Length != HeaderLength + attributeBytes)
            return false;

        int offset = HeaderLength;
        while (offset < message.Length)
        {
            if (message.Length - offset < 4)
                return false;
            ushort type = BinaryPrimitives.ReadUInt16BigEndian(message[offset..]);
            int valueLength = BinaryPrimitives.ReadUInt16BigEndian(message[(offset + 2)..]);
            int paddedLength = (valueLength + 3) & ~3;
            if (paddedLength > message.Length - offset - 4)
                return false;

            ReadOnlySpan<byte> value = message.Slice(offset + 4, valueLength);
            if (type == XorMappedAddress && messageType == BindingSuccessResponse)
            {
                if (TryDecodeXorMappedAddress(value, message.Slice(4, 4), transactionId, out mappedEndpoint))
                    return true;
            }
            else if (type < 0x8000 && !KnownAttributes.Contains(type))
            {
                return false;
            }

            offset += 4 + paddedLength;
        }

        isError = messageType == BindingErrorResponse;
        return isError;
    }

    private static bool TryDecodeXorMappedAddress(
        ReadOnlySpan<byte> value,
        ReadOnlySpan<byte> cookie,
        ReadOnlySpan<byte> transactionId,
        out IPEndPoint? endpoint)
    {
        endpoint = null;
        if (value.Length < 4 || value[0] != 0)
            return false;

        int port = BinaryPrimitives.ReadUInt16BigEndian(value[2..]) ^ (int)(MagicCookie >> 16);
        if (port is < 1 or > ushort.MaxValue)
            return false;

        if (value[1] == 0x01 && value.Length == 8)
        {
            Span<byte> addressBytes = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(addressBytes,
                BinaryPrimitives.ReadUInt32BigEndian(value[4..]) ^ MagicCookie);
            endpoint = new IPEndPoint(new IPAddress(addressBytes), port);
            return true;
        }

        if (value[1] == 0x02 && value.Length == 20)
        {
            Span<byte> mask = stackalloc byte[16];
            cookie.CopyTo(mask);
            transactionId.CopyTo(mask[4..]);
            Span<byte> addressBytes = stackalloc byte[16];
            for (int index = 0; index < addressBytes.Length; index++)
                addressBytes[index] = (byte)(value[4 + index] ^ mask[index]);
            endpoint = new IPEndPoint(new IPAddress(addressBytes), port);
            return true;
        }

        return false;
    }
}
