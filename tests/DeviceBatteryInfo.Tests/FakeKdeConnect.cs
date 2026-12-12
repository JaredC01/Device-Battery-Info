using DeviceBatteryInfo.Core;
using DeviceBatteryInfo.Sources.KdeConnect;

namespace DeviceBatteryInfo.Tests;

internal sealed class FakeKdeConnectBrowser(params KdeConnectAnnouncement[] found) : IKdeConnectBrowser
{
    public int Browses { get; private set; }

    public Task<IReadOnlyList<KdeConnectAnnouncement>> BrowseAsync(
        TimeSpan window,
        CancellationToken cancellationToken
    )
    {
        Browses++;
        return Task.FromResult<IReadOnlyList<KdeConnectAnnouncement>>(found);
    }
}

internal sealed class FakeKdeConnectPairer : IKdeConnectPairer
{
    public List<(IReadOnlyList<string> Addresses, string? DeviceId)> Begun { get; } = [];

    public FakePairingSession? Session { get; private set; }

    public bool Unreachable { get; set; }

    public Task<IKdeConnectPairingSession> BeginAsync(
        IReadOnlyList<string> addresses,
        string? expectedDeviceId,
        CancellationToken cancellationToken
    )
    {
        Begun.Add((addresses, expectedDeviceId));
        if (Unreachable)
        {
            throw new KdeConnectException("unreachable");
        }

        Session = new FakePairingSession(
            new KdeConnectPeer(expectedDeviceId ?? "manual-device-id-0000000000000000", "Pixel", "phone")
        );
        return Task.FromResult<IKdeConnectPairingSession>(Session);
    }
}

internal sealed class FakePairingSession(KdeConnectPeer peer) : IKdeConnectPairingSession
{
    public KdeConnectPeer Peer { get; } = peer;

    public string VerificationKey { get; private set; } = "AAAA0001";

    public KdeConnectPairingState State { get; set; } = KdeConnectPairingState.Waiting;

    public bool RequestExpired { get; set; }

    public int Requests { get; private set; } = 1;

    public bool Disposed { get; private set; }

    public bool AcceptedWhileAskingAgain { get; set; }

    public Task RequestAgainAsync(CancellationToken cancellationToken)
    {
        if (AcceptedWhileAskingAgain)
        {
            State = KdeConnectPairingState.Accepted;
            throw new ObjectDisposedException("link");
        }

        Requests++;
        RequestExpired = false;
        VerificationKey = $"AAAA000{Requests}";
        return Task.CompletedTask;
    }

    public KdeConnectPairing ToPairing(string? host) =>
        new(Peer.DeviceId, host, "identity-secret", "peer-certificate");

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }
}
