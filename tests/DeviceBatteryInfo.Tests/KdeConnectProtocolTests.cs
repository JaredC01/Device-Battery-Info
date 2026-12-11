using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeviceBatteryInfo.Core;
using DeviceBatteryInfo.Sources.KdeConnect;
using NUnit.Framework;

namespace DeviceBatteryInfo.Tests;

[TestFixture]
public sealed class KdeConnectProtocolTests
{
    private static KdeConnectPacket Packet(string line) => KdeConnectProtocol.Parse(line)!;

    [Test]
    public void The_identity_is_one_line_with_the_full_body_and_only_the_battery_capabilities()
    {
        var line = KdeConnectProtocol.Identity("0123456789abcdef0123456789abcdef", "fedcba9876543210fedcba9876543210");

        Assert.That(line, Does.EndWith("\n"));
        Assert.That(line.TrimEnd('\n'), Does.Not.Contain("\n"));
        var body = JsonDocument.Parse(line).RootElement.GetProperty("body");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(body.GetProperty("deviceId").GetString(), Is.EqualTo("0123456789abcdef0123456789abcdef"));
            Assert.That(body.GetProperty("deviceName").GetString(), Is.EqualTo(KdeConnectProtocol.DeviceNameFor(Environment.MachineName)).And.StartWith("Macro Deck"));
            Assert.That(body.GetProperty("deviceType").GetString(), Is.EqualTo("desktop"));
            Assert.That(body.GetProperty("protocolVersion").GetInt32(), Is.EqualTo(8));
            Assert.That(body.GetProperty("incomingCapabilities").EnumerateArray().Select(e => e.GetString()), Is.EqualTo(new[] { "kdeconnect.battery" }));
            Assert.That(body.GetProperty("outgoingCapabilities").EnumerateArray().Select(e => e.GetString()), Is.EqualTo(new[] { "kdeconnect.battery.request" }));
            Assert.That(body.GetProperty("targetDeviceId").GetString(), Is.EqualTo("fedcba9876543210fedcba9876543210"));
            Assert.That(body.GetProperty("targetProtocolVersion").GetInt32(), Is.EqualTo(8));
        }
    }

    [TestCase("DESKTOP-8LOT4IG", "Macro Deck - DESKTOP-8LOT4IG")]
    [TestCase("Johannes's (Mac).", "Macro Deck - Johanness Mac")]
    [TestCase("Johanness-MacBook-Pro-Workstation", "Macro Deck - Johanness-MacBook-P")]
    [TestCase("Johannes-MacBook-Pro-Workstation", "Macro Deck - Johannes-MacBook-Pr")]
    [TestCase("Mac Book               x", "Macro Deck - Mac Book")]
    [TestCase("()", "Macro Deck")]
    [TestCase("", "Macro Deck")]
    public void The_name_carries_the_computer_and_survives_the_apps_name_filter(string computer, string expected)
    {
        var name = KdeConnectProtocol.DeviceNameFor(computer);

        Assert.That(name, Is.EqualTo(expected));
        Assert.That(name, Has.Length.AtMost(32));
    }

    [Test]
    public void An_identity_without_a_target_leaves_the_target_out()
    {
        var body = JsonDocument.Parse(KdeConnectProtocol.Identity("0123456789abcdef0123456789abcdef")).RootElement.GetProperty("body");

        Assert.That(body.TryGetProperty("targetDeviceId", out _), Is.False);
    }

    [TestCase("""{"type":"kdeconnect.battery","body":{"currentCharge":77,"isCharging":false,"thresholdEvent":0}}""", 77, BatteryStatus.Discharging)]
    [TestCase("""{"type":"kdeconnect.battery","body":{"currentCharge":77,"isCharging":true,"thresholdEvent":0}}""", 77, BatteryStatus.Charging)]
    [TestCase("""{"type":"kdeconnect.battery","body":{"currentCharge":100,"isCharging":true}}""", 100, BatteryStatus.Full)]
    [TestCase("""{"id":"1","type":"kdeconnect.battery","body":{"currentCharge":5}}""", 5, BatteryStatus.Discharging)]
    public void A_battery_packet_becomes_a_reading(string line, int percent, BatteryStatus status)
    {
        var reading = KdeConnectProtocol.ParseBattery(Packet(line));

        Assert.That(reading, Is.EqualTo(BatteryReading.FromPercent(percent, status)));
    }

    [Test]
    public void A_device_without_a_battery_reads_unavailable()
    {
        var reading = KdeConnectProtocol.ParseBattery(Packet("""{"type":"kdeconnect.battery","body":{"currentCharge":-1,"isCharging":false}}"""));

        Assert.That(reading, Is.SameAs(BatteryReading.Unavailable));
    }

    [TestCase("""{"type":"kdeconnect.ping","body":{}}""")]
    [TestCase("""{"type":"kdeconnect.battery","body":{}}""")]
    [TestCase("""{"type":"kdeconnect.battery","body":{"currentCharge":"77"}}""")]
    public void Other_packets_are_not_a_reading(string line) =>
        Assert.That(KdeConnectProtocol.ParseBattery(Packet(line)), Is.Null);

    [TestCase("not json")]
    [TestCase("[]")]
    [TestCase("""{"body":{}}""")]
    public void Garbage_is_not_a_packet(string line) => Assert.That(KdeConnectProtocol.Parse(line), Is.Null);

    [TestCase("""{"type":"kdeconnect.pair","body":{"pair":true}}""", true)]
    [TestCase("""{"type":"kdeconnect.pair","body":{"pair":false}}""", false)]
    [TestCase("""{"type":"kdeconnect.pair","body":{}}""", null)]
    [TestCase("""{"type":"kdeconnect.battery","body":{"pair":true}}""", null)]
    public void A_pair_answer_is_read_only_from_a_pair_packet(string line, bool? expected) =>
        Assert.That(KdeConnectProtocol.ParsePairAnswer(Packet(line)), Is.EqualTo(expected));

    [Test]
    public void A_pair_request_carries_its_timestamp_in_seconds()
    {
        var body = JsonDocument.Parse(KdeConnectProtocol.PairRequest(1796198614)).RootElement.GetProperty("body");

        Assert.That(body.GetProperty("pair").GetBoolean(), Is.True);
        Assert.That(body.GetProperty("timestamp").GetInt64(), Is.EqualTo(1796198614));
    }

    [Test]
    public void The_peer_is_read_from_its_identity()
    {
        var peer = KdeConnectProtocol.ParsePeer(Packet("""{"type":"kdeconnect.identity","body":{"deviceId":"abc","deviceName":"POCO F8 Ultra","deviceType":"phone"}}"""));

        Assert.That(peer, Is.EqualTo(new KdeConnectPeer("abc", "POCO F8 Ultra", "phone")));
    }

    [Test]
    public void The_verification_key_hashes_the_larger_key_first_then_the_smaller_then_the_timestamp()
    {
        const string header = "3059301306072a8648ce3d020106082a8648ce3d03010703420004";
        var larger = Convert.FromHexString(header + string.Concat(Enumerable.Repeat("11", 64)));
        var smaller = Convert.FromHexString(header + string.Concat(Enumerable.Repeat("10", 32)) + string.Concat(Enumerable.Repeat("ff", 32)));

        // Expected values computed outside .NET: sha256(first + second + b"1796198614"), first 8 hex digits.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(KdeConnectProtocol.VerificationKey(larger, smaller, 1796198614), Is.EqualTo("B7EC995F"));
            Assert.That(KdeConnectProtocol.VerificationKey(smaller, larger, 1796198614), Is.EqualTo("B7EC995F"));
            Assert.That(KdeConnectProtocol.VerificationKey(larger, smaller, 1796198615), Is.Not.EqualTo("B7EC995F"));
        }
    }

    [Test]
    public void A_pairing_prints_without_its_identity()
    {
        var pairing = new KdeConnectPairing("abc", "10.0.0.5", "SECRET-KEY", "cert");

        Assert.That(pairing.ToString(), Does.Not.Contain("SECRET-KEY"));
        Assert.That(pairing.ToString(), Does.Contain("abc"));
    }

    [TestCase("192.168.2.91", "192.168.2.91", 1716)]
    [TestCase(" 192.168.2.91:1717 ", "192.168.2.91", 1717)]
    [TestCase("phone.local", "phone.local", 1716)]
    [TestCase("fe80::1", "fe80::1", 1716)]
    [TestCase("[2001:db8::5]", "2001:db8::5", 1716)]
    [TestCase("[2001:db8::5]:1717", "2001:db8::5", 1717)]
    [TestCase("192.168.2.91:0", "192.168.2.91:0", 1716)]
    public void A_typed_address_defaults_to_the_kde_connect_port(string typed, string host, int port) =>
        Assert.That(KdeConnectConnection.ParseHost(typed), Is.EqualTo(new KdeConnectEndpoint(host, port)));

    [TestCase("192.168.2.91", 1717, "192.168.2.91:1717")]
    [TestCase("2001:db8::5", 1717, "[2001:db8::5]:1717")]
    public void An_endpoint_prints_so_that_it_parses_back(string host, int port, string printed)
    {
        var endpoint = new KdeConnectEndpoint(host, port);

        Assert.That(endpoint.ToString(), Is.EqualTo(printed));
        Assert.That(KdeConnectConnection.ParseHost(endpoint.ToString()), Is.EqualTo(endpoint));
    }
}

