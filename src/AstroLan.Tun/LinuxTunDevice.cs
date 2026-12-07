using System.Buffers;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace AstroLan.Tun;

/// <summary>
/// Linux TUN interface on /dev/net/tun. Creating the interface and assigning its address need CAP_NET_ADMIN
/// (root, or the capability granted to the daemon binary by the .deb package). The interface is non-persistent:
/// the kernel removes it, with its address and route, when the file descriptor is closed.
/// </summary>
[SupportedOSPlatform("linux")]
[SupportedOSPlatform("android")]
public sealed class LinuxTunDevice : ITunDevice
{
    private const int MaximumIpPacketSize = 0xFFFF;
    private const int OpenReadWrite = 2;       // O_RDWR
    private const int OpenCloseOnExec = 0x80000; // O_CLOEXEC
    private const uint TunSetInterface = 0x400454CA; // TUNSETIFF
    private const short InterfaceTun = 0x0001;        // IFF_TUN
    private const short InterfaceNoPacketInfo = 0x1000; // IFF_NO_PI
    private const short InterfaceUp = 0x1;            // IFF_UP
    private const short InterfaceRunning = 0x40;      // IFF_RUNNING
    private const uint SetInterfaceAddress = 0x8916;  // SIOCSIFADDR
    private const uint SetInterfaceNetmask = 0x891C;  // SIOCSIFNETMASK
    private const uint GetInterfaceFlags = 0x8913;    // SIOCGIFFLAGS
    private const uint SetInterfaceFlags = 0x8914;    // SIOCSIFFLAGS
    private const uint SetInterfaceMtu = 0x8922;      // SIOCSIFMTU
    private const short PollIn = 0x0001;
    private const int InterfaceRequestSize = 40;      // struct ifreq
    private const int InterfaceNameSize = 16;         // IFNAMSIZ

    private readonly int _fd;
    private readonly object _lifecycleGate = new();
    private Task? _readTask;
    private int _disposed;

    private LinuxTunDevice(int fd, string name)
    {
        _fd = fd;
        InterfaceName = name;
    }

    public string InterfaceName { get; }

