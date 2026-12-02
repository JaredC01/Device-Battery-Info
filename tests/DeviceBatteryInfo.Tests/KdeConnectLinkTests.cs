using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeviceBatteryInfo.Core;
using DeviceBatteryInfo.Sources.KdeConnect;
using NUnit.Framework;

namespace DeviceBatteryInfo.Tests;

[TestFixture]
public sealed class KdeConnectLinkTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private sealed class FakePhone : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

        public FakePhone()
        {
            _listener.Start();
            Endpoint = new KdeConnectEndpoint("127.0.0.1", ((IPEndPoint)_listener.LocalEndpoint).Port);
        }

        public KdeConnectIdentity Identity { get; } = KdeConnectIdentity.Create();

        public KdeConnectEndpoint Endpoint { get; }

        public async Task<PhoneSide> AcceptAsync()
        {
            var tcp = await _listener.AcceptTcpClientAsync().WaitAsync(Patience);
            var stream = tcp.GetStream();
            var plain = await ReadPlainLineAsync(stream);
            var ssl = new SslStream(stream, false);
            await ssl.AuthenticateAsClientAsync(
                new SslClientAuthenticationOptions
                {
                    TargetHost = "macro-deck",
                    ClientCertificates = [Identity.Certificate],
                    LocalCertificateSelectionCallback = (_, _, _, _, _) => Identity.Certificate,
                    RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate is not null,
                }
            ).WaitAsync(Patience);
            var side = new PhoneSide(tcp, ssl, plain);
            await side.SendAsync(
                new JsonObject
                {
                    ["id"] = 0,
                    ["type"] = "kdeconnect.identity",
                    ["body"] = new JsonObject
                    {
                        ["deviceId"] = Identity.DeviceId,
                        ["deviceName"] = "Test Phone",
                        ["deviceType"] = "phone",
                        ["protocolVersion"] = 8,
                    },
                }
            );
            side.TheirIdentity = await side.ReadAsync();
            return side;
        }

        private static async Task<string> ReadPlainLineAsync(NetworkStream stream)
        {
            var bytes = new List<byte>();
            var one = new byte[1];
            while (await stream.ReadAsync(one).AsTask().WaitAsync(Patience) == 1 && one[0] != (byte)'\n')
            {
                bytes.Add(one[0]);
            }

            return Encoding.UTF8.GetString([.. bytes]);
        }

        public void Dispose()
        {
            _listener.Stop();
            _listener.Dispose();
            Identity.Dispose();
        }
    }

    private sealed class PhoneSide(TcpClient tcp, SslStream ssl, string plainIdentity) : IAsyncDisposable
    {
        private readonly StreamReader _reader = new(ssl, Encoding.UTF8, false, 4096, leaveOpen: true);

        public JsonElement PlainIdentity { get; } = JsonDocument.Parse(plainIdentity).RootElement.GetProperty("body");

        public JsonElement TheirIdentity { get; set; }

        public async Task SendAsync(JsonObject packet)
        {
            await ssl.WriteAsync(Encoding.UTF8.GetBytes(packet.ToJsonString() + "\n"));
            await ssl.FlushAsync();
        }

        public Task SendBatteryAsync(int charge, bool charging) =>
            SendAsync(
                new JsonObject
                {
                    ["id"] = 0,
                    ["type"] = "kdeconnect.battery",
                    ["body"] = new JsonObject { ["currentCharge"] = charge, ["isCharging"] = charging, ["thresholdEvent"] = 0 },
                }
            );

        public Task SendPairAsync(bool pair) =>
            SendAsync(new JsonObject { ["id"] = 0, ["type"] = "kdeconnect.pair", ["body"] = new JsonObject { ["pair"] = pair } });

        public async Task<JsonElement> ReadAsync()
        {
            var line = await _reader.ReadLineAsync().WaitAsync(Patience);
            return JsonDocument.Parse(line!).RootElement;
        }

        public async ValueTask DisposeAsync()
        {
            _reader.Dispose();
            await ssl.DisposeAsync();
            tcp.Dispose();
        }
    }

    private static async Task Eventually(Func<bool> condition)
    {
        var until = DateTime.UtcNow + Patience;
        while (!condition())
        {
            if (DateTime.UtcNow > until)
            {
                Assert.Fail("The condition never became true.");
            }

            await Task.Delay(20);
        }
    }

    [Test]
    public async Task The_link_dials_the_phone_identifies_itself_and_reads_what_the_phone_pushes()
    {
        using var phone = new FakePhone();
        using var macroDeck = KdeConnectIdentity.Create();

        var accepting = phone.AcceptAsync();
        await using var link = await KdeConnectLink.ConnectAsync(phone.Endpoint, macroDeck, phone.Identity.DeviceId, null, CancellationToken.None);
        await using var side = await accepting;
        await side.SendBatteryAsync(64, charging: true);
        var packet = await link.ReadAsync(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(link.Peer, Is.EqualTo(new KdeConnectPeer(phone.Identity.DeviceId, "Test Phone", "phone")));
            Assert.That(side.PlainIdentity.GetProperty("deviceName").GetString(), Is.EqualTo(KdeConnectProtocol.DeviceName));
            Assert.That(side.PlainIdentity.GetProperty("targetDeviceId").GetString(), Is.EqualTo(phone.Identity.DeviceId));
            Assert.That(side.TheirIdentity.GetProperty("body").GetProperty("deviceId").GetString(), Is.EqualTo(macroDeck.DeviceId));
            Assert.That(KdeConnectProtocol.ParseBattery(packet!), Is.EqualTo(BatteryReading.FromPercent(64, BatteryStatus.Charging)));
        }
    }

    [Test]
    public void A_phone_with_another_certificate_than_the_pinned_one_is_refused()
    {
        using var phone = new FakePhone();
        using var macroDeck = KdeConnectIdentity.Create();
        using var stranger = KdeConnectIdentity.Create();

        _ = phone.AcceptAsync().ContinueWith(t => t.Exception, TaskScheduler.Default);

        Assert.ThrowsAsync<KdeConnectException>(() =>
            KdeConnectLink.ConnectAsync(phone.Endpoint, macroDeck, phone.Identity.DeviceId, stranger.Certificate.RawData, CancellationToken.None)
        );
    }

    [Test]
    public void A_phone_answering_as_another_device_is_refused()
    {
        using var phone = new FakePhone();
        using var macroDeck = KdeConnectIdentity.Create();

        _ = phone.AcceptAsync().ContinueWith(t => t.Exception, TaskScheduler.Default);

        Assert.ThrowsAsync<KdeConnectException>(() =>
            KdeConnectLink.ConnectAsync(phone.Endpoint, macroDeck, "0000000000000000000000000000beef", null, CancellationToken.None)
        );
    }

    [Test]
    public async Task Pairing_shows_the_code_the_phone_computes_and_ends_accepted()
    {
        using var phone = new FakePhone();
        var accepting = phone.AcceptAsync();
        await using var session = await new KdeConnectPairer(TimeProvider.System).BeginAsync(
            [phone.Endpoint.ToString()],
            phone.Identity.DeviceId,
            CancellationToken.None
        );
        await using var side = await accepting;

        var request = await side.ReadAsync();
        var timestamp = request.GetProperty("body").GetProperty("timestamp").GetInt64();
        var phoneCode = KdeConnectProtocol.VerificationKey(
            phone.Identity.PublicKey,
            System.Security.Cryptography.X509Certificates.X509CertificateLoader
                .LoadPkcs12(Convert.FromBase64String(session.ToPairing(null).Identity), null)
                .PublicKey.ExportSubjectPublicKeyInfo(),
            timestamp
        );
        Assert.That(session.State, Is.EqualTo(KdeConnectPairingState.Waiting));

        await side.SendPairAsync(true);
        await Eventually(() => session.State == KdeConnectPairingState.Accepted);
        var pairing = session.ToPairing(null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(request.GetProperty("type").GetString(), Is.EqualTo("kdeconnect.pair"));
            Assert.That(session.VerificationKey, Is.EqualTo(phoneCode));
            Assert.That(pairing.DeviceId, Is.EqualTo(phone.Identity.DeviceId));
            Assert.That(pairing.PeerCertificate, Is.EqualTo(Convert.ToBase64String(phone.Identity.Certificate.RawData)));
        }
    }

    [Test]
    public async Task A_declined_request_ends_rejected()
    {
        using var phone = new FakePhone();
        var accepting = phone.AcceptAsync();
        await using var session = await new KdeConnectPairer(TimeProvider.System).BeginAsync(
            [phone.Endpoint.ToString()],
            null,
            CancellationToken.None
        );
        await using var side = await accepting;
        await side.ReadAsync();

        await side.SendPairAsync(false);

        await Eventually(() => session.State == KdeConnectPairingState.Rejected);
    }

    [Test]
    public void Pairing_with_nothing_listening_fails_as_unreachable()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        Assert.ThrowsAsync<KdeConnectException>(() =>
            new KdeConnectPairer(TimeProvider.System).BeginAsync([$"127.0.0.1:{port}"], null, CancellationToken.None)
        );
    }

    [Test]
    public async Task A_paired_connection_serves_the_pushed_value_and_fails_once_the_phone_leaves()
    {
        using var phone = new FakePhone();
        using var macroDeck = KdeConnectIdentity.Create();
        var pairing = new KdeConnectPairing(
            phone.Identity.DeviceId,
            null,
            macroDeck.Export(),
            Convert.ToBase64String(phone.Identity.Certificate.RawData)
        );
        var changes = 0;

        var accepting = phone.AcceptAsync();
        await using var connection = new KdeConnectConnection(
            pairing,
            (_, _) => Task.FromResult<IReadOnlyList<KdeConnectEndpoint>>([phone.Endpoint]),
            () => Interlocked.Increment(ref changes),
            Serilog.Core.Logger.None
        );
        connection.Start();
        var side = await accepting;

        var request = await side.ReadAsync();
        Assert.Throws<KdeConnectException>(() => connection.Read());
        await side.SendBatteryAsync(41, charging: false);
        await Eventually(() => Volatile.Read(ref changes) > 0);

        Assert.That(request.GetProperty("type").GetString(), Is.EqualTo("kdeconnect.battery.request"));
        Assert.That(connection.Read(), Is.EqualTo(BatteryReading.FromPercent(41, BatteryStatus.Discharging)));

        await side.DisposeAsync();
        await Eventually(() => Volatile.Read(ref changes) > 1);
        Assert.Throws<KdeConnectException>(() => connection.Read());
    }

    [Test]
    public async Task The_resolver_browses_once_while_its_answer_is_fresh()
    {
        var browser = new FakeKdeConnectBrowser(
            new KdeConnectAnnouncement("abc", "Phone", "phone", [new KdeConnectEndpoint("10.0.0.5", 1716)])
        );
        using var resolver = new KdeConnectResolver(browser, TimeProvider.System);

        var first = await resolver.ResolveAsync("abc", CancellationToken.None);
        await resolver.ResolveAsync("abc", CancellationToken.None);
        var missing = await resolver.ResolveAsync("other", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first, Is.EqualTo(new[] { new KdeConnectEndpoint("10.0.0.5", 1716) }));
            Assert.That(missing, Is.Empty);
            Assert.That(browser.Browses, Is.EqualTo(2));
        }
    }
}
