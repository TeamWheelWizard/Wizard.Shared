using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using static System.Buffers.Binary.BinaryPrimitives;

namespace WiiWizard.Core.Netplay;

internal sealed record PortGrant(IPEndPoint Endpoint, uint Lifetime, long Sent)
{
    public double RemainingSeconds => Math.Min(Lifetime, PortMappingClient.Lifetime) - Stopwatch.GetElapsedTime(Sent).TotalSeconds;
}

internal sealed class PortMappingClient(IPEndPoint local, IPEndPoint gateway, Func<bool?>? stillCurrent)
{
    internal const uint Lifetime = 7200;
    private readonly byte[] _nonce = RandomNumberGenerator.GetBytes(12);
    private bool _natPmp;
    private bool _pendingPcp;
    private bool _routeLost;
    private PortGrant? _confirmed;
    private (uint Seconds, long Received)? _epoch;
    private uint _errorLifetime;

    public bool Invalidated { get; private set; }
    public bool PrivateAddress { get; private set; }

    private bool OnOriginalRoute()
    {
        if (_routeLost) return false;
        if (stillCurrent == null) return true;
        var current = stillCurrent();
        if (current == false) _routeLost = Invalidated = true;
        return current == true;
    }

    public async Task<PortGrant?> MapAsync(CancellationToken ct)
    {
        _errorLifetime = 0;
        if (Invalidated || !OnOriginalRoute()) return null;
        var previous = _confirmed;

        // rfc 6886 section 1.1: check for pcp again when renewing an older nat-pmp lease
        var sent = Stopwatch.GetTimestamp();
        var reply = await ExchangeAsync(PcpMap(previous?.Endpoint, Lifetime), ct).ConfigureAwait(false);
        if (reply == null) return null;
        _pendingPcp = false;
        if (reply[0] == 2)
        {
            var lifetime = ReadUInt32BigEndian(reply.AsSpan(4));
            if (reply[3] != 0)
            {
                _errorLifetime = Math.Min(lifetime, Lifetime);
                return null;
            }
            _natPmp = false;
            var address = new IPAddress(reply.AsSpan(44, 16));
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            _confirmed = new PortGrant(new IPEndPoint(address, ReadUInt16BigEndian(reply.AsSpan(42))), lifetime, sent);
            if (!PortMapping.IsPublicAddress(address)) PrivateAddress = Invalidated = true;
            return Invalidated ? null : _confirmed;
        }

        _natPmp = true;
        var info = await ExchangeAsync([0, 0], ct).ConfigureAwait(false);
        if (info == null || ReadUInt16BigEndian(info.AsSpan(2)) != 0) return null;
        var external = new IPAddress(info.AsSpan(8, 4));
        if (!PortMapping.IsPublicAddress(external))
        {
            PrivateAddress = Invalidated = true;
            return null;
        }
        var started = Stopwatch.GetTimestamp();
        var map = await ExchangeAsync(NatPmpMap(previous?.Endpoint, Lifetime), ct).ConfigureAwait(false);
        if (map == null || ReadUInt16BigEndian(map.AsSpan(2)) != 0)
        {
            if (previous != null && !previous.Endpoint.Address.Equals(external)) Invalidated = true;
            return null;
        }
        return _confirmed = new PortGrant(new IPEndPoint(external, ReadUInt16BigEndian(map.AsSpan(10))),
            ReadUInt32BigEndian(map.AsSpan(12)), started);
    }

    public double RefreshAfter => Math.Max(4, _errorLifetime);

    public double RenewAfter(double remaining) => _natPmp
        ? Math.Max(_errorLifetime, Math.Max(0.5, remaining / 2))
        : Math.Max(RefreshAfter, remaining * (0.5 + Random.Shared.NextDouble() / 8));

    public async Task DeleteAsync()
    {
        // only pcp lets us safely roll back a request whose reply was lost
        if ((!_pendingPcp || _natPmp) && _confirmed is not { RemainingSeconds: > 0 }) return;
        if (!OnOriginalRoute()) return;
        var request = _natPmp ? NatPmpMap(null, 0) : PcpMap(null, 0);
        await ExchangeAsync(request, CancellationToken.None, deleting: true).ConfigureAwait(false);
    }

    internal static bool ConsistentEpoch(bool natPmp, uint previous, uint current, long elapsed)
    {
        long delta = (long)current - previous;
        if (natPmp) return (delta + 2) * 8 >= elapsed * 7;
        return delta >= -1 && elapsed + 2 >= delta - delta / 16 && delta + 2 >= elapsed - elapsed / 16;
    }

    private bool CheckEpoch(byte[] reply)
    {
        var now = Stopwatch.GetTimestamp();
        var seconds = ReadUInt32BigEndian(reply.AsSpan(reply[0] == 0 ? 4 : 8));
        var previous = _epoch;
        _epoch = (seconds, now);
        if (previous == null || ConsistentEpoch(reply[0] == 0, previous.Value.Seconds, seconds,
                (long)Stopwatch.GetElapsedTime(previous.Value.Received, now).TotalSeconds)) return true;

        Invalidated = true;
        _confirmed = null;
        return false;
    }

    private byte[] PcpMap(IPEndPoint? previous, uint lifetime)
    {
        var request = new byte[60];
        request[0] = 2;
        request[1] = 1;
        WriteUInt32BigEndian(request.AsSpan(4), lifetime);
        local.Address.MapToIPv6().TryWriteBytes(request.AsSpan(8), out _);
        _nonce.CopyTo(request, 24);
        request[36] = (byte)ProtocolType.Tcp;
        WriteUInt16BigEndian(request.AsSpan(40), (ushort)local.Port);
        if (lifetime != 0)
            WriteUInt16BigEndian(request.AsSpan(42), (ushort)(previous?.Port ?? local.Port));
        var any = local.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any;
        (previous?.Address ?? any).MapToIPv6().TryWriteBytes(request.AsSpan(44), out _);
        return request;
    }

