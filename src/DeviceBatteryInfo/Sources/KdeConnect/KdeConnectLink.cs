using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace DeviceBatteryInfo.Sources.KdeConnect;

internal sealed class KdeConnectLink : IAsyncDisposable
{
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);

    private readonly TcpClient _tcp;
    private readonly SslStream _ssl;
    private readonly StreamReader _reader;
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    private KdeConnectLink(TcpClient tcp, SslStream ssl, X509Certificate2 peerCertificate)
    {
        _tcp = tcp;
        _ssl = ssl;
        _reader = new StreamReader(ssl, new UTF8Encoding(false), false, 4096, leaveOpen: true);
        PeerCertificate = peerCertificate;
    }

    public KdeConnectPeer Peer { get; private set; } = new("", "", "");

    public X509Certificate2 PeerCertificate { get; }

    // The side that dials is the TLS server in KDE Connect, so this only ever needs outbound traffic.
    public static async Task<KdeConnectLink> ConnectAsync(
        KdeConnectEndpoint endpoint,
        KdeConnectIdentity identity,
        string? expectedDeviceId,
        byte[]? pinnedCertificate,
        CancellationToken cancellationToken
    )
    {
        using var handshake = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        handshake.CancelAfter(HandshakeTimeout);
        var token = handshake.Token;

        var tcp = new TcpClient { NoDelay = true };
        SslStream? ssl = null;
        try
        {
            await tcp.ConnectAsync(endpoint.Host, endpoint.Port, token).ConfigureAwait(false);
            EnableKeepAlive(tcp.Client);

            var raw = tcp.GetStream();
            await raw.WriteAsync(
                    Encoding.UTF8.GetBytes(KdeConnectProtocol.Identity(identity.DeviceId, expectedDeviceId)),
                    token
                )
                .ConfigureAwait(false);

            ssl = new SslStream(raw, leaveInnerStreamOpen: false);
            await ssl.AuthenticateAsServerAsync(
                    new SslServerAuthenticationOptions
                    {
                        ServerCertificate = identity.Certificate,
                        ClientCertificateRequired = true,
                        CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                        RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                            certificate is not null
                            && (pinnedCertificate is null || certificate.GetRawCertData().AsSpan().SequenceEqual(pinnedCertificate)),
                    },
                    token
                )
                .ConfigureAwait(false);

            var peerCertificate = X509CertificateLoader.LoadCertificate(ssl.RemoteCertificate!.GetRawCertData());
            await ssl.WriteAsync(Encoding.UTF8.GetBytes(KdeConnectProtocol.Identity(identity.DeviceId)), token)
                .ConfigureAwait(false);
            await ssl.FlushAsync(token).ConfigureAwait(false);

            var link = new KdeConnectLink(tcp, ssl, peerCertificate);
            var identityPacket = await link.ReadAsync(token).ConfigureAwait(false);
            var peer = identityPacket is null ? null : KdeConnectProtocol.ParsePeer(identityPacket);
            var commonName = peerCertificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false);
            if (
                peer is null
                || peer.DeviceId != commonName
                || (expectedDeviceId is not null && peer.DeviceId != expectedDeviceId)
            )
            {
                await link.DisposeAsync().ConfigureAwait(false);
                throw new KdeConnectException(
                    $"{endpoint} answered as '{peer?.DeviceId ?? "nothing"}' with a certificate for '{commonName}'."
                );
            }

            link.Peer = peer;
            return link;
        }
        catch (Exception exception) when (exception is not KdeConnectException)
        {
            if (ssl is not null)
            {
                await ssl.DisposeAsync().ConfigureAwait(false);
            }

            tcp.Dispose();
            if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            throw new KdeConnectException($"Could not connect to {endpoint}: {exception.Message}", exception);
        }
    }

    // Null once the peer closed the link.
    public async Task<KdeConnectPacket?> ReadAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var line = await _reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                return null;
            }

            if (line.Length is > 0 and <= KdeConnectProtocol.MaxLineLength && KdeConnectProtocol.Parse(line) is { } packet)
            {
                return packet;
            }
        }
    }

    public async Task SendAsync(string line, CancellationToken cancellationToken)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _ssl.WriteAsync(Encoding.UTF8.GetBytes(line), cancellationToken).ConfigureAwait(false);
            await _ssl.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _reader.Dispose();
        await _ssl.DisposeAsync().ConfigureAwait(false);
        _tcp.Dispose();
        _writeGate.Dispose();
    }

    // A phone that drops off the network sends no FIN; these find out within about a minute.
    private static void EnableKeepAlive(Socket socket)
    {
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 30);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 10);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
    }
}

internal sealed record KdeConnectEndpoint(string Host, int Port)
{
    public override string ToString() => $"{Host}:{Port}";
}

internal sealed class KdeConnectException(string message, Exception? inner = null)
    : Exception(message, inner);
