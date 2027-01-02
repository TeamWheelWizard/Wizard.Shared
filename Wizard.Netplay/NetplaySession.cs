using static WiiWizard.Core.Netplay.RoomProtocol;

namespace WiiWizard.Core.Netplay;

public abstract class NetplaySession : IAsyncDisposable
{
    private readonly TaskCompletionSource<string> _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _shutdown;
    private RoomView? _view;
    private int _notification;
    private protected readonly Lock Gate = new();
    private protected readonly LocalTimeline Inputs = new();
    private protected readonly string Name;
    private protected readonly GameFingerprint Game;
    private protected CancellationToken Stop { get; }
    public Task<string> Ended => _ended.Task;
    public bool EndedByLocalGame { get; private set; }
    public Task Started => _started.Task;
    public long ConfirmedFrames { get { lock (Gate) return Inputs.Received; } }
    public bool WaitingForInput { get { lock (Gate) return Inputs.Waiting; } }
    public CancellationToken Lifetime => Stop;

    internal VerifiedGame? LaunchGame { get; private set; }

    public void CheckLaunch(VerifiedGame verified)
    {
        Stop.ThrowIfCancellationRequested();
        if (!Started.IsCompletedSuccessfully) throw new InvalidOperationException("The room has not started yet.");
        LaunchGame = null;
        if (Check(verified.Fingerprint, Game) is { } error) throw new InvalidOperationException(Describe(error));
        LaunchGame = verified;
    }
    public event Action? Changed;

    private protected NetplaySession(GameFingerprint game, string name)
    {
        if (!ValidName(name)) throw new ArgumentException("Choose a nickname of up to 24 visible characters.");
        Game = game;
        Name = name;
        Stop = _stop.Token;
    }

    public RoomView View
    {
        get
        {
            lock (Gate)
            {
                var current = _view ?? throw new InvalidOperationException("The room is still connecting.");
                return current with { Members = (RoomMember[])current.Members.Clone() };
            }
        }
    }

    private protected void Publish(RoomView view)
    {
        _view = view;
        if (view.Running) _started.TrySetResult();
        Notify();
    }

    private protected void Notify()
    {
        if (Interlocked.Exchange(ref _notification, 1) != 0) return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            Interlocked.Exchange(ref _notification, 0);
            Changed?.Invoke();
        });
    }

    // one call per guest retrace, issued by the local runtime bridge
    internal Task<byte[]> ExchangeAsync(ReadOnlySpan<byte> sample, CancellationToken ct)
    {
        lock (Gate)
        {
            Stop.ThrowIfCancellationRequested();
            ct.ThrowIfCancellationRequested();
            if (_view is not { Running: true }) throw new InvalidOperationException("Waiting for the host to start.");
            return Inputs.Advance(sample, _view.Delay, SendInput).WaitAsync(Stop).WaitAsync(ct);
        }
    }

    private protected abstract void SendInput(byte[] packet);
    private protected abstract void Disconnect(EndReason reason);
    private protected abstract Task ShutdownAsync();

    private protected void End(EndReason reason, bool localGame = false)
    {
        lock (Gate)
        {
            if (Ended.IsCompleted) return;
            EndedByLocalGame = localGame;
            _ended.SetResult(Describe(reason));
            Disconnect(reason);
            _stop.Cancel();
            _started.TrySetCanceled(Stop);
            Notify();
        }
    }

    public void LaunchFailed() => End(EndReason.LaunchFailed);
    internal void GameClosed(bool attached) => End(attached ? EndReason.LostPlayer : EndReason.LaunchFailed, localGame: true);

    public ValueTask DisposeAsync()
    {
        lock (Gate)
        {
            End(EndReason.Closed);
            return new(_shutdown ??= FinishAsync());
        }
    }

    private async Task FinishAsync()
    {
        try { await ShutdownAsync().ConfigureAwait(false); }
        finally { _stop.Dispose(); }
    }
}
