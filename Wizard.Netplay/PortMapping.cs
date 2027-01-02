using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace WiiWizard.Core.Netplay;

public static class PortMapping
{
    internal sealed record Route(string InterfaceId, IPEndPoint Gateway);
    private static readonly ConcurrentDictionary<(IPEndPoint Local, IPEndPoint Gateway), byte> Active = new();

    public static IPEndPoint? TryGetLanEndpoint(int localPort) =>
        LocalEndpoint(localPort, AddressFamily.InterNetwork) ?? LocalEndpoint(localPort, AddressFamily.InterNetworkV6);

    private static IPEndPoint? LocalEndpoint(int localPort, AddressFamily family)
    {
        ValidatePort(localPort);
        try
        {
            // udp connect asks the os for a route without sending a datagram
            using var route = new Socket(family, SocketType.Dgram, ProtocolType.Udp);
            var ipv6 = family == AddressFamily.InterNetworkV6;
            route.Connect(IPAddress.Parse(ipv6 ? "2001:db8::1" : "192.0.2.1"), 5351);
            if (route.LocalEndPoint is not IPEndPoint source) return null;
            var address = source.Address;
            bool usable = ipv6 ? IsPublicAddress(address) || address.IsIPv6UniqueLocal : IsUnicast(address);
            return usable ? new IPEndPoint(address, localPort) : null;
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            return null;
        }
    }

    public static Task<PortLease?> TryOpenAsync(int localPort, CancellationToken ct) =>
        TryOpenAsync(localPort, ct, null);

    internal static async Task<PortLease?> TryOpenAsync(int localPort, CancellationToken ct, Action? privateAddress)
    {
        var ipv4 = await TryRouteAsync(localPort, AddressFamily.InterNetwork, ct, privateAddress).ConfigureAwait(false);
        if (ipv4 != null || !Socket.OSSupportsIPv6) return ipv4;
        return await TryRouteAsync(localPort, AddressFamily.InterNetworkV6, ct, privateAddress).ConfigureAwait(false);
    }

    private static Task<PortLease?> TryRouteAsync(int localPort, AddressFamily family, CancellationToken ct, Action? privateAddress)
    {
        ct.ThrowIfCancellationRequested();
        var local = LocalEndpoint(localPort, family);
        if (local == null || FindRoute(local.Address) is not { } route)
            return Task.FromResult<PortLease?>(null);

        return TryOpenAsync(local, route.Gateway, ct, stillCurrent: () =>
            RouteMatches(local, route, LocalEndpoint(localPort, family), FindRoute(local.Address)),
            privateAddress: privateAddress);
    }

    internal static bool? RouteMatches(IPEndPoint original, Route route, IPEndPoint? preferred, Route? current)
    {
        // a bound ipv6 socket can keep using its original address after a privacy address rotation
        if (original.AddressFamily == AddressFamily.InterNetworkV6 && current == route) return true;
        if (preferred == null) return null;
        return preferred.Equals(original) && current == route;
    }

    internal static async Task<PortLease?> TryOpenAsync(IPEndPoint local, IPEndPoint gateway, CancellationToken ct,
        Func<TimeSpan, CancellationToken, Task>? delay = null, Func<bool?>? stillCurrent = null, Action? privateAddress = null)
    {
        ValidatePort(local.Port);
        ct.ThrowIfCancellationRequested();
        var client = new PortMappingClient(local, gateway, stillCurrent);
        // nat-pmp has no nonce, so reserve the port until deletion finishes
        var key = (local, gateway);
        if (!Active.TryAdd(key, 0)) return null;

        PortLease? lease = null;
        try
        {
            var grant = await client.MapAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (client.PrivateAddress) privateAddress?.Invoke();
            if (grant == null || grant.RemainingSeconds <= 0) return null;
            lease = new PortLease(client, grant, () => Active.TryRemove(key, out _), delay ?? Task.Delay);
            if (ct.IsCancellationRequested)
            {
                await lease.DisposeAsync().ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
            }
            return lease;
        }
        finally
        {
            if (lease == null)
            {
                try { await client.DeleteAsync().ConfigureAwait(false); }
                finally { Active.TryRemove(key, out _); }
            }
        }
    }

    private static void ValidatePort(int port)
    {
        if (port is < 1 or > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(port));
    }

