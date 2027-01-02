using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace WiiWizard.Core.Netplay;

public sealed class UnconfirmedGameExitException(string message, Exception? innerException = null)
    : IOException(message, innerException);

// A private, one-use link to the game. The remote connection never speaks
// this protocol and the game never receives the room's invitation.
public sealed class RuntimeBridge : IAsyncDisposable
{
    public const string SessionVariable = "WIICOMPILED_NETPLAY_V1";
    public const string NandVariable = "WIICOMPILED_NETPLAY_NAND";
    public const string ModVariable = "WIICOMPILED_NETPLAY_MOD";
    public const string ModHashVariable = "WIICOMPILED_NETPLAY_MOD_SHA256";

    public const string StopCategory = "netplay stopped";
    private static readonly TimeSpan ExitGrace = TimeSpan.FromSeconds(3);

    public Task LaunchAsync(Func<IReadOnlyDictionary<string, string>, CancellationToken, Task> launch) =>
        LaunchAsync(async (variables, forceStop) =>
        {
            await launch(variables, forceStop).ConfigureAwait(false);
            return true;
        });

    public async Task<T> LaunchAsync<T>(Func<IReadOnlyDictionary<string, string>, CancellationToken, Task<T>> launch)
    {
        // give the bridge time to reply to the next input exchange before stopping the process.
        using var forceStop = new CancellationTokenSource();
        using var ending = _room.Lifetime.Register(() => forceStop.CancelAfter(ExitGrace));
        var storage = Directory.CreateTempSubdirectory("Wizard-session-");
        var keepStorage = false;
        try
        {
            var result = await launch(LaunchEnvironment(storage.FullName), forceStop.Token).ConfigureAwait(false);
            GameExited();
            return result;
        }
        catch (UnconfirmedGameExitException)
        {
            keepStorage = true;
            Trace.TraceWarning("Keeping temporary netplay storage because game exit was not confirmed.");
            throw;
        }
        finally
        {
            try
            {
                if (!keepStorage) storage.Delete(recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning("Could not remove temporary netplay storage.");
            }
        }
    }

    internal Dictionary<string, string> LaunchEnvironment(string storage)
    {
        _room.Lifetime.ThrowIfCancellationRequested();
        var verified = _room.LaunchGame ?? throw new InvalidOperationException("Check the game before starting netplay.");
        var nand = Directory.CreateDirectory(Path.Combine(storage, "nand"));
        var variables = new Dictionary<string, string>
        {
            [SessionVariable] = Endpoint,
            [NandVariable] = nand.FullName
        };
        if (verified.Manifest is { } manifest)
        {
            var path = Path.Combine(storage, "pack.json");
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            file.Write(manifest);
            variables[ModVariable] = path;
            variables[ModHashVariable] = Convert.ToHexStringLower(SHA256.HashData(manifest));
        }
        return variables;
    }

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    // a room ending cancels the input exchange. keep local i/o alive to finish the reply.
    private readonly CancellationTokenSource _stop = new();
    private readonly NetplaySession _room;
    private readonly Func<bool>? _inputConnected;
    private readonly Task _loop;
    private readonly int _port;
    private volatile bool _attached;
    public string Endpoint => $"{_port}:{Convert.ToHexString(_key)}";

    public RuntimeBridge(NetplaySession room, Func<bool>? inputConnected = null)
    {
        if (!room.Started.IsCompletedSuccessfully || room.Ended.IsCompleted)
            throw new InvalidOperationException("The room is not playing.");
        _room = room;
        _inputConnected = inputConnected;
        _listener.Start(backlog: 4);
        _port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _loop = RunAsync(_stop.Token);
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct);
            startup.CancelAfter(TimeSpan.FromSeconds(90));
            while (!startup.IsCancellationRequested)
            {
                using var client = await _listener.AcceptTcpClientAsync(startup.Token).ConfigureAwait(false);
                client.NoDelay = true;
                var stream = client.GetStream();
                if (!await AuthenticateAsync(stream, startup.Token).ConfigureAwait(false)) continue;
                _listener.Stop();
                CheckInput();
                _attached = !_room.Ended.IsCompleted;
                var slot = _attached ? (byte)(_room.View.LocalSlot - 1) : byte.MaxValue;
                await stream.WriteAsync(new byte[] { (byte)'W', (byte)'W', (byte)'N', (byte)'1', slot }, ct)
                    .ConfigureAwait(false);
                if (!_attached) return;
                await PlayAsync(stream, ct).ConfigureAwait(false);
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or
            InvalidDataException or ObjectDisposedException) { }
        finally
        {
            _listener.Stop();
            if (!ct.IsCancellationRequested) GameExited();
        }
    }

    public void GameExited() => _room.GameClosed(_attached);

    private void CheckInput()
    {
        if (!_room.Ended.IsCompleted && _inputConnected?.Invoke() == false) _room.LaunchFailed();
    }

    private async Task<bool> AuthenticateAsync(NetworkStream stream, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(1));
        var hello = new byte[36];
        try
        {
            await stream.ReadExactlyAsync(hello, limit.Token).ConfigureAwait(false);
            return hello.AsSpan(0, 4).SequenceEqual("WWN1"u8) &&
                CryptographicOperations.FixedTimeEquals(hello.AsSpan(4), _key);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException) { return false; }
        finally { CryptographicOperations.ZeroMemory(hello); }
    }

    private async Task PlayAsync(NetworkStream stream, CancellationToken ct)
    {
        var request = new byte[8 + RoomProtocol.SampleSize];
        var response = new byte[8 + RoomProtocol.InputsSize];
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(120));
        await stream.ReadExactlyAsync(request, limit.Token).ConfigureAwait(false);
        // the runtime opens SDL after authentication and pins its selection before frame zero.
        CheckInput();
        for (long tick = 0; ; tick++)
        {
            if (BinaryPrimitives.ReadInt64BigEndian(request) != tick) throw RoomProtocol.Invalid();
            Task<int>? next = null;
            byte[] inputs;
            try
            {
                var exchange = _room.ExchangeAsync(request.AsSpan(8), limit.Token);
                // the runtime waits for this frame before sending the next one.
                // watch for EOF even while a remote player's connection is down.
                next = stream.ReadAsync(request.AsMemory(), limit.Token).AsTask();
                if (!exchange.IsCompleted && await Task.WhenAny(exchange, next).ConfigureAwait(false) == next)
                {
                    await next.ConfigureAwait(false);
                    throw RoomProtocol.Invalid();
                }
                inputs = await exchange.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_room.Ended.IsCompleted && !limit.IsCancellationRequested)
            {
                // reply to a complete request, never interrupt a write or send a partial frame.
                BinaryPrimitives.WriteInt64BigEndian(response, -1);
                response.AsSpan(8).Clear();
                await stream.WriteAsync(response, limit.Token).ConfigureAwait(false);
                if (next != null)
                {
                    limit.CancelAfter(TimeSpan.FromSeconds(1));
                    await next.ConfigureAwait(false);
                }
                return;
            }
            BinaryPrimitives.WriteInt64BigEndian(response, tick);
            inputs.CopyTo(response, 8);
            await stream.WriteAsync(response, limit.Token).ConfigureAwait(false);
            limit.CancelAfter(TimeSpan.FromSeconds(60));
            int count = await next.ConfigureAwait(false);
            if (count == 0) return;
            await stream.ReadExactlyAsync(request.AsMemory(count), limit.Token).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        await _loop.ConfigureAwait(false);
        CryptographicOperations.ZeroMemory(_key);
        _stop.Dispose();
    }
}
