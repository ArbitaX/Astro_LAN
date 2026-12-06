using System.Buffers;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace AstroLan.Tun;

/// <summary>
/// Windows Layer 3 packet adapter backed by Wintun. This class owns its adapter session and
/// native DLL reference. The caller is responsible for IP addressing and route configuration.
/// </summary>
public sealed class WintunDevice : IAsyncDisposable
{
    private const uint MinimumRingCapacity = 0x20000;
    private const uint MaximumRingCapacity = 0x4000000;
    private const uint DefaultRingCapacity = 0x400000;
    private const int MaximumIpPacketSize = 0xFFFF;
    private const int ErrorNoMoreItems = 259;
    private const int ErrorBufferOverflow = 111;
    private const int ErrorHandleEof = 38;

    private readonly WintunApi _api;
    private readonly IntPtr _adapter;
    private readonly IntPtr _session;
    private readonly EventWaitHandle _readEvent;
    private readonly object _lifecycleGate = new();
    private readonly object _sendGate = new();
    private readonly CancellationTokenSource _shutdown = new();
    private Task? _readerTask;
    private int _disposed;

    private WintunDevice(WintunApi api, IntPtr adapter, IntPtr session, string adapterName)
    {
        _api = api;
        _adapter = adapter;
        _session = session;
        AdapterName = adapterName;
        IntPtr readEvent = api.GetReadWaitEvent(session);
        if (readEvent == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "WintunGetReadWaitEvent failed.");

        _readEvent = new EventWaitHandle(false, EventResetMode.AutoReset)
        {
            SafeWaitHandle = new SafeWaitHandle(readEvent, ownsHandle: false)
        };
    }

    public string AdapterName { get; }