    /// <summary>
    /// Takes over an interface that is already configured and up, such as the descriptor Android's VpnService
    /// returns. The device owns the descriptor and closes it on disposal.
    /// </summary>
    public static LinuxTunDevice FromDescriptor(int fd, string name)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(fd);
        return new LinuxTunDevice(fd, name);
    }

    /// <summary>Creates the interface, assigns the IPv4 address and brings it up.</summary>
    public static LinuxTunDevice Create(string requestedName, IPAddress address, int prefixLength, int mtu = 1380)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.AddressFamily != AddressFamily.InterNetwork)
            throw new ArgumentException("Only IPv4 is supported.", nameof(address));
        if (prefixLength is < 1 or > 30)
            throw new ArgumentOutOfRangeException(nameof(prefixLength));
        string name = SanitizeName(requestedName);

        int fd = open("/dev/net/tun", OpenReadWrite | OpenCloseOnExec);
        if (fd < 0)
            throw NativeError("Could not open /dev/net/tun");
        try
        {
            Span<byte> request = stackalloc byte[InterfaceRequestSize];
            WriteName(request, name);
            BinaryPrimitives.WriteInt16LittleEndian(request[InterfaceNameSize..], (short)(InterfaceTun | InterfaceNoPacketInfo));
            if (ioctl(fd, TunSetInterface, ref MemoryMarshal.GetReference(request)) < 0)
                throw NativeError("Could not create the TUN interface (CAP_NET_ADMIN is required)");
            string actualName = ReadName(request);

            int control = socket(2 /* AF_INET */, 2 /* SOCK_DGRAM */, 0);
            if (control < 0)
                throw NativeError("Could not open a control socket");
            try
            {
                SetAddress(control, actualName, SetInterfaceAddress, address);
                byte[] mask = new byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(mask, uint.MaxValue << (32 - prefixLength));
                SetAddress(control, actualName, SetInterfaceNetmask, new IPAddress(mask));

                request.Clear();
                WriteName(request, actualName);
                BinaryPrimitives.WriteInt32LittleEndian(request[InterfaceNameSize..], mtu);
                if (ioctl(control, SetInterfaceMtu, ref MemoryMarshal.GetReference(request)) < 0)
                    throw NativeError("Could not set the interface MTU");

                request.Clear();
                WriteName(request, actualName);
                if (ioctl(control, GetInterfaceFlags, ref MemoryMarshal.GetReference(request)) < 0)
                    throw NativeError("Could not read interface flags");
                short flags = BinaryPrimitives.ReadInt16LittleEndian(request[InterfaceNameSize..]);
                BinaryPrimitives.WriteInt16LittleEndian(request[InterfaceNameSize..], (short)(flags | InterfaceUp | InterfaceRunning));
                if (ioctl(control, SetInterfaceFlags, ref MemoryMarshal.GetReference(request)) < 0)
                    throw NativeError("Could not bring the interface up");
            }
            finally
            {
                close(control);
            }
            return new LinuxTunDevice(fd, actualName);
        }
        catch
        {
            close(fd);
            throw;
        }
    }

    public Task ReadPacketsAsync(Func<ReadOnlyMemory<byte>, ValueTask> onPacket, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(onPacket);
        lock (_lifecycleGate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_readTask is not null)
                throw new InvalidOperationException("The TUN device is already being read.");
            _readTask = Task.Factory.StartNew(() => ReadLoop(onPacket, cancellationToken), cancellationToken,
                TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
            return _readTask;
        }
    }

    private async Task ReadLoop(Func<ReadOnlyMemory<byte>, ValueTask> onPacket, CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(MaximumIpPacketSize);
        try
        {
            var poll = new PollFd { Fd = _fd, Events = PollIn };
            while (!cancellationToken.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
            {
                // Poll with a short timeout so cancellation and disposal are noticed promptly.
                poll.Revents = 0;
                int ready = Poll(ref poll, 1, 250);
                if (ready < 0)
                {
                    if (Marshal.GetLastPInvokeError() == 4 /* EINTR */)
                        continue;
                    throw NativeError("Polling the TUN device failed");
                }
                if (ready == 0 || (poll.Revents & PollIn) == 0)
                    continue;

                nint read = ReadPacket(buffer);
                if (read < 0)
                {
                    int error = Marshal.GetLastPInvokeError();
                    if (error is 4 or 11 /* EINTR, EAGAIN */)
                        continue;
                    if (Volatile.Read(ref _disposed) != 0)
                        return;
                    throw new IOException($"Reading the TUN device failed: {new Win32Exception(error).Message}");
                }
                if (read > 0)
                    await onPacket(buffer.AsMemory(0, (int)read)).ConfigureAwait(false);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private unsafe nint ReadPacket(byte[] buffer)
    {
        fixed (byte* pointer = buffer)
            return read(_fd, pointer, (nuint)buffer.Length);
    }

    private static unsafe int Poll(ref PollFd descriptor, nuint count, int timeout)
    {
        fixed (PollFd* pointer = &descriptor)
            return poll(pointer, count, timeout);
    }

    public unsafe bool TryWritePacket(ReadOnlySpan<byte> packet)
    {
        if (packet.IsEmpty || packet.Length > MaximumIpPacketSize || Volatile.Read(ref _disposed) != 0)
            return false;
        fixed (byte* pointer = packet)
            return write(_fd, pointer, (nuint)packet.Length) == packet.Length;
    }

    public async ValueTask DisposeAsync()
    {
        Task? readTask;
        lock (_lifecycleGate)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            readTask = _readTask;
        }
        if (readTask is not null)
        {
            try { await readTask.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (IOException) { }
        }
        close(_fd); // Non-persistent interface: the kernel deletes it here.
    }

    private static void SetAddress(int control, string name, uint request, IPAddress address)
    {
        Span<byte> buffer = stackalloc byte[InterfaceRequestSize];
        WriteName(buffer, name);
        Span<byte> sockaddr = buffer[InterfaceNameSize..];
        BinaryPrimitives.WriteUInt16LittleEndian(sockaddr, 2); // sin_family = AF_INET (host order on x86/ARM)
        address.TryWriteBytes(sockaddr[4..8], out _);         // sin_addr, network order
        if (ioctl(control, request, ref MemoryMarshal.GetReference(buffer)) < 0)
            throw NativeError($"Could not set {(request == SetInterfaceAddress ? "the address" : "the netmask")} of {name}");
    }

    private static string SanitizeName(string name)
    {
        string clean = new(name.Where(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '%').ToArray());
        if (clean.Length == 0)
            clean = "astrolan";
        return clean.Length > InterfaceNameSize - 1 ? clean[..(InterfaceNameSize - 1)] : clean;
    }

    private static void WriteName(Span<byte> request, string name)
    {
        request[..InterfaceNameSize].Clear();
        System.Text.Encoding.ASCII.GetBytes(name, request[..(InterfaceNameSize - 1)]);
    }

    private static string ReadName(ReadOnlySpan<byte> request)
    {
        ReadOnlySpan<byte> name = request[..InterfaceNameSize];
        int end = name.IndexOf((byte)0);
        return System.Text.Encoding.ASCII.GetString(end < 0 ? name : name[..end]);
    }

    private static IOException NativeError(string message)
    {
        int error = Marshal.GetLastPInvokeError();
        return new IOException($"{message}: {new Win32Exception(error).Message} (errno {error}).");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int Fd;
        public short Events;
        public short Revents;
    }

    [DllImport("libc", SetLastError = true)] private static extern int open([MarshalAs(UnmanagedType.LPStr)] string path, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int close(int fd);
    [DllImport("libc", SetLastError = true)] private static extern int socket(int domain, int type, int protocol);
    [DllImport("libc", SetLastError = true)] private static extern int ioctl(int fd, nuint request, ref byte argument);
    [DllImport("libc", SetLastError = true)] private static extern unsafe nint read(int fd, byte* buffer, nuint count);
    [DllImport("libc", SetLastError = true)] private static extern unsafe nint write(int fd, byte* buffer, nuint count);
    [DllImport("libc", SetLastError = true)] private static extern unsafe int poll(PollFd* descriptors, nuint count, int timeout);
}
