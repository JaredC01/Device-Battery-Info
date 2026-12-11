using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeviceBatteryInfo.Core;
using DeviceBatteryInfo.Sources.KdeConnect;
using MacroDeck.Sdk.Storage;
using NUnit.Framework;

namespace DeviceBatteryInfo.Tests;

[TestFixture]
public sealed class KdeConnectLinkTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long _ticks = DateTimeOffset.UtcNow.UtcTicks;

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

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

        public void Leave() => _listener.Stop();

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

        public async Task SendRawAsync(string text)
        {
            await ssl.WriteAsync(Encoding.UTF8.GetBytes(text));
            await ssl.FlushAsync();
        }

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
    public async Task A_paired_connection_serves_the_pushed_value_through_a_reconnect_and_fails_once_the_phone_stays_gone()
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
        var time = new ManualTimeProvider();

        var accepting = phone.AcceptAsync();
        await using var connection = new KdeConnectConnection(
            pairing,
            (_, _) => Task.FromResult<IReadOnlyList<KdeConnectEndpoint>>([phone.Endpoint]),
            () => Interlocked.Increment(ref changes),
            Serilog.Core.Logger.None,
            time
        );
        connection.Start();
        var side = await accepting;

        var request = await side.ReadAsync();
        Assert.That(connection.Read(), Is.EqualTo(BatteryReading.Unavailable));
        await side.SendBatteryAsync(41, charging: false);
        await Eventually(() => Volatile.Read(ref changes) > 0);

        Assert.That(request.GetProperty("type").GetString(), Is.EqualTo("kdeconnect.battery.request"));
        Assert.That(connection.Read(), Is.EqualTo(BatteryReading.FromPercent(41, BatteryStatus.Discharging)));

        // The phone pushes only changes, so a reconnect brings no value.
        await side.DisposeAsync();
        var again = await phone.AcceptAsync();
        Assert.That((await again.ReadAsync()).GetProperty("type").GetString(), Is.EqualTo("kdeconnect.battery.request"));
        time.Advance(KdeConnectConnection.KeepThroughDrop * 2);
        Assert.That(connection.Read(), Is.EqualTo(BatteryReading.FromPercent(41, BatteryStatus.Discharging)));

        phone.Leave();
        await again.DisposeAsync();
        await Eventually(() =>
        {
            time.Advance(KdeConnectConnection.KeepThroughDrop);
            try
            {
                connection.Read();
                return false;
            }
            catch (KdeConnectException)
            {
                return true;
            }
        });
    }

    private sealed class MemoryStorage : IIntegrationStorage
    {
        public Dictionary<string, string> Files { get; } = [];

        public Task<IntegrationStorageReadResult> ReadAsync(
            string key,
            Func<string, bool>? isValid,
            CancellationToken cancellationToken
        ) =>
            Task.FromResult(
                !Files.TryGetValue(key, out var content) ? IntegrationStorageReadResult.Missing
                : isValid?.Invoke(content) != false ? IntegrationStorageReadResult.Found(content)
                : IntegrationStorageReadResult.Unreadable
            );

        public Task WriteAsync(string key, string content, CancellationToken cancellationToken)
        {
            Files[key] = content;
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string key, CancellationToken cancellationToken)
        {
            Files.Remove(key);
            return Task.CompletedTask;
        }
    }

    [Test]
    public async Task A_remembered_address_outlives_the_plugin_and_ignores_a_damaged_file()
    {
        var storage = new MemoryStorage();
        var before = new KdeConnectAddressBook(Serilog.Core.Logger.None);
        before.Attach(storage);
        await before.RememberAsync("phone", new KdeConnectEndpoint("192.168.2.91", 1716), CancellationToken.None);

        var after = new KdeConnectAddressBook(Serilog.Core.Logger.None);
        after.Attach(storage);
        Assert.That(
            await after.RecallAsync("phone", CancellationToken.None),
            Is.EqualTo(new KdeConnectEndpoint("192.168.2.91", 1716))
        );
        Assert.That(await after.RecallAsync("tablet", CancellationToken.None), Is.Null);

        storage.Files[KdeConnectAddressBook.StorageKey] = "not json";
        var damaged = new KdeConnectAddressBook(Serilog.Core.Logger.None);
        damaged.Attach(storage);
        Assert.That(await damaged.RecallAsync("phone", CancellationToken.None), Is.Null);
    }

    [Test]
    public async Task A_device_is_dialed_at_its_remembered_address_without_searching_and_a_found_one_is_remembered()
    {
        using var phone = new FakePhone();
        using var macroDeck = KdeConnectIdentity.Create();
        var pairing = new KdeConnectPairing(
            phone.Identity.DeviceId,
            null,
            macroDeck.Export(),
            Convert.ToBase64String(phone.Identity.Certificate.RawData)
        );

        // A locked phone ignores mDNS.
        var searches = 0;
        var remembered = new KdeConnectAddressBook(Serilog.Core.Logger.None);
        remembered.Attach(new MemoryStorage());
        await remembered.RememberAsync(phone.Identity.DeviceId, phone.Endpoint, CancellationToken.None);
        var accepting = phone.AcceptAsync();
        await using (
            var connection = new KdeConnectConnection(
                pairing,
                (_, _) =>
                {
                    Interlocked.Increment(ref searches);
                    return Task.FromResult<IReadOnlyList<KdeConnectEndpoint>>([]);
                },
                () => { },
                Serilog.Core.Logger.None,
                addresses: remembered
            )
        )
        {
            connection.Start();
            await using var side = await accepting;
            Assert.That(Volatile.Read(ref searches), Is.Zero);
        }

        var fresh = new KdeConnectAddressBook(Serilog.Core.Logger.None);
        fresh.Attach(new MemoryStorage());
        accepting = phone.AcceptAsync();
        await using (
            var connection = new KdeConnectConnection(
                pairing,
                (_, _) => Task.FromResult<IReadOnlyList<KdeConnectEndpoint>>([phone.Endpoint]),
                () => { },
                Serilog.Core.Logger.None,
                addresses: fresh
            )
        )
        {
            connection.Start();
            await using var side = await accepting;
            await Eventually(() =>
                fresh.RecallAsync(phone.Identity.DeviceId, CancellationToken.None).GetAwaiter().GetResult() == phone.Endpoint
            );
        }
    }

    private static KdeConnectPairing PairingWith(FakePhone phone, KdeConnectIdentity macroDeck) =>
        new(
            phone.Identity.DeviceId,
            null,
            macroDeck.Export(),
            Convert.ToBase64String(phone.Identity.Certificate.RawData)
        );

    [Test]
    public async Task A_line_longer_than_the_limit_drops_the_link()
    {
        using var phone = new FakePhone();
        using var macroDeck = KdeConnectIdentity.Create();

        var accepting = phone.AcceptAsync();
        await using var link = await KdeConnectLink.ConnectAsync(phone.Endpoint, macroDeck, phone.Identity.DeviceId, null, CancellationToken.None);
        await using var side = await accepting;
        var flooding = side.SendRawAsync(new string('a', KdeConnectProtocol.MaxLineLength + 1));

        Assert.ThrowsAsync<KdeConnectException>(() => link.ReadAsync(CancellationToken.None));
        await link.DisposeAsync();
        await flooding.ContinueWith(_ => { }, TaskScheduler.Default);
    }

    [Test]
    public async Task A_device_that_drops_the_pairing_is_not_dialed_again()
    {
        using var phone = new FakePhone();
        using var macroDeck = KdeConnectIdentity.Create();
        var searches = 0;

        var accepting = phone.AcceptAsync();
        await using var connection = new KdeConnectConnection(
            PairingWith(phone, macroDeck),
            (_, _) =>
            {
                Interlocked.Increment(ref searches);
                return Task.FromResult<IReadOnlyList<KdeConnectEndpoint>>([phone.Endpoint]);
            },
            () => { },
            Serilog.Core.Logger.None
        );
        connection.Start();
        await using var side = await accepting;
        await side.ReadAsync();
        await side.SendBatteryAsync(41, charging: false);
        await side.SendPairAsync(false);

        await Eventually(() => connection.Stopped);
        var failure = Assert.Throws<KdeConnectException>(() => connection.Read());
        Assert.That(failure!.Message, Does.Contain("no longer paired"));
        Assert.That(Volatile.Read(ref searches), Is.EqualTo(1));
    }

    [Test]
    public async Task A_damaged_stored_pairing_stops_without_dialing()
    {
        var searches = 0;
        await using var connection = new KdeConnectConnection(
            new KdeConnectPairing("dfe3af817c234567965de56990482ba9", null, "not a pkcs12", "not base64 either"),
            (_, _) =>
            {
                Interlocked.Increment(ref searches);
                return Task.FromResult<IReadOnlyList<KdeConnectEndpoint>>([]);
            },
            () => { },
            Serilog.Core.Logger.None
        );
        connection.Start();

        await Eventually(() => connection.Stopped);
        var failure = Assert.Throws<KdeConnectException>(() => connection.Read());
        Assert.That(failure!.Message, Does.Contain("damaged"));
        Assert.That(Volatile.Read(ref searches), Is.Zero);
    }

    [Test]
    public async Task Pairing_moves_on_to_the_next_address_when_the_first_does_not_answer()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var closed = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        using var phone = new FakePhone();

        var accepting = phone.AcceptAsync();
        await using var session = await new KdeConnectPairer(TimeProvider.System).BeginAsync(
            [$"127.0.0.1:{closed}", phone.Endpoint.ToString()],
            phone.Identity.DeviceId,
            CancellationToken.None
        );
        await using var side = await accepting;

        Assert.That((await side.ReadAsync()).GetProperty("type").GetString(), Is.EqualTo("kdeconnect.pair"));
        Assert.That(session.Peer.DeviceId, Is.EqualTo(phone.Identity.DeviceId));
    }

    [Test]
    public async Task The_provider_replaces_a_connection_when_the_pairing_changes_and_stops_a_removed_one()
    {
        using var first = KdeConnectIdentity.Create();
        using var second = KdeConnectIdentity.Create();
        using var phone = KdeConnectIdentity.Create();
        var catalog = new DeviceCatalog();
        using var resolver = new KdeConnectResolver(new FakeKdeConnectBrowser(), TimeProvider.System);
        using var addresses = new KdeConnectAddressBook(Serilog.Core.Logger.None);
        await using var provider = new KdeConnectBatterySourceProvider(
            catalog,
            resolver,
            new RefreshRequests(),
            addresses,
            TimeProvider.System,
            Serilog.Core.Logger.None
        );
        BatterySlot Slot(KdeConnectIdentity identity) =>
            new(
                "phone",
                "Phone",
                BatterySourceKind.Phone,
                DeviceType.KdeConnect,
                KdeConnect: new KdeConnectPairing(phone.DeviceId, null, identity.Export(), Convert.ToBase64String(phone.Certificate.RawData))
            );

        catalog.Set([Slot(first)]);
        var before = (KdeConnectBatterySource)(await provider.DiscoverAsync(CancellationToken.None)).Single();
        var same = (KdeConnectBatterySource)(await provider.DiscoverAsync(CancellationToken.None)).Single();
        catalog.Set([Slot(second)]);
        var repaired = (KdeConnectBatterySource)(await provider.DiscoverAsync(CancellationToken.None)).Single();
        catalog.Set([]);
        var none = await provider.DiscoverAsync(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(same.Connection, Is.SameAs(before.Connection));
            Assert.That(repaired.Connection, Is.Not.SameAs(before.Connection));
            Assert.That(none, Is.Empty);
        }

        await Eventually(() => before.Connection.Stopped && repaired.Connection.Stopped);
    }

    [Test]
    public async Task The_resolver_browses_once_while_its_answer_is_fresh_and_again_for_an_unknown_device()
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
