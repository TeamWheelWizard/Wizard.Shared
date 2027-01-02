using System.Security.Cryptography;
using static WiiWizard.Core.Netplay.RoomProtocol;

namespace WiiWizard.Core.Netplay;

public sealed class RoomGuest : NetplaySession
{
    private readonly string _ticket = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private readonly TaskCompletionSource _admitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Func<CancellationToken, Task<GameFingerprint>>? _verify;
    private CancellationTokenSource? _attempt;
    private bool _retryNow;
    private string _invite;
    private RoomConnection? _link;
    private Task _loop = Task.CompletedTask;
    private RoomView? _approved;
    private int _localSlot;
    private int _frozenDelay;
    public bool Consented { get { lock (Gate) return _approved != null; } }

    private RoomGuest(GameFingerprint game, string name, string invite, Func<CancellationToken, Task<GameFingerprint>>? verify)
        : base(game, name) => (_invite, _verify) = (invite, verify);

    public static Task<RoomGuest> JoinAsync(VerifiedGame game, string name, string invite, CancellationToken ct,
        Func<CancellationToken, Task<VerifiedGame>> verify) =>
        JoinAsync(game.Fingerprint, name, invite, ct,
            async token => (await verify(token).ConfigureAwait(false)).Fingerprint);

    internal static async Task<RoomGuest> JoinAsync(GameFingerprint game, string name, string invite, CancellationToken ct,
        Func<CancellationToken, Task<GameFingerprint>>? verify = null)
    {
        ct.ThrowIfCancellationRequested();
        if (!DirectPeer.IsValidInvite(invite.Trim())) throw new FormatException("Invalid direct invite.");
        var room = new RoomGuest(game, name, invite.Trim(), verify);
        try
        {
            room._loop = room.StayConnectedAsync();
            var admitted = await Task.WhenAny(room._admitted.Task, room.Ended)
                .WaitAsync(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
            if (admitted == room.Ended) throw new InvalidOperationException(await room.Ended.ConfigureAwait(false));
            return room;
        }
        catch (Exception ex)
        {
            await room.DisposeAsync().ConfigureAwait(false);
            if (ex is TimeoutException)
                throw new IOException("Couldn’t reach the host. Check that the room is open and the address is reachable.");
            throw;
        }
    }

    private async Task<DirectPeer> ConnectAsync(bool resume, CancellationToken ct)
    {
        string invite;
        lock (Gate) invite = _invite;
        var peer = await DirectPeer.ConnectAsync(invite, ct).ConfigureAwait(false);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            Greeting hello;
            lock (Gate) hello = new(RoomProtocol.Version, Game, Name, _ticket, Inputs.Received, resume,
                _approved?.Revision ?? -1);
            await peer.SendAsync(Encode(Packet.Join, hello), timeout.Token).ConfigureAwait(false);
            var reply = await peer.ReceiveAsync(timeout.Token).ConfigureAwait(false);
            lock (Gate)
            {
                ct.ThrowIfCancellationRequested();
                if (reply is [(byte)Packet.End, var reason])
                {
                    End((EndReason)reason);
                    throw new InvalidOperationException(Describe((EndReason)reason));
                }
                if (!ApplyRoster(reply)) throw Invalid();
                _link = new(peer);
                if (!resume) _link.Send([(byte)Packet.Accept]);
                if (resume && !View.Running && View.Local.Ready != (_approved != null))
                    _link.Send(Encode(Packet.Ready, new ReadyChange(View.Revision, _approved != null)));
                if (resume) Inputs.Resend(_link.Send);
            }
            return peer;
        }
        catch
        {
            await peer.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private bool ApplyRoster(byte[] packet)
    {
        var view = Decode<RoomView>(packet, Packet.Roster);
        Validate(view);
        if (view.Local.Name != Name ||
            Started.IsCompletedSuccessfully && (!view.Running || view.LocalSlot != _localSlot || view.Delay != _frozenDelay))
            throw Invalid();
        if (_approved is { } approved && !SameRoster(approved, view)) _approved = null;
        // local consent is for these players in these slots, even across a reconnect.
        if (view.Running && _approved == null)
        {
            End(EndReason.LostPlayer);
            return false;
        }
        _localSlot = view.LocalSlot;
        _frozenDelay = view.Delay;
        Publish(view);
        return true;
    }

    private static bool SameRoster(RoomView a, RoomView b) => a.Revision == b.Revision &&
        a.LocalSlot == b.LocalSlot && a.Members.Length == b.Members.Length &&
        a.Members.All(player => b.Members.Any(m => m.Slot == player.Slot && m.Name == player.Name));

    public bool SetReady(bool ready, int revision)
    {
        lock (Gate)
        {
            if (Ended.IsCompleted || Started.IsCompleted || View.Revision != revision ||
                ready && (_link == null || View.Reconnecting)) return false;
            if (ready == (_approved != null)) return true;
            _approved = ready ? View : null;
            _link?.Send(Encode(Packet.Ready, new ReadyChange(revision, ready)));
            Notify();
            return true;
        }
    }

    public bool UpdateInvite(string invite)
    {
        lock (Gate)
        {
            if (_link != null || Ended.IsCompleted || DirectInvite.Parse(invite) is not { } replacement ||
                !replacement.SameRoom(DirectInvite.Parse(_invite)!)) return false;
            _invite = invite;
            _retryNow = true;
            if (_attempt != null) _ = _attempt.CancelAsync();
            return true;
        }
    }

    private async Task StayConnectedAsync()
    {
        try
        {
            bool first = true;
            while (true)
            {
                await using (var peer = await ConnectWithRetryAsync(first).ConfigureAwait(false))
                    await _link!.RunAsync(Handle).ConfigureAwait(false);
                first = false;
                lock (Gate)
                {
                    _link = null;
                    if (Ended.IsCompleted) return;
                    var view = View;
                    Publish(view with
                    {
                        Members = view.Members.Select(m => m.Slot == _localSlot ? m with { Connected = false } : m).ToArray()
                    });
                }
            }
        }
        catch (OperationCanceledException) { End(EndReason.Timeout); }
        catch (Exception ex) when (ex is InvalidDataException or IOException or InvalidOperationException or
            ObjectDisposedException)
        {
            End(EndReason.Invalid);
        }
    }

    // a dropped connection can happen before either side sees the first roster.
    // keep the same ticket until admission is confirmed or JoinAsync times out.
    private async Task<DirectPeer> ConnectWithRetryAsync(bool first)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        if (!first && _verify != null)
        {
            GameFingerprint current;
            try { current = await _verify(deadline.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                End(EndReason.Files);
                throw Invalid();
            }
            if (Check(current, Game) is { } reason)
            {
                End(reason);
                throw Invalid();
            }
        }
        var started = Environment.TickCount64;
        for (int attempt = first ? 0 : 1; ; attempt++)
        {
            deadline.Token.ThrowIfCancellationRequested();
            using var retry = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            int delay;
            lock (Gate)
            {
                _attempt = retry;
                // rejoin promptly after a brief outage, staggering guests after a host-wide drop.
                var quick = !first && Environment.TickCount64 - started < 4000;
                delay = _retryNow ? 0 : quick ? Math.Min(320, attempt * 160) + Random.Shared.Next(80)
                    : Math.Min(1200, attempt * 200);
                _retryNow = false;
            }
            try
            {
                await Task.Delay(delay, retry.Token).ConfigureAwait(false);
                return await ConnectAsync(_admitted.Task.IsCompletedSuccessfully, retry.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
            finally { lock (Gate) _attempt = null; }
        }
    }

    private void Handle(byte[] packet)
    {
        lock (Gate)
        {
            if (Ended.IsCompleted) return;
            switch ((Packet)packet[0])
            {
                case Packet.Accept when packet.Length == 1 && !_admitted.Task.IsCompleted:
                    _admitted.TrySetResult();
                    break;
                case Packet.Roster:
                    ApplyRoster(packet);
                    break;
                case Packet.Endpoint:
                    var update = Decode<string>(packet, Packet.Endpoint);
                    var original = DirectInvite.Parse(_invite)!;
                    if (DirectInvite.Parse(update) is not { } renewed || !renewed.SameRoom(original)) throw Invalid();
                    // a port renewal on the same host is safe to follow. a different
                    // address needs a fresh invitation accepted by the user.
                    if (original.Endpoint.Address.Equals(renewed.Endpoint.Address)) _invite = update;
                    break;
                case Packet.Ping:
                    _link!.Send(Numbered(Packet.Pong, Index(packet, Packet.Ping)));
                    break;
                case Packet.Frame when Started.IsCompletedSuccessfully:
                    Inputs.Confirm(packet, _localSlot);
                    break;
                case Packet.End when packet.Length == 2:
                    End((EndReason)packet[1]);
                    break;
                default:
                    throw Invalid();
            }
        }
    }

    internal void InterruptConnection()
    {
        lock (Gate) _link?.Abort();
    }

    private protected override void SendInput(byte[] packet) => _link?.Send(packet);

    private protected override void Disconnect(EndReason reason) =>
        _link?.Finish([(byte)Packet.Leave, (byte)reason]);

    private protected override Task ShutdownAsync() => _loop;
}