    public static WintunDevice OpenOrCreate(
        string dllPath,
        string adapterName = "AstroLan",
        string tunnelType = "AstroLan",
        uint ringCapacity = DefaultRingCapacity,
        Guid? adapterGuid = null)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Wintun is available only on Windows.");
        ArgumentException.ThrowIfNullOrWhiteSpace(dllPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(adapterName);
        ArgumentException.ThrowIfNullOrWhiteSpace(tunnelType);
        if (ringCapacity < MinimumRingCapacity || ringCapacity > MaximumRingCapacity ||
            (ringCapacity & (ringCapacity - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(ringCapacity), "Ring capacity must be a power of two from 128 KiB to 64 MiB.");

        WintunApi api = new(Path.GetFullPath(dllPath));
        IntPtr adapter = IntPtr.Zero;
        IntPtr session = IntPtr.Zero;
        try
        {
            adapter = api.OpenAdapter(adapterName);
            if (adapter == IntPtr.Zero)
            {
                Guid requestedGuid = adapterGuid ?? CreateStableGuid(adapterName);
                adapter = api.CreateAdapter(adapterName, tunnelType, ref requestedGuid);
            }
            if (adapter == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Unable to open or create the Wintun adapter.");

            session = api.StartSession(adapter, ringCapacity);
            if (session == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "WintunStartSession failed.");

            var device = new WintunDevice(api, adapter, session, adapterName);
            return device;
        }
        catch
        {
            if (session != IntPtr.Zero)
                api.EndSession(session);
            if (adapter != IntPtr.Zero)
                api.CloseAdapter(adapter);
            api.Dispose();
            throw;
        }
    }

    /// <summary>Loads the bundled win-x64 Wintun DLL from the application's output directory.</summary>
    public static WintunDevice OpenBundled(
        string adapterName = "AstroLan",
        string tunnelType = "AstroLan",
        uint ringCapacity = DefaultRingCapacity,
        Guid? adapterGuid = null) =>
        OpenOrCreate(Path.Combine(AppContext.BaseDirectory, "wintun.dll"), adapterName, tunnelType, ringCapacity, adapterGuid);

    /// <summary>
    /// Drains packets from Wintun and awaits the callback before reusing its pooled copy.
    /// The packet memory is valid only until the callback completes.
    /// </summary>
    public Task ReadPacketsAsync(
        Func<ReadOnlyMemory<byte>, ValueTask> onPacket,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(onPacket);
        lock (_lifecycleGate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_readerTask is not null)
                throw new InvalidOperationException("Only one Wintun receive loop may run per session.");

            var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
            _readerTask = Task.Run(() => ReadPacketsCoreAsync(onPacket, linkedCancellation.Token, linkedCancellation));
            return _readerTask;
        }
    }

    private async Task ReadPacketsCoreAsync(
        Func<ReadOnlyMemory<byte>, ValueTask> onPacket,
        CancellationToken cancellationToken,
        CancellationTokenSource linkedCancellation)
    {
        byte[] packetBuffer = ArrayPool<byte>.Shared.Rent(MaximumIpPacketSize);
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                IntPtr packet = _api.ReceivePacket(_session, out uint packetSize);
                if (packet != IntPtr.Zero)
                {
                    try
                    {
                        if (packetSize is 0 or > MaximumIpPacketSize)
                            throw new InvalidDataException($"Wintun returned invalid IP packet size {packetSize}.");
                        int size = checked((int)packetSize);
                        Marshal.Copy(packet, packetBuffer, 0, size);
                        _api.ReleaseReceivePacket(_session, packet);
                        packet = IntPtr.Zero;
                        await onPacket(packetBuffer.AsMemory(0, size)).ConfigureAwait(false);
                    }
                    finally
                    {
                        if (packet != IntPtr.Zero)
                            _api.ReleaseReceivePacket(_session, packet);
                    }
                    continue;
                }

                int error = Marshal.GetLastPInvokeError();
                if (error == ErrorNoMoreItems)
                {
                    await WaitForReadEventAsync(cancellationToken).ConfigureAwait(false);
                    continue;
                }
                if (error == ErrorHandleEof && Volatile.Read(ref _disposed) != 0)
                    return;
                throw new Win32Exception(error, "WintunReceivePacket failed.");
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(packetBuffer);
            ArrayPool<byte>.Shared.Return(packetBuffer);
            linkedCancellation.Dispose();
        }
    }

    /// <summary>Writes an IPv4 or IPv6 packet to the virtual interface. Returns false if its ring is full.</summary>
    public unsafe bool TryWritePacket(ReadOnlySpan<byte> packet)
    {
        if (packet.IsEmpty || packet.Length > MaximumIpPacketSize)
            throw new ArgumentOutOfRangeException(nameof(packet), "IP packet size must be from 1 to 65535 bytes.");

        lock (_sendGate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            IntPtr nativePacket = _api.AllocateSendPacket(_session, (uint)packet.Length);
            if (nativePacket == IntPtr.Zero)
            {
                int error = Marshal.GetLastPInvokeError();
                if (error == ErrorBufferOverflow)
                    return false;
                throw new Win32Exception(error, "WintunAllocateSendPacket failed.");
            }

            packet.CopyTo(new Span<byte>(nativePacket.ToPointer(), packet.Length));
            _api.SendPacket(_session, nativePacket);
            return true;
        }
    }

    private async Task WaitForReadEventAsync(CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RegisteredWaitHandle registration = ThreadPool.RegisterWaitForSingleObject(
            _readEvent,
            static (state, timedOut) =>
            {
                if (!timedOut)
                    ((TaskCompletionSource)state!).TrySetResult();
            },
            completion,
            Timeout.Infinite,
            executeOnlyOnce: true);
        using CancellationTokenRegistration cancellation = cancellationToken.Register(
            static state => ((TaskCompletionSource)state!).TrySetCanceled(), completion);
        try
        {
            await completion.Task.ConfigureAwait(false);
        }
        finally
        {
            registration.Unregister(null);
        }
    }

    private static Guid CreateStableGuid(string adapterName)
    {
        byte[] material = System.Text.Encoding.UTF8.GetBytes($"AstroLan.Wintun.{adapterName}");
        byte[] digest = SHA256.HashData(material);
        CryptographicOperations.ZeroMemory(material);
        Guid result = new(digest.AsSpan(0, 16));
        CryptographicOperations.ZeroMemory(digest);
        return result;
    }

    public ValueTask DisposeAsync()
    {
        return DisposeCoreAsync();
    }

    private async ValueTask DisposeCoreAsync()
    {
        Task? readerTask;
        lock (_lifecycleGate)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            _shutdown.Cancel();
            readerTask = _readerTask;
        }

        if (readerTask is not null)
        {
            try
            {
                await readerTask.ConfigureAwait(false);
            }
            catch
            {
                // The reader task reports its own failure to its caller; disposal must still release native resources.
            }
        }

        lock (_sendGate)
        {
            _readEvent.Dispose();
            _api.EndSession(_session);
            _api.CloseAdapter(_adapter);
            _api.Dispose();
        }
        _shutdown.Dispose();
    }

