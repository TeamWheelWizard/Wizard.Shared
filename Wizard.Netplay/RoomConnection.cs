using System.Threading.Channels;

namespace WiiWizard.Core.Netplay;

// A stalled socket must never block the other players or grow an unbounded queue.
internal sealed class RoomConnection(DirectPeer peer)
{
    private readonly Channel<byte[]> _out = Channel.CreateBounded<byte[]>(64);
    private readonly CancellationTokenSource _abort = new();
    private const int TimeoutMs = 5500;

    public void Send(byte[] packet)
    {
        if (!_out.Writer.TryWrite(packet)) Abort();
    }

    public void Finish(byte[] packet)
    {
        Send(packet);
        if (!_out.Writer.TryComplete()) return;
        // allow a brief network interruption during launch or shutdown, even
        // when a queued write has to finish before the terminal packet.
        try { _abort.CancelAfter(3000); }
        catch (ObjectDisposedException) { }
    }

    public void Abort()
    {
        try { _abort.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public async Task RunAsync(Action<byte[]> receive)
    {
        var reader = ReadAsync(receive, _abort.Token);
        var writer = WriteAsync(_abort.Token);
        var first = await Task.WhenAny(reader, writer).ConfigureAwait(false);
        _out.Writer.TryComplete();
        // cancelling a pending TLS read closes its socket. after a clean final
        // write, let the other side read Leave/End and close its end first.
        if (first == reader || !writer.IsCompletedSuccessfully)
            await _abort.CancelAsync().ConfigureAwait(false);
        try { await Task.WhenAll(reader, writer).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
        finally { _abort.Dispose(); }
    }

    private async Task ReadAsync(Action<byte[]> receive, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        while (!ct.IsCancellationRequested)
        {
            limit.CancelAfter(TimeoutMs);
            var packet = await peer.ReceiveAsync(limit.Token).ConfigureAwait(false);
            receive(packet);
            if (packet[0] is (byte)Packet.End or (byte)Packet.Leave) return;
        }
    }

    private async Task WriteAsync(CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await foreach (var packet in _out.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            limit.CancelAfter(TimeoutMs);
            await peer.SendAsync(packet, limit.Token).ConfigureAwait(false);
            limit.CancelAfter(Timeout.Infinite);
        }
    }
}