[TestFixture]
public sealed class MdnsTests
{
    private const string Service = "_kdeconnect._udp.local";

    private static byte[] Response(string deviceId, string name, string type, ushort port, byte[]? address)
    {
        var packet = new List<byte> { 0, 0, 0x84, 0, 0, 0, 0, (byte)(address is null ? 3 : 4), 0, 0, 0, 0 };
        const int serviceOffset = 12;
        Record(packet, Name(Service), 12, [(byte)deviceId.Length, .. Encoding.ASCII.GetBytes(deviceId), 0xC0, serviceOffset]);
        var instance = Pointer(FindInstance(packet, deviceId));

        Record(packet, instance, 33, [0, 0, 0, 0, (byte)(port >> 8), (byte)port, .. Name("Android_X1.local")]);
        Record(packet, instance, 16, Txt($"id={deviceId}", $"name={name}", $"type={type}", "protocol=8"));
        if (address is not null)
        {
            Record(packet, Name("Android_X1.local"), 1, address);
        }

        return [.. packet];
    }

    private static int FindInstance(List<byte> packet, string deviceId)
    {
        var needle = Encoding.ASCII.GetBytes(deviceId);
        for (var i = 0; i < packet.Count - needle.Length; i++)
        {
            if (packet.Skip(i).Take(needle.Length).SequenceEqual(needle))
            {
                return i - 1;
            }
        }

        throw new InvalidOperationException();
    }

