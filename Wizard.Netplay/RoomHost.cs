using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using static WiiWizard.Core.Netplay.RoomProtocol;

namespace WiiWizard.Core.Netplay;

public enum RoomRoute { LocalNetwork, MappingUnavailable, SharedAddress, Direct }

public sealed class RoomHost : NetplaySession
{
    private sealed class Guest(string name, string ticket, int slot)
    {
        public readonly string Name = name, Ticket = ticket;
        public int Slot = slot;
        public RoomConnection? Link;
        public LinkLatency Latency = new();
        public bool Ready;
        public bool Confirmed;
        public long Joined = Stopwatch.GetTimestamp();
        public long Disconnected;
    }

    private readonly List<Guest> _guests = [];
    private readonly DirectHost _server;
    private readonly Task _accept, _heartbeat;
    private readonly IPEndPoint? _fallback;
    private readonly RoomRoute _fallbackRoute;
    private readonly PortLease? _lease;
    private HostTimeline? _timeline;
    private int _revision, _delay;

    public string PartyId { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
    private IPEndPoint? PublicEndpoint => _lease?.ExternalEndpoint is { } mapped &&
        PortMapping.IsPublicAddress(mapped.Address) ? mapped : null;
    public string? Invite
    {
        get
        {
            lock (Gate)
            {
                if (Ended.IsCompleted) return null;
                return (PublicEndpoint ?? _fallback) is { } endpoint ? _server.Invite(endpoint) : null;
            }
        }
    }
    public RoomRoute Route => PublicEndpoint == null ? _fallbackRoute : RoomRoute.Direct;
    public int Port => _server.Port;
    internal string LoopbackInvite => _server.Invite(new(IPAddress.Loopback, Port));

    private RoomHost(GameFingerprint game, string name, DirectHost server, IPEndPoint? fallback, PortLease? lease,
        RoomRoute fallbackRoute)
        : base(game, name)
    {
        _server = server;
        _fallback = fallback;
        _lease = lease;
        _fallbackRoute = fallbackRoute;
        _ = Invite;
        if (_lease != null) _lease.Changed += OnMappingChanged;
        Publish(Snapshot(1));
        _accept = AcceptAsync();
        _heartbeat = HeartbeatAsync();
    }

    public static Task<RoomHost> CreateAsync(VerifiedGame game, string name, bool lanOnly,
        string? manualEndpoint, CancellationToken ct) =>
        CreateAsync(game.Fingerprint, name, lanOnly, manualEndpoint, ct);

    internal static async Task<RoomHost> CreateAsync(GameFingerprint game, string name, bool lanOnly,
        string? manualEndpoint, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!ValidName(name)) throw new ArgumentException("Choose a nickname of up to 24 visible characters.");
        IPEndPoint? manual = null;
        if (manualEndpoint != null && (lanOnly || !IPEndPoint.TryParse(manualEndpoint, out manual) || manual.Port < 1024))
            throw new ArgumentException("Choose a direct address with a TCP port from 1024 to 65535.");
        var server = DirectHost.Listen(manual?.Port ?? 0);
        PortLease? lease = null;
        try
        {
            var route = RoomRoute.LocalNetwork;
            if (manual != null && PortMapping.IsPublicAddress(manual.Address)) route = RoomRoute.Direct;
            else if (manual == null && !lanOnly)
            {
                route = RoomRoute.MappingUnavailable;
                lease = await PortMapping.TryOpenAsync(server.Port, ct, () => route = RoomRoute.SharedAddress)
                    .ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            var fallback = manual ?? PortMapping.TryGetLanEndpoint(server.Port);
            return new(game, name, server, fallback, lease, route);
        }
        catch
        {
            try { if (lease != null) await lease.DisposeAsync().ConfigureAwait(false); }
            finally { await server.DisposeAsync().ConfigureAwait(false); }
            throw;
        }
    }

    private void OnMappingChanged()
    {
        lock (Gate)
        {
            if (Ended.IsCompleted) return;
            if (PublicEndpoint is { } current)
            {
                var update = Encode(Packet.Endpoint, _server.Invite(current));
                foreach (var guest in _guests) guest.Link?.Send(update);
            }
            BroadcastRoster();
        }
    }

    public bool Swap(int from, int to)
    {
        lock (Gate)
        {
            if (Ended.IsCompleted || _timeline != null || from is < 2 or > 4 || to is < 2 or > 4 ||
                from == to || _guests.Find(m => m.Slot == from) is not { } source) return false;
            if (_guests.Find(m => m.Slot == to) is { } target) target.Slot = from;
            source.Slot = to;
            RosterChanged();
            return true;
        }
    }

    public bool Start()
    {
        lock (Gate)
        {
            if (Ended.IsCompleted || !View.CanStart) return false;
            _delay = LinkLatency.Frames(_guests.Max(g => g.Latency.Startup));
            _timeline = new(View.Members.Select(m => m.Slot), _delay);
            BroadcastRoster();
            return true;
        }
    }

    private RoomView Snapshot(int localSlot) => new(localSlot,
        [new(1, Name, true, true, null), .. _guests.OrderBy(g => g.Slot).Select(g =>
            new RoomMember(g.Slot, g.Name, g.Ready, g.Link != null, g.Latency.Last))],
        _revision, _delay, _timeline != null);

    private void RosterChanged()
    {
        _revision++;
        foreach (var guest in _guests) guest.Ready = false;
        BroadcastRoster();
    }

    private void BroadcastRoster()
    {
        Publish(Snapshot(1));
        foreach (var guest in _guests)
            guest.Link?.Send(Encode(Packet.Roster, Snapshot(guest.Slot)));
    }

    private async Task AcceptAsync()
    {
        var connections = new List<Task>();
        try
        {
            await foreach (var peer in _server.AcceptAsync(Stop).ConfigureAwait(false))
            {
                connections.RemoveAll(task => task.IsCompletedSuccessfully);
                if (connections.Count >= 12) await peer.DisposeAsync().ConfigureAwait(false);
                else connections.Add(ServeAsync(peer));
            }
        }
        catch (OperationCanceledException) when (Stop.IsCancellationRequested) { }
        finally { await Task.WhenAll(connections).ConfigureAwait(false); }
    }

    private EndReason? Join(Greeting hello, DirectPeer peer, out Guest? guest)
    {
        guest = null;
        if (Ended.IsCompleted) return EndReason.Closed;
        if (hello.Version != RoomProtocol.Version) return EndReason.Version;
        if (Check(hello.Game, Game) is { } reason) return reason;
        if (!ValidName(hello.Name) || hello.Ticket.Length != 64 || !hello.Ticket.All(char.IsAsciiHexDigit))
            return EndReason.Invalid;
        var found = _guests.Find(m => m.Ticket == hello.Ticket);
        if (hello.Resume)
        {
            if (found == null || !found.Confirmed || hello.Name != found.Name ||
                !(_timeline?.CanResume(hello.Received) ?? (hello.Received == 0))) return EndReason.Expired;
            if (hello.ReadyRevision != _revision)
            {
                if (_timeline != null)
                {
                    End(EndReason.LostPlayer);
                    return EndReason.LostPlayer;
                }
                found.Ready = false;
            }
            found.Link?.Abort();
            guest = found;
        }
        else if (hello.Received != 0 || hello.ReadyRevision != -1) return EndReason.Invalid;
        else if (found != null)
        {
            // the admission reply may have been lost. retry the same unready seat.
            if (_timeline != null || found.Ready || found.Name != hello.Name) return EndReason.Invalid;
            found.Link?.Abort();
            found.Confirmed = false;
            found.Joined = Stopwatch.GetTimestamp();
            guest = found;
        }
        else
        {
            if (_guests.Count == 3 || _timeline != null) return EndReason.Full;
            int slot = Enumerable.Range(2, 3).First(slot => _guests.All(g => g.Slot != slot));
            guest = new(hello.Name, hello.Ticket, slot);
            _guests.Add(guest);
        }
        guest.Link = new RoomConnection(peer);
        guest.Latency = new();
        _timeline?.UpdateLatency(_guests.Select(g => g.Latency));
        if (found != null) BroadcastRoster();
        else RosterChanged();
        _timeline?.Replay(hello.Received, guest.Link.Send);
        Ping(guest);
        return null;
    }

    private async Task ServeAsync(DirectPeer peer)
    {
        Guest? guest = null;
        RoomConnection? link = null;
        await using var owned = peer;
        try
        {
            EndReason? denied;
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(Stop))
            {
                limit.CancelAfter(TimeSpan.FromSeconds(5));
                var hello = Decode<Greeting>(await peer.ReceiveAsync(limit.Token).ConfigureAwait(false), Packet.Join);
                lock (Gate)
                {
                    denied = Join(hello, peer, out guest);
                    link = guest?.Link;
                }
                if (denied != null)
                {
                    // a failed resume can also end the room and cancel Stop.
                    using var reply = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    await peer.SendAsync(new byte[] { (byte)Packet.End, (byte)denied.Value }, reply.Token).ConfigureAwait(false);
                    return;
                }
            }
            await link!.RunAsync(data => Handle(guest!, link, data)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException or ObjectDisposedException) { }
        finally
        {
            lock (Gate)
            {
                if (!Ended.IsCompleted && guest != null && link != null && guest.Link == link)
                {
                    guest.Link = null;
                    if (guest.Confirmed)
                    {
                        guest.Disconnected = Stopwatch.GetTimestamp();
                        _lease?.RequestRefresh();
                        BroadcastRoster();
                    }
                    else
                    {
                        _guests.Remove(guest);
                        RosterChanged();
                    }
                }
            }
        }
    }

    private void Handle(Guest guest, RoomConnection link, byte[] packet)
    {
        lock (Gate)
        {
            if (Ended.IsCompleted || guest.Link != link) return;
            if (!guest.Confirmed)
            {
                if (packet is not [(byte)Packet.Accept]) throw Invalid();
                guest.Confirmed = true;
                link.Send([(byte)Packet.Accept]);
                return;
            }
            switch ((Packet)packet[0])
            {
                case Packet.Ready:
                    var change = Decode<ReadyChange>(packet, Packet.Ready);
                    if (_timeline == null && change.Revision == _revision && change.Ready != guest.Ready)
                    {
                        guest.Ready = change.Ready;
                        BroadcastRoster();
                    }
                    break;
                case Packet.Input when _timeline != null:
                    Submit(guest.Slot, packet);
                    break;
                case Packet.Pong:
                    if (guest.Latency.Pong(Index(packet, Packet.Pong)))
                        _timeline?.UpdateLatency(_guests.Select(g => g.Latency));
                    break;
                case Packet.Leave when packet.Length == 2:
                    guest.Link = null;
                    if (_timeline != null)
                        End(packet[1] == (byte)EndReason.LaunchFailed ? EndReason.LaunchFailed : EndReason.LostPlayer);
                    else
                    {
                        _guests.Remove(guest);
                        RosterChanged();
                    }
                    break;
                default:
                    throw Invalid();
            }
        }
    }

    private static void Ping(Guest guest)
    {
        guest.Link!.Send(Numbered(Packet.Ping, guest.Latency.Ping()));
    }

    private async Task HeartbeatAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        bool refreshRoster = false;
        try
        {
            while (await timer.WaitForNextTickAsync(Stop).ConfigureAwait(false))
            {
                lock (Gate)
                {
                    if (Ended.IsCompleted) return;
                    refreshRoster = !refreshRoster;
                    if (!refreshRoster && _timeline == null) continue;
                    foreach (var member in _guests.Where(g => g.Link != null))
                    {
                        if (!member.Confirmed && Stopwatch.GetElapsedTime(member.Joined).TotalSeconds > 5)
                            member.Link!.Abort();
                        else Ping(member);
                    }
                    if (_guests.RemoveAll(g => g.Link == null && Stopwatch.GetElapsedTime(g.Disconnected).TotalSeconds > 30) != 0)
                    {
                        if (_timeline != null) End(EndReason.Timeout);
                        else RosterChanged();
                    }
                    else if (refreshRoster) BroadcastRoster();
                }
            }
        }
        catch (OperationCanceledException) when (Stop.IsCancellationRequested) { }
    }

    private protected override void SendInput(byte[] packet) => Submit(1, packet);

    private void Submit(int slot, byte[] packet)
    {
        var error = _timeline!.Submit(slot, packet, frame =>
        {
            Inputs.Confirm(frame, 1);
            foreach (var guest in _guests) guest.Link?.Send(frame);
        });
        if (error.HasValue) End(error.Value);
    }

    private protected override void Disconnect(EndReason reason)
    {
        foreach (var guest in _guests) guest.Link?.Finish([(byte)Packet.End, (byte)reason]);
    }

    private protected override async Task ShutdownAsync()
    {
        try
        {
            if (_lease != null)
            {
                _lease.Changed -= OnMappingChanged;
                await _lease.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            await _server.DisposeAsync().ConfigureAwait(false);
            await Task.WhenAll(_accept, _heartbeat).ConfigureAwait(false);
        }
    }
}
