using System.Diagnostics;
using static WiiWizard.Core.Netplay.RoomProtocol;

namespace WiiWizard.Core.Netplay;

internal sealed class LinkLatency
{
    private readonly Queue<int> _recent = new();
    private long _ping;
    private int _jitter;
    public int? Last { get; private set; }
    // a single spike shouldn't change the delay of the entire room.
    public int? Estimate => _recent.Count >= 2 ? _recent.OrderDescending().ElementAt(1) : null;
    public bool Settled => _recent.Count == 5;
    public int Startup => Settled ? Estimate!.Value : (Last ?? 50) + _jitter * 2;

    // repeat the outstanding timestamp while a connection is stalled. the
    // replies queued during one outage count as one observation.
    public long Ping()
    {
        if (_ping == 0) _ping = Stopwatch.GetTimestamp();
        return _ping;
    }

    public bool Pong(long sent)
    {
        if (sent == 0 || sent != _ping) return false;
        _ping = 0;
        Observe((int)Math.Clamp(Stopwatch.GetElapsedTime(sent).TotalMilliseconds, 0, 60000));
        return true;
    }

    public void Observe(int milliseconds)
    {
        _jitter = (_jitter * 3 + Math.Abs(milliseconds - (Last ?? milliseconds))) / 4;
        Last = milliseconds;
        if (_recent.Count == 5) _recent.Dequeue();
        _recent.Enqueue(milliseconds);
    }

    // two half-trips via the host, plus a small jitter reserve
    public static int Frames(int milliseconds) => Math.Clamp((milliseconds * 60 + 999) / 1000 + 1, 1, MaxDelay);
}

// All timeline operations run under the room lock. Only complete frames leave the host.
internal sealed class HostTimeline(IEnumerable<int> players, int delay)
{
    internal const int Window = 2 * MaxDelay + 4;
    private readonly int _players = players.Aggregate(0, (mask, slot) => mask | 1 << (slot - 1));
    private readonly long[] _next = new long[4];
    private readonly Round?[] _rounds = new Round[Window];
    private int _differences;
    private int _targetDelay = delay;
    private int _delay = delay;
    private long _lastAdjustment;

    private sealed class Round(long index)
    {
        public readonly byte[] PacketData = Numbered(Packet.Frame, index, FrameSize);
        public readonly byte[] Checks = new byte[16];
        public int Received;
        public bool Different;
    }

    public long Committed { get; private set; }

    public bool CanResume(long received) => received >= Math.Max(0, Committed - Window) && received <= Committed &&
        (received == Committed || HasFrame(received));

    private bool HasFrame(long index) => _rounds[index % Window] is { } round &&
        Index(round.PacketData, Packet.Frame, FrameSize) == index;

    public void UpdateLatency(IEnumerable<LinkLatency> links)
    {
        bool complete = true;
        int frames = 1;
        foreach (var link in links)
        {
            if (link.Estimate is { } ms) frames = Math.Max(frames, LinkLatency.Frames(ms));
            if (!link.Settled) complete = false;
        }
        // one reconnecting player shouldn't prevent the other links from growing the buffer.
        if (!complete)
        {
            _targetDelay = Math.Max(_delay, _targetDelay);
            if (frames < _targetDelay) return;
        }
        // grow on sustained pressure, but leave a frame of hysteresis when shrinking.
        if (frames > _targetDelay || frames <= _targetDelay - 2) _targetDelay = frames;
    }

    private void AdjustDelay(long index, byte[] frame)
    {
        // the decision travels with the confirmed input, including replays after reconnect.
        // hold one sample to grow the buffer. only coalesce byte-identical samples to shrink it.
        long since = index - _lastAdjustment;
        if (_delay < _targetDelay && since >= (_targetDelay - _delay >= 3 ? 6 : 12))
        {
            _delay++;
            _lastAdjustment = index;
        }
        else if (_delay > _targetDelay && since >= 45 && HasFrame(index - 1) &&
                 _rounds[(index - 1) % Window]!.PacketData.AsSpan(Prefix, InputsSize)
                     .SequenceEqual(frame.AsSpan(Prefix, InputsSize)))
        {
            _delay--;
            _lastAdjustment = index;
        }
        frame[^1] = (byte)_delay;
    }

    public void Replay(long received, Action<byte[]> send)
    {
        if (!CanResume(received)) throw Invalid();
        for (long i = received; i < Committed; i++) send(_rounds[i % Window]!.PacketData);
    }