    private static Route? FindRoute(IPAddress local)
    {
        try
        {
            Route? result = null;
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up ||
                    adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;

                var properties = adapter.GetIPProperties();
                var source = properties.UnicastAddresses.FirstOrDefault(a => a.Address.Equals(local));
                if (source == null) continue;
                if (result != null) return null;
                var addresses = properties.GatewayAddresses.Select(g => g.Address);
                var gateway = local.AddressFamily == AddressFamily.InterNetworkV6
                    ? SelectIpv6Gateway(local, properties.GetIPv6Properties()?.Index ?? 0, addresses)
                    : SelectGateway(local, source.PrefixLength, addresses);
                if (gateway == null) return null;
                result = new Route(adapter.Id, new IPEndPoint(gateway, 5351));
            }
            return result;
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            return null;
        }
    }

    internal static IPAddress? SelectIpv6Gateway(IPAddress local, int index, IEnumerable<IPAddress> gateways)
    {
        if (index <= 0 || local.AddressFamily != AddressFamily.InterNetworkV6 ||
            local.IsIPv4MappedToIPv6 || !IsPublicAddress(local)) return null;
        IPAddress? result = null;
        foreach (var address in gateways)
        {
            // a link-local router address is meaningful only on the source interface.
            if (address.AddressFamily != AddressFamily.InterNetworkV6 || address.IsIPv6Multicast ||
                address.IsIPv4MappedToIPv6 || address.Equals(local) || address.Equals(IPAddress.IPv6Any) ||
                IPAddress.IsLoopback(address) || address.ScopeId != 0 && address.ScopeId != index) continue;
            if (!address.IsIPv6LinkLocal) return null;
            var scoped = new IPAddress(address.GetAddressBytes(), index);
            if (result != null && !result.Equals(scoped)) return null;
            result = scoped;
        }
        return result;
    }

    internal static IPAddress? SelectGateway(IPAddress local, int prefixLength, IEnumerable<IPAddress> gateways)
    {
        if (prefixLength is < 1 or > 31) return null;
        var subnet = new IPNetwork(local, prefixLength);
        IPAddress? result = null;
        foreach (var address in gateways)
        {
            if (!IsUnicast(address) || address.Equals(local) || !subnet.Contains(address)) continue;
            var hostMask = uint.MaxValue >> prefixLength;
            var host = BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes()) & hostMask;
            if (prefixLength < 31 && (host == 0 || host == hostMask)) continue;
            if (result != null && !result.Equals(address)) return null;
            result = address;
        }
        return result;
    }

    internal static bool IsUnicast(IPAddress address) =>
        address.AddressFamily == AddressFamily.InterNetwork &&
        address.GetAddressBytes() is [> 0 and < 224 and not 127, _, _, _] and not [169, 254, _, _];

    public static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
            return IsUnicast(address) && bytes is not (
                [10, ..] or [100, >= 64 and <= 127, ..] or [172, >= 16 and <= 31, ..] or
                [192, 168, ..] or [192, 0, 0 or 2, _] or [192, 88, 99, _] or
                [198, 18 or 19, ..] or [198, 51, 100, _] or [203, 0, 113, _]);

        // global unicast, excluding special-purpose, documentation and transition prefixes
        return address.ScopeId == 0 && bytes is [>= 0x20 and <= 0x3f, ..] and not (
            [0x20, 1, < 2, ..] or [0x20, 1, 0x0d, 0xb8, ..] or [0x20, 2, ..] or
            [0x3f, 0xff, < 0x10, ..]);
    }

    private static bool Unavailable(Exception ex) => ex is SocketException or NetworkInformationException
        or NotSupportedException or IOException or UnauthorizedAccessException;
}

public sealed class PortLease : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly PortMappingClient _client;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Action _release;
    private readonly Task _renewal;
    private volatile TaskCompletionSource _refresh = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _disposal;
    private volatile PortGrant? _grant;

    internal PortLease(PortMappingClient client, PortGrant grant, Action release,
        Func<TimeSpan, CancellationToken, Task> delay)
    {
        _client = client;
        _grant = grant;
        _release = release;
        _delay = delay;
        _renewal = RenewAsync(_stop.Token);
    }

    public event Action? Changed;

    public IPEndPoint? ExternalEndpoint
    {
        get
        {
            if (_stop.IsCancellationRequested || _grant is not { RemainingSeconds: > 0 } grant) return null;
            var endpoint = grant.Endpoint;
            return new IPEndPoint(new IPAddress(endpoint.Address.GetAddressBytes()), endpoint.Port);
        }
    }

    internal void RequestRefresh() => _refresh.TrySetResult();

    private async Task WaitForRenewalAsync(double seconds, CancellationToken ct)
    {
        var refresh = _refresh.Task;
        var earliest = _client.RefreshAfter;
        if (seconds <= earliest || refresh.IsCompleted)
        {
            await _delay(TimeSpan.FromSeconds(Math.Min(seconds, earliest)), ct).ConfigureAwait(false);
            return;
        }

        var started = Stopwatch.GetTimestamp();
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var scheduled = _delay(TimeSpan.FromSeconds(seconds), timer.Token);
        if (await Task.WhenAny(scheduled, refresh).ConfigureAwait(false) == scheduled)
        {
            await scheduled.ConfigureAwait(false);
            return;
        }

        timer.Cancel();
        try { await scheduled.ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        var wait = TimeSpan.FromSeconds(earliest) - Stopwatch.GetElapsedTime(started);
        if (wait > TimeSpan.Zero) await _delay(wait, ct).ConfigureAwait(false);
    }

    private async Task RenewAsync(CancellationToken ct)
    {
        int failures = 0;
        try
        {
            while (_grant is { } grant)
            {
                var remaining = grant.RemainingSeconds;
                if (remaining <= 0) break;
                var seconds = _client.RenewAfter(remaining);
                if (seconds >= remaining)
                {
                    await _delay(TimeSpan.FromMilliseconds(Math.Ceiling(remaining * 1000)), ct).ConfigureAwait(false);
                    continue;
                }
                await WaitForRenewalAsync(seconds, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (grant.RemainingSeconds <= 0) break;
                var renewed = await _client.MapAsync(ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (_client.Invalidated || grant.RemainingSeconds <= 0) break;
                // coalesce disconnects and retry briefly if the gateway is still offline
                if (_refresh.Task.IsCompleted && (renewed != null || ++failures >= 4))
                {
                    _refresh = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    failures = 0;
                }
                if (renewed == null) continue;
                _grant = renewed;
                if (!grant.Endpoint.Equals(renewed.Endpoint)) Changed?.Invoke();
            }
            _grant = null;
            if (!ct.IsCancellationRequested) Changed?.Invoke();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            _grant = null;
            await _client.DeleteAsync().ConfigureAwait(false);
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate) return new ValueTask(_disposal ??= CloseAsync());
    }

    private async Task CloseAsync()
    {
        try
        {
            _stop.Cancel();
            await _renewal.ConfigureAwait(false);
        }
        finally
        {
            _stop.Dispose();
            _release();
        }
    }
}
