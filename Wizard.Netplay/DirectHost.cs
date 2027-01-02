using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Channels;

namespace WiiWizard.Core.Netplay;

public sealed class DirectHost : IAsyncDisposable
{
    private const int WorkerCount = 8;
    private readonly TcpListener _listener;
    private readonly X509Certificate2 _certificate;
    private readonly byte[] _fingerprint;
    private readonly byte[] _capability = RandomNumberGenerator.GetBytes(DirectInvite.CapabilitySize);
    private readonly CancellationTokenSource _stop = new();
    private readonly Channel<DirectPeer> _ready = Channel.CreateBounded<DirectPeer>(WorkerCount);
    private readonly SemaphoreSlim _slots = new(WorkerCount, WorkerCount);
    private readonly Task[] _workers = new Task[WorkerCount];
    private readonly Lock _gate = new();
    private Task? _shutdown;

    public int Port { get; }

    private DirectHost(int port)
    {
        _listener = TcpListener.Create(port);
        try
        {
            _listener.Start(backlog: 16);
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _certificate = CreateIdentity();
            _fingerprint = _certificate.GetCertHash(HashAlgorithmName.SHA256);
            var options = new SslServerAuthenticationOptions
            {
                ServerCertificateContext = SslStreamCertificateContext.Create(_certificate, null, offline: true),
                EnabledSslProtocols = DirectPeer.Protocols,
                AllowRenegotiation = false,
                AllowTlsResume = false
            };
            for (var i = 0; i < _workers.Length; i++)
                _workers[i] = AcceptLoopAsync(options, _stop.Token);
        }
        catch
        {
            _certificate?.Dispose();
            _listener.Dispose();
            _stop.Dispose();
            throw;
        }
    }

    public static DirectHost Listen(int port = 0) => new(port);

    public string Invite(IPEndPoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_shutdown != null, this);
            if (endpoint.AddressFamily == AddressFamily.InterNetworkV6 &&
                _listener.Server.AddressFamily != AddressFamily.InterNetworkV6)
                throw new NotSupportedException("IPv6 is unavailable on this listener.");
            return DirectInvite.Encode(endpoint, _fingerprint, _capability);
        }
    }

    public async IAsyncEnumerable<DirectPeer> AcceptAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        while (await _ready.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            if (!_ready.Reader.TryRead(out var peer)) continue;
            _slots.Release();
            yield return peer;
        }
    }

    private async Task AcceptLoopAsync(SslServerAuthenticationOptions options, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Socket socket;
            try
            {
                socket = await _listener.AcceptSocketAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (DirectPeer.IsTransportError(ex) || ct.IsCancellationRequested)
            {
                if (ct.IsCancellationRequested) return;
                await Task.Delay(100).ConfigureAwait(false);
                continue;
            }

            // reserve queue space before acknowledging a join
            if (!_slots.Wait(0))
            {
                socket.Dispose();
                continue;
            }
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(DirectPeer.HandshakeTimeout);
                var peer = await DirectPeer.AuthenticateAsync(socket, options, _capability, timeout.Token)
                    .ConfigureAwait(false);
                if (_ready.Writer.TryWrite(peer)) continue;
                await peer.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                socket.Dispose();
                if (!ct.IsCancellationRequested && !DirectPeer.IsTransportError(ex)) throw;
            }
            _slots.Release();
        }
    }

    private static X509Certificate2 CreateIdentity()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=wiiwizard.invalid", key, HashAlgorithmName.SHA256);
        var now = DateTimeOffset.UtcNow;
        var certificate = request.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(1));
        if (!OperatingSystem.IsWindows()) return certificate;

        // schannel needs a named key. default import deletes it with the certificate.
        using (certificate)
        {
            var pfx = certificate.Export(X509ContentType.Pkcs12);
            try { return X509CertificateLoader.LoadPkcs12(pfx, (string?)null); }
            finally { CryptographicOperations.ZeroMemory(pfx); }
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate) return new ValueTask(_shutdown ??= StopAsync());
    }

    private async Task StopAsync()
    {
        _stop.Cancel();
        _listener.Dispose();
        _ready.Writer.TryComplete();
        try
        {
            await Task.WhenAll(_workers).ConfigureAwait(false);
        }
        finally
        {
            while (_ready.Reader.TryRead(out var peer)) await peer.DisposeAsync().ConfigureAwait(false);
            _certificate.Dispose();
            CryptographicOperations.ZeroMemory(_capability);
            _stop.Dispose();
        }
    }
}