    public EndReason? Submit(int slot, byte[] packet, Action<byte[]> confirm)
    {
        var index = Index(packet, Packet.Input, SampleSize);
        int player = slot - 1, bit = 1 << player;
        if ((uint)player >= 4 || (_players & bit) == 0 || index > _next[player] ||
            index >= Committed + Window || index < Math.Max(0, Committed - Window))
            throw Invalid();

        var sample = packet.AsSpan(Prefix + 16);
        int offset = Prefix + player * InputSize;
        if (index < _next[player])
        {
            // a reconnected peer can resend a packet whose confirmation was lost
            if (!HasFrame(index) || !sample.SequenceEqual(_rounds[index % Window]!.PacketData.AsSpan(offset, InputSize)))
                throw Invalid();
            return null;
        }
        var round = HasFrame(index) ? _rounds[index % Window]! : _rounds[index % Window] = new Round(index);
        var checks = packet.AsSpan(Prefix, 16);
        if (round.Received == 0) checks.CopyTo(round.Checks);
        else if (!checks[..8].SequenceEqual(round.Checks.AsSpan(0, 8))) return EndReason.InputMismatch;
        else if (!checks[8..].SequenceEqual(round.Checks.AsSpan(8))) round.Different = true;
        sample.CopyTo(round.PacketData.AsSpan(offset));
        round.Received |= bit;
        _next[player]++;
        if (round.Received != _players) return null;
        if (Committed != index) throw Invalid();
        if (index % 60 == 0)
        {
            _differences = round.Different ? _differences + 1 : 0;
            if (_differences >= 3) return EndReason.OutOfSync;
        }
        AdjustDelay(index, round.PacketData);
        Committed++;
        confirm(round.PacketData);
        return null;
    }
}

internal sealed class LocalTimeline
{
    private readonly Dictionary<long, byte[]> _pending = [];
    private readonly Queue<byte[]> _ready = new();
    private TaskCompletionSource<byte[]>? _waiting;
    private byte[]? _previous;
    private int _delay;
    private long _submitted;
    private long _lastConfirmation;
    public long Received { get; private set; }
    public bool Waiting => Received != 0 && Stopwatch.GetElapsedTime(_lastConfirmation).TotalSeconds >= 1;

    public Task<byte[]> Advance(ReadOnlySpan<byte> sample, int delay, Action<byte[]> send)
    {
        if (sample.Length != SampleSize || delay is < 1 or > MaxDelay || _waiting != null ||
            _pending.Count >= HostTimeline.Window)
            throw Invalid();
        long tick = _submitted++;
        if (tick == 0) _delay = delay;
        var packet = Numbered(Packet.Input, tick, SampleSize);
        sample.CopyTo(packet.AsSpan(Prefix));
        _pending.Add(tick, packet);
        send(packet);
        if (_ready.TryDequeue(out var result)) return Task.FromResult(result);
        _waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        return _waiting.Task;
    }

    public void Confirm(byte[] packet, int localSlot)
    {
        long index = Index(packet, Packet.Frame, FrameSize);
        if (index != Received || !_pending.TryGetValue(index, out var item) || localSlot is < 1 or > 4)
            throw Invalid();
        var inputs = packet.AsSpan(Prefix, InputsSize);
        int delay = packet[^1];
        if (!inputs.Slice((localSlot - 1) * InputSize, InputSize).SequenceEqual(item.AsSpan(Prefix + 16)) ||
            delay is < 1 or > MaxDelay || Math.Abs(delay - _delay) > 1 || index == 0 && delay != _delay ||
            delay < _delay && !inputs.SequenceEqual(_previous)) throw Invalid();
        // frame zero waits for everyone's controller type and fills the initial buffer.
        int copies = index == 0 ? delay + 1 : 1 + delay - _delay;
        _delay = delay;
        _pending.Remove(index);
        _lastConfirmation = Stopwatch.GetTimestamp();
        Received++;
        _previous = inputs.ToArray();
        for (int i = 0; i < copies; i++)
        {
            if (_waiting == null) _ready.Enqueue(_previous);
            else
            {
                _waiting.SetResult(_previous);
                _waiting = null;
            }
        }
    }

    public void Resend(Action<byte[]> send)
    {
        for (long i = Received; i < _submitted; i++) send(_pending[i]);
    }
}