    private byte[] NatPmpMap(IPEndPoint? previous, uint lifetime)
    {
        var request = new byte[12];
        request[1] = 2;
        WriteUInt16BigEndian(request.AsSpan(4), (ushort)local.Port);
        if (lifetime != 0)
            WriteUInt16BigEndian(request.AsSpan(6), (ushort)(previous?.Port ?? local.Port));
        WriteUInt32BigEndian(request.AsSpan(8), lifetime);
        return request;
    }

    private async Task<byte[]?> ExchangeAsync(byte[] request, CancellationToken ct, bool deleting = false)
    {
        try
        {
            using var socket = new UdpClient(local.AddressFamily) { Ttl = 1 };
            bool ipv6 = local.AddressFamily == AddressFamily.InterNetworkV6;
            if (ipv6)
            {
                // use the listener's global address even though the next hop is link-local.
                socket.Client.Bind(new IPEndPoint(local.Address, 0));
            }
            socket.Connect(gateway);
            if (socket.Client.LocalEndPoint is not IPEndPoint source || !source.Address.Equals(local.Address))
            {
                _routeLost = Invalidated = true;
                return null;
            }

            var pcp = request[0] == 2;
            var natMap = !pcp && request[1] == 2 && !deleting;
            // pcp renewals already have their own schedule, at least four seconds apart
            var attempts = deleting || pcp ? 2 : 3;
            if (pcp && !deleting && _confirmed != null) attempts = 1;
            var interval = pcp && !deleting ? 3000d : 250d;
            var started = Stopwatch.GetTimestamp();
            for (var i = 0; i < attempts; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (!OnOriginalRoute()) return null;
                if (pcp && !deleting) interval *= 0.9 + Random.Shared.NextDouble() * 0.2;
                var wait = Math.Min(interval, 4000 - Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                interval *= 2;
                if (_confirmed != null && (!deleting || !pcp))
                    wait = Math.Min(wait, _confirmed.RemainingSeconds * 1000);
                if (wait < 1) return null;

                // after a nat-pmp send, wait for a matching grant even if cancellation arrives
                using var timeout = natMap ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromMilliseconds(wait));
                try
                {
                    ct.ThrowIfCancellationRequested();
                    if (pcp && !deleting) _pendingPcp = true;
                    await socket.SendAsync(request, timeout.Token).ConfigureAwait(false);
                    while (true)
                    {
                        timeout.Token.ThrowIfCancellationRequested();
                        var reply = await socket.ReceiveAsync(timeout.Token).ConfigureAwait(false);
                        if (!reply.RemoteEndPoint.Equals(gateway) || !Matches(request, reply.Buffer, deleting, ipv6)) continue;
                        if (!OnOriginalRoute()) return null;
                        // never downgrade a confirmed pcp mapping
                        if (pcp && reply.Buffer[0] == 0 && _confirmed != null && !_natPmp) return null;
                        if (!CheckEpoch(reply.Buffer)) return null;
                        return reply.Buffer;
                    }
                }
                catch (OperationCanceledException) { ct.ThrowIfCancellationRequested(); }
            }
        }
        catch (Exception ex) when (ex is SocketException or NotSupportedException) { }
        ct.ThrowIfCancellationRequested();
        return null;
    }

    internal static bool Matches(ReadOnlySpan<byte> request, ReadOnlySpan<byte> reply, bool deleting = false, bool ipv6 = false)
    {
        if (request[0] == 0)
        {
            if (request[1] == 0)
                return reply.Length == 12 && reply[0] == 0 && reply[1] == 128 &&
                    (ReadUInt16BigEndian(reply[2..]) != 0 || PortMapping.IsUnicast(new IPAddress(reply[8..])));

            if (reply.Length != 16 || reply[0] != 0 || reply[1] != 130 || !reply[8..10].SequenceEqual(request[4..6]))
                return false;
            if (ReadUInt16BigEndian(reply[2..]) != 0) return true;
            return (ReadUInt16BigEndian(reply[10..]) == 0) == deleting && (ReadUInt32BigEndian(reply[12..]) == 0) == deleting;
        }

        if (reply is [0, 0, 0, 1, _, _, _, _]) return !deleting && !ipv6;
        if (reply.Length is < 60 or > 1100 || reply.Length % 4 != 0 || reply[0] != 2 || reply[1] != 129 ||
            !reply[24..37].SequenceEqual(request[24..37]) || !reply[40..42].SequenceEqual(request[40..42]))
            return false;

        // skip unknown options but reject truncated options and unsolicited third-party mappings
        for (var i = 60; i < reply.Length;)
        {
            if (reply[i] == 1) return false;
            i += 4 + ((ReadUInt16BigEndian(reply[(i + 2)..]) + 3) & ~3);
            if (i > reply.Length) return false;
        }
        if (reply[3] != 0) return true;
        if (deleting) return ReadUInt32BigEndian(reply[4..]) == 0 && reply[42..60].SequenceEqual(request[42..60]);
        var address = new IPAddress(reply[44..60]);
        return ReadUInt32BigEndian(reply[4..]) != 0 && ReadUInt16BigEndian(reply[42..]) != 0 &&
            (ipv6 ? !address.IsIPv4MappedToIPv6 && PortMapping.IsPublicAddress(address)
                : address.IsIPv4MappedToIPv6 && PortMapping.IsUnicast(address.MapToIPv4()));
    }
}
