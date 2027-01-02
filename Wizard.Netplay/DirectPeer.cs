using System.Buffers;
using System.Buffers.Binary;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace WiiWizard.Core.Netplay;

public sealed class DirectPeer : IAsyncDisposable
{
    public const int MaxPacketSize = 64 * 1024;
    internal const SslProtocols Protocols = SslProtocols.Tls12 | SslProtocols.Tls13;
    internal static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(6);

    private readonly SslStream _stream;
    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly byte[] _header = new byte[sizeof(int)];
    private int _reading;

    private DirectPeer(Socket socket)
    {
        socket.NoDelay = true;
        _stream = new SslStream(new NetworkStream(socket, ownsSocket: true));
    }

    public static bool IsValidInvite(string? invite) => DirectInvite.Parse(invite) != null;

    public static async Task<DirectPeer> ConnectAsync(string invite, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var parsed = DirectInvite.Parse(invite) ?? throw new FormatException("Invalid direct invite.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(HandshakeTimeout);
        var token = timeout.Token;
        Socket? socket = null;
        DirectPeer? peer = null;
        try
        {
            socket = new Socket(parsed.Endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(parsed.Endpoint, token).ConfigureAwait(false);
            peer = new DirectPeer(socket);
            var options = new SslClientAuthenticationOptions
            {
                TargetHost = "wiiwizard.invalid",
                EnabledSslProtocols = Protocols,
                AllowRenegotiation = false,
                AllowTlsResume = false,
                CertificateChainPolicy = new X509ChainPolicy
                {
                    DisableCertificateDownloads = true,
                    RevocationMode = X509RevocationMode.NoCheck
                },
                RemoteCertificateValidationCallback = (_, cert, _, _) =>
                    cert != null && parsed.Matches(cert.GetCertHash(HashAlgorithmName.SHA256))
            };
            await peer._stream.AuthenticateAsClientAsync(options, token).ConfigureAwait(false);
            await peer._stream.WriteAsync(parsed.Capability, token).ConfigureAwait(false);
            var ack = new byte[1];
            await peer._stream.ReadExactlyAsync(ack, token).ConfigureAwait(false);
            if (ack[0] != 1) throw new AuthenticationException();
            return peer;
        }
        catch (Exception ex)
        {
            peer?._stream.Dispose();
            socket?.Dispose();
            ct.ThrowIfCancellationRequested();
            if (!IsTransportError(ex)) throw;
            throw new IOException("Could not establish a direct connection.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(parsed.Capability);
        }
    }

    internal static async Task<DirectPeer> AuthenticateAsync(Socket socket, SslServerAuthenticationOptions options,
        byte[] capability, CancellationToken ct)
    {
        var peer = new DirectPeer(socket);
        var supplied = new byte[DirectInvite.CapabilitySize];
        try
        {
            await peer._stream.AuthenticateAsServerAsync(options, ct).ConfigureAwait(false);
            await peer._stream.ReadExactlyAsync(supplied, ct).ConfigureAwait(false);
            if (!CryptographicOperations.FixedTimeEquals(supplied, capability)) throw new AuthenticationException();
            await peer._stream.WriteAsync(new byte[] { 1 }, ct).ConfigureAwait(false);
            return peer;
        }
        catch
        {
            peer._stream.Dispose();
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(supplied);
        }
    }

    public async ValueTask SendAsync(ReadOnlyMemory<byte> packet, CancellationToken ct = default)
    {
        if (packet.Length is 0 or > MaxPacketSize) throw new ArgumentOutOfRangeException(nameof(packet));
        await _writer.WaitAsync(ct).ConfigureAwait(false);
        var frame = ArrayPool<byte>.Shared.Rent(sizeof(int) + packet.Length);
        try
        {
            BinaryPrimitives.WriteInt32BigEndian(frame, packet.Length);
            packet.CopyTo(frame.AsMemory(sizeof(int)));
            await _stream.WriteAsync(frame.AsMemory(0, sizeof(int) + packet.Length), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsTransportError(ex))
        {
            throw Disconnect(ct);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(frame, clearArray: true);
            _writer.Release();
        }
    }

    public async ValueTask<byte[]> ReceiveAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _reading, 1) != 0)
            throw new InvalidOperationException("A direct receive is already pending.");
        try
        {
            await _stream.ReadExactlyAsync(_header, ct).ConfigureAwait(false);
            var length = BinaryPrimitives.ReadInt32BigEndian(_header);
            if (length is <= 0 or > MaxPacketSize) throw new IOException("Invalid packet size.");
            var packet = new byte[length];
            await _stream.ReadExactlyAsync(packet, ct).ConfigureAwait(false);
            return packet;
        }
        catch (Exception ex) when (IsTransportError(ex))
        {
            throw Disconnect(ct);
        }
        finally
        {
            Volatile.Write(ref _reading, 0);
        }
    }

    // partial frames cannot be resumed after a cancelled read or write
    private IOException Disconnect(CancellationToken ct)
    {
        _stream.Dispose();
        ct.ThrowIfCancellationRequested();
        return new IOException("Direct connection closed.");
    }

    internal static bool IsTransportError(Exception ex) => ex is IOException or System.ComponentModel.Win32Exception
        or AuthenticationException or CryptographicException or OperationCanceledException or ObjectDisposedException;

    public ValueTask DisposeAsync()
    {
        _stream.Dispose();
        return ValueTask.CompletedTask;
    }
}
