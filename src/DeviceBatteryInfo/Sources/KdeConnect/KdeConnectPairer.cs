using DeviceBatteryInfo.Core;

namespace DeviceBatteryInfo.Sources.KdeConnect;

public enum KdeConnectPairingState
{
    Waiting,
    Accepted,
    Rejected,
    Lost,
}

public interface IKdeConnectPairingSession : IAsyncDisposable
{
    KdeConnectPeer Peer { get; }

    string VerificationKey { get; }

    KdeConnectPairingState State { get; }

    bool RequestExpired { get; }

    Task RequestAgainAsync(CancellationToken cancellationToken);

    KdeConnectPairing ToPairing(string? host);
}

public interface IKdeConnectPairer
{
    Task<IKdeConnectPairingSession> BeginAsync(
        IReadOnlyList<string> addresses,
        string? expectedDeviceId,
        CancellationToken cancellationToken
    );
}

internal sealed class KdeConnectPairer(TimeProvider time) : IKdeConnectPairer
{
    public async Task<IKdeConnectPairingSession> BeginAsync(
        IReadOnlyList<string> addresses,
        string? expectedDeviceId,
        CancellationToken cancellationToken
    )
    {
        KdeConnectException? last = null;
        foreach (var endpoint in addresses.Select(KdeConnectConnection.ParseHost).Distinct())
        {
            var identity = KdeConnectIdentity.Create();
            KdeConnectLink link;
            try
            {
                link = await KdeConnectLink
                    .ConnectAsync(endpoint, identity, expectedDeviceId, pinnedCertificate: null, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                identity.Dispose();
                if (exception is not KdeConnectException connectFailed)
                {
                    throw;
                }

                last = connectFailed;
                continue;
            }

            var session = new Session(link, identity, time);
            try
            {
                await session.RequestAgainAsync(cancellationToken).ConfigureAwait(false);
                return session;
            }
            catch (Exception exception)
            {
                await session.DisposeAsync().ConfigureAwait(false);
                if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested)
                {
                    throw;
                }

                last = new KdeConnectException($"{endpoint} closed the connection: {exception.Message}", exception);
            }
        }

        throw last ?? new KdeConnectException("No address to connect to.");
    }

    private sealed class Session : IKdeConnectPairingSession
    {
        // The KDE Connect apps drop an unanswered request after about this long.
        private static readonly TimeSpan RequestLifetime = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan SessionLifetime = TimeSpan.FromMinutes(3);

        private readonly KdeConnectLink _link;
        private readonly KdeConnectIdentity _identity;
        private readonly byte[] _ownPublicKey;
        private readonly byte[] _peerPublicKey;
        private readonly TimeProvider _time;
        private readonly CancellationTokenSource _stop;
        private readonly Task _reader;
        private DateTimeOffset _requestedAt;
        private int _state = (int)KdeConnectPairingState.Waiting;

        public Session(KdeConnectLink link, KdeConnectIdentity identity, TimeProvider time)
        {
            _link = link;
            _identity = identity;
            _ownPublicKey = identity.PublicKey;
            _peerPublicKey = link.PeerCertificate.PublicKey.ExportSubjectPublicKeyInfo();
            _time = time;
            _stop = new CancellationTokenSource(SessionLifetime, time);
            _reader = Task.Run(() => ReadAsync(_stop.Token));
        }

        public KdeConnectPeer Peer => _link.Peer;

        public string VerificationKey { get; private set; } = "";

        public KdeConnectPairingState State => (KdeConnectPairingState)Volatile.Read(ref _state);

        public bool RequestExpired => _time.GetUtcNow() - _requestedAt > RequestLifetime;

        public async Task RequestAgainAsync(CancellationToken cancellationToken)
        {
            _requestedAt = _time.GetUtcNow();
            var timestamp = _requestedAt.ToUnixTimeSeconds();
            VerificationKey = KdeConnectProtocol.VerificationKey(_ownPublicKey, _peerPublicKey, timestamp);
            await _link.SendAsync(KdeConnectProtocol.PairRequest(timestamp), cancellationToken).ConfigureAwait(false);
        }

        public KdeConnectPairing ToPairing(string? host) =>
            new(
                Peer.DeviceId,
                host,
                _identity.Export(),
                Convert.ToBase64String(_link.PeerCertificate.RawData)
            );

        private async Task ReadAsync(CancellationToken stop)
        {
            try
            {
                while (await _link.ReadAsync(stop).ConfigureAwait(false) is { } packet)
                {
                    switch (KdeConnectProtocol.ParsePairAnswer(packet))
                    {
                        case true:
                            Interlocked.Exchange(ref _state, (int)KdeConnectPairingState.Accepted);
                            return;
                        case false:
                            Interlocked.Exchange(ref _state, (int)KdeConnectPairingState.Rejected);
                            return;
                    }
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException) { }
            finally
            {
                Interlocked.CompareExchange(ref _state, (int)KdeConnectPairingState.Lost, (int)KdeConnectPairingState.Waiting);
                await _link.DisposeAsync().ConfigureAwait(false);
                _identity.Dispose();
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            await _reader.ConfigureAwait(false);
            _stop.Dispose();
        }
    }
}