    private sealed class WintunApi : IDisposable
    {
        private readonly IntPtr _library;
        private readonly CloseAdapterDelegate _closeAdapter;
        private readonly StartSessionDelegate _startSession;
        private readonly EndSessionDelegate _endSession;
        private readonly GetReadWaitEventDelegate _getReadWaitEvent;
        private readonly ReceivePacketDelegate _receivePacket;
        private readonly ReleaseReceivePacketDelegate _releaseReceivePacket;
        private readonly AllocateSendPacketDelegate _allocateSendPacket;
        private readonly SendPacketDelegate _sendPacket;
        private readonly OpenAdapterDelegate _openAdapter;
        private readonly CreateAdapterDelegate _createAdapter;

        public WintunApi(string dllPath)
        {
            _library = NativeLibrary.Load(dllPath);
            try
            {
                _closeAdapter = Load<CloseAdapterDelegate>("WintunCloseAdapter");
                _startSession = Load<StartSessionDelegate>("WintunStartSession");
                _endSession = Load<EndSessionDelegate>("WintunEndSession");
                _getReadWaitEvent = Load<GetReadWaitEventDelegate>("WintunGetReadWaitEvent");
                _receivePacket = Load<ReceivePacketDelegate>("WintunReceivePacket");
                _releaseReceivePacket = Load<ReleaseReceivePacketDelegate>("WintunReleaseReceivePacket");
                _allocateSendPacket = Load<AllocateSendPacketDelegate>("WintunAllocateSendPacket");
                _sendPacket = Load<SendPacketDelegate>("WintunSendPacket");
                _openAdapter = Load<OpenAdapterDelegate>("WintunOpenAdapter");
                _createAdapter = Load<CreateAdapterDelegate>("WintunCreateAdapter");
            }
            catch
            {
                NativeLibrary.Free(_library);
                throw;
            }
        }

        public IntPtr OpenAdapter(string name) => _openAdapter(name);
        public IntPtr CreateAdapter(string name, string type, ref Guid requestedGuid) => _createAdapter(name, type, ref requestedGuid);
        public IntPtr StartSession(IntPtr adapter, uint capacity) => _startSession(adapter, capacity);
        public void EndSession(IntPtr session) => _endSession(session);
        public IntPtr GetReadWaitEvent(IntPtr session) => _getReadWaitEvent(session);
        public IntPtr ReceivePacket(IntPtr session, out uint packetSize) => _receivePacket(session, out packetSize);
        public void ReleaseReceivePacket(IntPtr session, IntPtr packet) => _releaseReceivePacket(session, packet);
        public IntPtr AllocateSendPacket(IntPtr session, uint packetSize) => _allocateSendPacket(session, packetSize);
        public void SendPacket(IntPtr session, IntPtr packet) => _sendPacket(session, packet);
        public void CloseAdapter(IntPtr adapter) => _closeAdapter(adapter);

        private T Load<T>(string exportName) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(_library, exportName));

        public void Dispose() => NativeLibrary.Free(_library);

        [UnmanagedFunctionPointer(CallingConvention.Winapi, CharSet = CharSet.Unicode, SetLastError = true)]
        private delegate IntPtr OpenAdapterDelegate(string name);
        [UnmanagedFunctionPointer(CallingConvention.Winapi, CharSet = CharSet.Unicode, SetLastError = true)]
        private delegate IntPtr CreateAdapterDelegate(string name, string tunnelType, ref Guid requestedGuid);
        [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)]
        private delegate void CloseAdapterDelegate(IntPtr adapter);
        [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)]
        private delegate IntPtr StartSessionDelegate(IntPtr adapter, uint capacity);
        [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)]
        private delegate void EndSessionDelegate(IntPtr session);
        [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)]
        private delegate IntPtr GetReadWaitEventDelegate(IntPtr session);
        [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)]
        private delegate IntPtr ReceivePacketDelegate(IntPtr session, out uint packetSize);
        [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)]
        private delegate void ReleaseReceivePacketDelegate(IntPtr session, IntPtr packet);
        [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)]
        private delegate IntPtr AllocateSendPacketDelegate(IntPtr session, uint packetSize);
        [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)]
        private delegate void SendPacketDelegate(IntPtr session, IntPtr packet);
    }
}