    private static byte[] Pointer(int offset) => [(byte)(0xC0 | (offset >> 8)), (byte)offset];

    private static void Record(List<byte> packet, byte[] name, ushort type, byte[] data)
    {
        packet.AddRange(name);
        var header = new byte[10];
        BinaryPrimitives.WriteUInt16BigEndian(header, type);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(2), 0x8001);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), 120);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(8), (ushort)data.Length);
        packet.AddRange(header);
        packet.AddRange(data);
    }

    private static byte[] Name(string name) =>
        [.. name.Split('.').SelectMany(l => new[] { (byte)l.Length }.Concat(Encoding.ASCII.GetBytes(l))), 0];

    private static byte[] Txt(params string[] entries) =>
        [.. entries.SelectMany(e => new[] { (byte)e.Length }.Concat(Encoding.UTF8.GetBytes(e)))];

    [Test]
    public void A_phone_announcement_becomes_its_id_name_type_and_address()
    {
        var records = MdnsMessage.Parse(Response("dfe3af817c234567965de56990482ba9", "POCO F8 Ultra", "phone", 1716, [192, 168, 2, 91]));

        var found = KdeConnectAnnouncements.Assemble(records);

        Assert.That(found, Has.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(found[0].DeviceId, Is.EqualTo("dfe3af817c234567965de56990482ba9"));
            Assert.That(found[0].Name, Is.EqualTo("POCO F8 Ultra"));
            Assert.That(found[0].Type, Is.EqualTo("phone"));
            Assert.That(found[0].Endpoints, Is.EqualTo(new[] { new KdeConnectEndpoint("192.168.2.91", 1716) }));
        }
    }

    [Test]
    public void Port_zero_means_the_default_port_and_a_missing_address_falls_back_to_the_host_name()
    {
        var found = KdeConnectAnnouncements.Assemble(MdnsMessage.Parse(Response("274e231cf3c34e0a98099a6797df6fd3", "Desktop", "desktop", 0, null)));

        Assert.That(found.Single().Endpoints, Is.EqualTo(new[] { new KdeConnectEndpoint("Android_X1.local", 1716) }));
    }

    [Test]
    public void A_responder_without_an_address_record_is_reached_at_the_address_it_answered_from()
    {
        var packet = Response("e235d0b2583d4402ac560e51e99960f3", "cachyos", "desktop", 1716, null);

        var found = KdeConnectAnnouncements.Assemble(MdnsMessage.Parse(packet, IPAddress.Parse("192.168.2.119")));

        Assert.That(found.Single().Endpoints, Is.EqualTo(new[] { new KdeConnectEndpoint("192.168.2.119", 1716) }));
    }

    [Test]
    public void An_address_record_wins_over_the_responders_address()
    {
        var packet = Response("dfe3af817c234567965de56990482ba9", "POCO", "phone", 1716, [192, 168, 2, 91]);

        var found = KdeConnectAnnouncements.Assemble(MdnsMessage.Parse(packet, IPAddress.Parse("192.168.2.5")));

        Assert.That(found.Single().Endpoints, Is.EqualTo(new[] { new KdeConnectEndpoint("192.168.2.91", 1716) }));
    }

    [Test]
    public void The_same_device_seen_twice_is_listed_once()
    {
        var packet = Response("dfe3af817c234567965de56990482ba9", "POCO", "phone", 1716, [192, 168, 2, 91]);

        var found = KdeConnectAnnouncements.Assemble([.. MdnsMessage.Parse(packet), .. MdnsMessage.Parse(packet)]);

        Assert.That(found, Has.Count.EqualTo(1));
    }

    [Test]
    public void The_kde_connect_app_on_this_machine_is_left_out()
    {
        KdeConnectAnnouncement[] found =
        [
            new("274e231cf3c34e0a98099a6797df6fd3", "This PC", "desktop", [new KdeConnectEndpoint("192.168.2.20", 1716)]),
            new("aaaa231cf3c34e0a98099a6797df6fd3", "Named PC", "desktop", [new KdeConnectEndpoint("deskpc.local.", 1716)]),
            new("dfe3af817c234567965de56990482ba9", "POCO", "phone", [new KdeConnectEndpoint("192.168.2.91", 1716)]),
        ];

        var left = KdeConnectAnnouncements.WithoutThisMachine(
            found,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "192.168.2.20", "DESKPC.local" }
        );

        Assert.That(left.Select(a => a.Name), Is.EqualTo(new[] { "POCO" }));
    }

    [Test]
    public void This_machines_own_addresses_are_known()
    {
        var own = KdeConnectAnnouncements.OwnHosts();

        Assert.That(own, Does.Contain("127.0.0.1").And.Contain(System.Net.Dns.GetHostName()));
    }

    [Test]
    public void A_truncated_packet_keeps_what_was_read_and_never_throws()
    {
        var packet = Response("dfe3af817c234567965de56990482ba9", "POCO", "phone", 1716, [192, 168, 2, 91]);

        for (var length = 0; length < packet.Length; length++)
        {
            Assert.DoesNotThrow(() => MdnsMessage.Parse(packet.AsSpan(0, length)));
        }
    }

    [Test]
    public void A_pointer_loop_ends_the_parse()
    {
        byte[] packet = [0, 0, 0x84, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0xC0, 12, 0, 12, 0, 1, 0, 0, 0, 1, 0, 2, 0xC0, 12];

        Assert.That(MdnsMessage.Parse(packet), Is.Empty);
    }

    [Test]
    public void An_ipv6_address_is_kept_after_the_ipv4_one_and_a_link_local_one_is_dropped()
    {
        var packet = Response("dfe3af817c234567965de56990482ba9", "POCO", "phone", 1716, [192, 168, 2, 91]).ToList();
        packet[7] += 2;
        Record(packet, Name("Android_X1.local"), 28, IPAddress.Parse("fe80::1").GetAddressBytes());
        Record(packet, Name("Android_X1.local"), 28, IPAddress.Parse("2001:db8::5").GetAddressBytes());

        var found = KdeConnectAnnouncements.Assemble(MdnsMessage.Parse([.. packet]));

        Assert.That(
            found.Single().Endpoints,
            Is.EqualTo(new[] { new KdeConnectEndpoint("192.168.2.91", 1716), new KdeConnectEndpoint("2001:db8::5", 1716) })
        );
    }

    [Test]
    public void A_flood_of_answers_is_cut_off_and_assembled_quickly()
    {
        var records = Enumerable
            .Range(0, 200_000)
            .Select(i => (MdnsRecord)new MdnsPointer(Service, $"device{i}.{Service}"))
            .Prepend(new MdnsPointer(Service, $"first.{Service}"))
            .Append(new MdnsService($"first.{Service}", "first.local", 1716));
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var found = KdeConnectAnnouncements.Assemble(records);

        Assert.That(found, Is.Empty);
        Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(2)));
    }

    [Test]
    public void The_query_asks_for_kde_connect_services()
    {
        var query = MdnsMessage.Query(Service);

        Assert.That(query.AsSpan(4, 2).ToArray(), Is.EqualTo(new byte[] { 0, 1 }));
        Assert.That(Encoding.ASCII.GetString(query), Does.Contain("_kdeconnect").And.Contain("_udp").And.Contain("local"));
        Assert.That(query[^4..], Is.EqualTo(new byte[] { 0, 12, 0, 1 }));
    }
}
