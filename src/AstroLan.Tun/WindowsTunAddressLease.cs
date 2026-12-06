using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace AstroLan.Tun;

/// <summary>
/// Temporarily assigns one IPv4 address to a Wintun interface and removes that address on disposal.
/// The process must have administrator rights. The interface route is created by Windows with the address.
/// </summary>
public sealed class WindowsTunAddressLease : IAsyncDisposable
{
    private readonly string _adapterName;
    private readonly IPAddress _address;
    private int _disposed;

    private WindowsTunAddressLease(string adapterName, IPAddress address)
    {
        _adapterName = adapterName;
        _address = address;
    }

    public static async Task<WindowsTunAddressLease> AssignIpv4Async(
        string adapterName,
        IPAddress address,
        int prefixLength,
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("This address configurator uses the Windows IPv4 stack.");
        ArgumentException.ThrowIfNullOrWhiteSpace(adapterName);
        ArgumentNullException.ThrowIfNull(address);
        if (adapterName.Length > 64 || adapterName.Any(static character =>
            !char.IsAsciiLetterOrDigit(character) && character is not (' ' or '-' or '_' or '.')))
            throw new ArgumentException("Adapter name contains unsupported characters.", nameof(adapterName));
        if (address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(address))
            throw new ArgumentException("A non-loopback IPv4 address is required.", nameof(address));
        if (prefixLength is < 1 or > 30)
            throw new ArgumentOutOfRangeException(nameof(prefixLength), "Virtual LAN prefixes must be between /1 and /30.");

        uint addressValue = ReadUInt32(address);
        uint mask = uint.MaxValue << (32 - prefixLength);
        uint hostPart = addressValue & ~mask;
        if (hostPart == 0 || hostPart == ~mask || address.Equals(IPAddress.Broadcast))
            throw new ArgumentException("The interface address must be a usable host address, not a network or broadcast address.", nameof(address));

        string subnetMask = FormatUInt32(mask);
        string netshPath = Path.Combine(Environment.SystemDirectory, "netsh.exe");
        ProcessResult result = await RunNetshAsync(
            netshPath,
            ["interface", "ipv4", "add", "address", $"name={adapterName}", $"address={address}",
             $"mask={subnetMask}", "type=unicast", "store=active"],
            cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw new InvalidOperationException(
                $"Could not assign {address}/{prefixLength} to Wintun adapter '{adapterName}'. " +
                $"netsh exit code: {result.ExitCode}. {result.StandardError}{result.StandardOutput}".Trim());

        return new WindowsTunAddressLease(adapterName, address);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        string netshPath = Path.Combine(Environment.SystemDirectory, "netsh.exe");
        ProcessResult result = await RunNetshAsync(
            netshPath,
            ["interface", "ipv4", "delete", "address", $"name={_adapterName}", $"address={_address}", "store=active"],
            CancellationToken.None).ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw new InvalidOperationException(
                $"Could not remove temporary address {_address} from Wintun adapter '{_adapterName}'. " +
                $"netsh exit code: {result.ExitCode}. {result.StandardError}{result.StandardOutput}".Trim());
    }

    private static async Task<ProcessResult> RunNetshAsync(
        string netshPath,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = netshPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
            throw new InvalidOperationException("Failed to start netsh.exe.");

        Task<string> stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        return new ProcessResult(process.ExitCode, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false));
    }

    private static uint ReadUInt32(IPAddress address)
    {
        byte[] bytes = address.GetAddressBytes();
        return ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
    }

    private static string FormatUInt32(uint value) =>
        $"{value >> 24}.{(value >> 16) & 0xFF}.{(value >> 8) & 0xFF}.{value & 0xFF}";

    private readonly record struct ProcessResult(int ExitCode, string StandardOutput, string StandardError);
}
