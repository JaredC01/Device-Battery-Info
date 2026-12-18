using System.Collections.Concurrent;
using DeviceBatteryInfo.Core;
using DeviceBatteryInfo.Sources;
using DeviceBatteryInfo.Sources.Hid;
using DeviceBatteryInfo.Sources.Keychron;
using MacroDeck.Sdk.Storage;
using NUnit.Framework;

namespace DeviceBatteryInfo.Tests;

[TestFixture]
public sealed class KeychronProtocolTests
{
    // Captured on Windows from real Keychron TurboLink 8K (0xD05A), Ultra-Link 8K (0xD028) and G3 wired (0xD06E).
    private static readonly byte[] G6HeWakePlaceholder = Convert.FromHexString("B6E20101000000000000");
    private static readonly byte[] G6HeWireless99 = Convert.FromHexString("B6E20101006302020506");
    private static readonly byte[] G6HeWireless86 = Convert.FromHexString("B6E20101005602020506");
    private static readonly byte[] G6HeDisconnected = Convert.FromHexString("B6E20102000000000000");

    private static readonly byte[] G3Wireless77 = Convert.FromHexString("B6E20101004D02020500");
    private static readonly byte[] G3Wireless79 = Convert.FromHexString("B6E20101004F02020500");
    private static readonly byte[] G3Disconnected = Convert.FromHexString("B6E20100FFFFFFFFFF00");
    private static readonly byte[] G3WiredCharging59 = Convert.FromHexString("B6E20000033B02020500");
    private static readonly byte[] G3WiredCharging62 = Convert.FromHexString("B6E20000033E02020500");
    private static readonly byte[] G3WiredFull100 = Convert.FromHexString("B6E20000036402020500");

    [Test]
    public void Reads_wireless_battery_levels_from_captured_frames()
    {
        var g6At99 = KeychronProtocol.TryParseStatus(G6HeWireless99);
        var g6At86 = KeychronProtocol.TryParseStatus(G6HeWireless86);
        var g3At77 = KeychronProtocol.TryParseStatus(G3Wireless77);
        var g3At79 = KeychronProtocol.TryParseStatus(G3Wireless79);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(g6At99?.IsDisconnected, Is.False);
            Assert.That(g6At99?.Reading?.Percent, Is.EqualTo(99));
            Assert.That(g6At99?.Reading?.Status, Is.EqualTo(BatteryStatus.Discharging));

            Assert.That(g6At86?.Reading?.Percent, Is.EqualTo(86));
            Assert.That(g6At86?.Reading?.Status, Is.EqualTo(BatteryStatus.Discharging));

            Assert.That(g3At77?.Reading?.Percent, Is.EqualTo(77));
            Assert.That(g3At77?.Reading?.Status, Is.EqualTo(BatteryStatus.Discharging));

            Assert.That(g3At79?.Reading?.Percent, Is.EqualTo(79));
            Assert.That(g3At79?.Reading?.Status, Is.EqualTo(BatteryStatus.Discharging));
        }
    }

    [Test]
    public void Reads_wired_charging_and_full_states_from_g3_frames()
    {
        var charging59 = KeychronProtocol.TryParseStatus(G3WiredCharging59);
        var charging62 = KeychronProtocol.TryParseStatus(G3WiredCharging62);
        var full100 = KeychronProtocol.TryParseStatus(G3WiredFull100);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(charging59?.Reading?.Percent, Is.EqualTo(59));
            Assert.That(charging59?.Reading?.Status, Is.EqualTo(BatteryStatus.Charging));

            Assert.That(charging62?.Reading?.Percent, Is.EqualTo(62));
            Assert.That(charging62?.Reading?.Status, Is.EqualTo(BatteryStatus.Charging));

            Assert.That(full100?.Reading?.Percent, Is.EqualTo(100));
            Assert.That(full100?.Reading?.Status, Is.EqualTo(BatteryStatus.Full));
        }
    }

    [Test]
    public void Recognises_both_sleep_and_off_disconnect_frames()
    {
        var g6Off = KeychronProtocol.TryParseStatus(G6HeDisconnected);
        var g3Off = KeychronProtocol.TryParseStatus(G3Disconnected);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(g6Off?.IsDisconnected, Is.True);
            Assert.That(g3Off?.IsDisconnected, Is.True);
        }
    }

    [Test]
    public void Ignores_the_zero_level_wake_placeholder_and_unrelated_reports()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(KeychronProtocol.TryParseStatus(G6HeWakePlaceholder), Is.Null);
            Assert.That(KeychronProtocol.TryParseStatus([0xB4, 0xE2, 0x01, 0x01, 0x00, 0x50]), Is.Null);
            Assert.That(KeychronProtocol.TryParseStatus([0xB6, 0xE1, 0x01, 0x01, 0x00, 0x50]), Is.Null);
            Assert.That(KeychronProtocol.TryParseStatus([0xB6, 0xE2, 0x01, 0x01, 0x00, 0xFF]), Is.Null);
            Assert.That(KeychronProtocol.TryParseStatus([0xB6, 0xE2, 0x01]), Is.Null);
        }
    }

    [Test]
    public async Task Passive_listener_waits_offline_then_updates_and_goes_offline_immediately_on_sleep()
    {
        var stream = new FakeReportStream();
        var transport = new FakeKeychronTransport(
            new Dictionary<string, FakeReportStream>(StringComparer.OrdinalIgnoreCase)
            {
                ["g6-dongle"] = stream,
            },
            [
                new HidCandidate(
                    "g6-dongle",
                    KeychronProtocol.KeychronVendorId,
                    KeychronProtocol.G6HeDongleProductId,
                    1,
                    "Keychron TurboLink 8K",
                    0,
                    InputReportLength: 64,
                    OutputReportLength: 64,
                    UsagePage: KeychronProtocol.VendorUsagePage,
                    Usage: KeychronProtocol.VendorUsage
                ),
            ]
        );
        var refreshes = new RefreshRequests();
        var refreshSignal = new SemaphoreSlim(0);
        refreshes.Requested += (_, _) => refreshSignal.Release();

        using var protocol = new KeychronProtocol(transport, refreshes, null, Serilog.Core.Logger.None);
        var family = new HidFamily([protocol], transport, Serilog.Core.Logger.None);
        var catalog = new DeviceCatalog();
        catalog.Set(
            [
                new BatterySlot(
                    "g6",
                    "Keychron G6 HE 8K",
                    BatterySourceKind.Mouse,
                    DeviceType.Catalog,
                    CatalogDeviceId: "keychron-g6-he-8k"
                ),
            ]
        );
        var provider = new DeviceFamilyProvider([family], catalog);

        var source = (await provider.DiscoverAsync(CancellationToken.None)).Single();
        var initial = await source.ReadAsync(CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(initial.HasValue, Is.False);
            Assert.That(initial.IsStale, Is.True);
        }

        // Placeholder frame must be ignored and must not trigger a refresh or zero reading.
        stream.Push(G6HeWakePlaceholder);
        stream.Push(G6HeWireless99);
        Assert.That(await refreshSignal.WaitAsync(TimeSpan.FromSeconds(2)), Is.True);

        var awake = await source.ReadAsync(CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(awake.Percent, Is.EqualTo(99));
            Assert.That(awake.Status, Is.EqualTo(BatteryStatus.Discharging));
            Assert.That(awake.IsStale, Is.False);
            Assert.That(stream.WriteCount, Is.EqualTo(0));
        }

        // Explicit sleep/off packet marks the device offline immediately with no percentage.
        stream.Push(G6HeDisconnected);
        Assert.That(await refreshSignal.WaitAsync(TimeSpan.FromSeconds(2)), Is.True);
        var asleep = await source.ReadAsync(CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(asleep.HasValue, Is.False);
            Assert.That(asleep.Percent, Is.Null);
            Assert.That(asleep.IsStale, Is.True);
        }

        // Waking up restores a fresh reading.
        stream.Push(G6HeWireless86);
        Assert.That(await refreshSignal.WaitAsync(TimeSpan.FromSeconds(2)), Is.True);
        var woken = await source.ReadAsync(CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(woken.Percent, Is.EqualTo(86));
            Assert.That(woken.IsStale, Is.False);
        }
    }

    [Test]
    public async Task G3_prefers_cable_when_both_are_connected_and_catches_dongle_reconnect_on_unplug()
    {
        var dongleStream = new FakeReportStream();
        var cableStream = new FakeReportStream();
        var dongleCandidate = new HidCandidate(
            "g3-dongle",
            KeychronProtocol.KeychronVendorId,
            KeychronProtocol.G3DongleProductId,
            4,
            "Keychron Ultra-Link 8K",
            0,
            InputReportLength: 64,
            OutputReportLength: 64,
            UsagePage: KeychronProtocol.VendorUsagePage,
            Usage: KeychronProtocol.VendorUsage
        );
        var cableCandidate = new HidCandidate(
            "g3-cable",
            KeychronProtocol.KeychronVendorId,
            KeychronProtocol.G3CableProductId,
            4,
            "Keychron G3",
            0,
            InputReportLength: 64,
            OutputReportLength: 64,
            UsagePage: KeychronProtocol.VendorUsagePage,
            Usage: KeychronProtocol.VendorUsage
        );

        var transport = new FakeKeychronTransport(
            new Dictionary<string, FakeReportStream>(StringComparer.OrdinalIgnoreCase)
            {
                ["g3-dongle"] = dongleStream,
                ["g3-cable"] = cableStream,
            },
            [dongleCandidate, cableCandidate]
        );
        var refreshes = new RefreshRequests();
        var refreshSignal = new SemaphoreSlim(0);
        refreshes.Requested += (_, _) => refreshSignal.Release();

        using var protocol = new KeychronProtocol(transport, refreshes, null, Serilog.Core.Logger.None);
        var family = new HidFamily([protocol], transport, Serilog.Core.Logger.None);
        var catalog = new DeviceCatalog();
        catalog.Set(
            [
                new BatterySlot(
                    "g3",
                    "Keychron G3",
                    BatterySourceKind.Mouse,
                    DeviceType.Catalog,
                    CatalogDeviceId: "keychron-g3"
                ),
            ]
        );
        var provider = new DeviceFamilyProvider([family], catalog);

        // Both cable and dongle present at startup: cable is chosen and dongle listener is prewarmed.
        var wiredSource = (await provider.DiscoverAsync(CancellationToken.None)).Single();
        var initialWired = await wiredSource.ReadAsync(CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(initialWired.HasValue, Is.False);
            Assert.That(initialWired.IsStale, Is.True);
        }

        cableStream.Push(G3WiredCharging62);
        Assert.That(await refreshSignal.WaitAsync(TimeSpan.FromSeconds(2)), Is.True);
        var charging = await wiredSource.ReadAsync(CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(charging.Percent, Is.EqualTo(62));
            Assert.That(charging.Status, Is.EqualTo(BatteryStatus.Charging));
        }

        // Unplug cable: dongle was already listening so it catches the immediate reconnect push.
        transport.RemoveCandidate("g3-cable");
        cableStream.Disconnect();
        dongleStream.Push(G3Wireless79);
        Assert.That(await refreshSignal.WaitAsync(TimeSpan.FromSeconds(2)), Is.True);

        var wirelessSource = (await provider.DiscoverAsync(CancellationToken.None)).Single();
        var wireless = await wirelessSource.ReadAsync(CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(wireless.Percent, Is.EqualTo(79));
            Assert.That(wireless.Status, Is.EqualTo(BatteryStatus.Discharging));
            Assert.That(dongleStream.WriteCount, Is.EqualTo(0));
            Assert.That(cableStream.WriteCount, Is.EqualTo(0));
        }
    }

    [Test]
    public async Task Remembered_readings_outlive_restarts_and_ignore_damaged_storage()
    {
        var storage = new MemoryStorage();
        using (var before = new KeychronReadingStore(Serilog.Core.Logger.None))
        {
            before.Attach(storage);
            await before.RememberAsync(
                "G6 HE 8K",
                BatteryReading.FromPercent(96, BatteryStatus.Discharging),
                CancellationToken.None
            );
            await before.RememberAsync("G3", BatteryReading.Unavailable, CancellationToken.None);
        }

        using (var after = new KeychronReadingStore(Serilog.Core.Logger.None))
        {
            after.Attach(storage);
            var recalled = await after.RecallAsync("G6 HE 8K", CancellationToken.None);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(recalled?.Percent, Is.EqualTo(96));
                Assert.That(recalled?.Status, Is.EqualTo(BatteryStatus.Discharging));
                Assert.That(await after.RecallAsync("G3", CancellationToken.None), Is.Null);
            }
        }

        storage.Files[KeychronReadingStore.StorageKey] = "not json";
        using (var damaged = new KeychronReadingStore(Serilog.Core.Logger.None))
        {
            damaged.Attach(storage);
            Assert.That(await damaged.RecallAsync("G6 HE 8K", CancellationToken.None), Is.Null);
        }
    }

    [Test]
    public async Task Restored_reading_shows_stale_on_restart_until_a_live_frame_arrives()
    {
        var storage = new MemoryStorage();
        using (var seed = new KeychronReadingStore(Serilog.Core.Logger.None))
        {
            seed.Attach(storage);
            await seed.RememberAsync(
                "G3",
                BatteryReading.FromPercent(82, BatteryStatus.Charging),
                CancellationToken.None
            );
        }

        var stream = new FakeReportStream();
        var transport = new FakeKeychronTransport(
            new Dictionary<string, FakeReportStream>(StringComparer.OrdinalIgnoreCase)
            {
                ["g3-dongle"] = stream,
            },
            [
                new HidCandidate(
                    "g3-dongle",
                    KeychronProtocol.KeychronVendorId,
                    KeychronProtocol.G3DongleProductId,
                    4,
                    "Keychron Ultra-Link 8K",
                    0,
                    InputReportLength: 64,
                    OutputReportLength: 64,
                    UsagePage: KeychronProtocol.VendorUsagePage,
                    Usage: KeychronProtocol.VendorUsage
                ),
            ]
        );
        var refreshes = new RefreshRequests();
        var refreshSignal = new SemaphoreSlim(0);
        refreshes.Requested += (_, _) => refreshSignal.Release();

        using var store = new KeychronReadingStore(Serilog.Core.Logger.None);
        store.Attach(storage);
        using var protocol = new KeychronProtocol(transport, refreshes, store, Serilog.Core.Logger.None);
        var family = new HidFamily([protocol], transport, Serilog.Core.Logger.None);
        var catalog = new DeviceCatalog();
        catalog.Set(
            [
                new BatterySlot(
                    "g3",
                    "Keychron G3",
                    BatterySourceKind.Mouse,
                    DeviceType.Catalog,
                    CatalogDeviceId: "keychron-g3"
                ),
            ]
        );
        var provider = new DeviceFamilyProvider([family], catalog);

        var source = (await provider.DiscoverAsync(CancellationToken.None)).Single();
        var restored = await source.ReadAsync(CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(restored.Percent, Is.EqualTo(82));
            Assert.That(restored.Status, Is.EqualTo(BatteryStatus.Discharging));
            Assert.That(restored.IsStale, Is.True);
        }

        // Registry keeps the stale flag and BatteryTrendTracker ignores cached startup readings.
        var registry = new BatteryRegistry(TimeProvider.System);
        var trend = new BatteryTrendTracker(registry);
        registry.Update(source, restored);
        Assert.That(registry.TryGet("g3", out var staleSnapshot), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(staleSnapshot.IsStale, Is.True);
            Assert.That(trend.GetTrend(staleSnapshot), Is.Null);
        }

        // Live wake packet flips the reading fresh and updates persisted storage.
        stream.Push(G3Wireless79);
        Assert.That(await refreshSignal.WaitAsync(TimeSpan.FromSeconds(2)), Is.True);
        var live = await source.ReadAsync(CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(live.Percent, Is.EqualTo(79));
            Assert.That(live.Status, Is.EqualTo(BatteryStatus.Discharging));
            Assert.That(live.IsStale, Is.False);
            Assert.That(stream.WriteCount, Is.EqualTo(0));
        }

        // Wait briefly for the fire-and-forget write to land, then confirm a fresh store sees 79%.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        BatteryReading? persisted = null;
        while (DateTime.UtcNow < deadline)
        {
            using var check = new KeychronReadingStore(Serilog.Core.Logger.None);
            check.Attach(storage);
            persisted = await check.RecallAsync("G3", CancellationToken.None);
            if (persisted?.Percent == 79)
            {
                break;
            }

            await Task.Delay(25);
        }

        Assert.That(persisted?.Percent, Is.EqualTo(79));

        // Turning the mouse off clears the persisted reading so the next restart stays offline.
        stream.Push(G3Disconnected);
        Assert.That(await refreshSignal.WaitAsync(TimeSpan.FromSeconds(2)), Is.True);
        var offline = await source.ReadAsync(CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(offline.HasValue, Is.False);
            Assert.That(offline.IsStale, Is.True);
        }

        var clearDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        while (DateTime.UtcNow < clearDeadline)
        {
            using var check = new KeychronReadingStore(Serilog.Core.Logger.None);
            check.Attach(storage);
            if (await check.RecallAsync("G3", CancellationToken.None) is null)
            {
                break;
            }

            await Task.Delay(25);
        }

        using var afterRestart = new KeychronReadingStore(Serilog.Core.Logger.None);
        afterRestart.Attach(storage);
        Assert.That(await afterRestart.RecallAsync("G3", CancellationToken.None), Is.Null);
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

    private sealed class FakeReportStream : IReportStream
    {
        private readonly BlockingCollection<byte[]> _reports = new();
        private volatile bool _disconnected;

        public int WriteCount { get; private set; }

        public void Push(byte[] report) => _reports.Add(report);

        public void Disconnect()
        {
            _disconnected = true;
            _reports.CompleteAdding();
        }

        public int OutputReportLength(byte reportId) => KeychronProtocol.FrameLength;

        public void Write(byte[] report) => WriteCount++;

        public byte[]? Read(TimeSpan timeout)
        {
            if (_disconnected)
            {
                throw new IOException("Device disconnected.");
            }

            if (_reports.TryTake(out var report, timeout))
            {
                return report;
            }

            if (_disconnected)
            {
                throw new IOException("Device disconnected.");
            }

            return null;
        }

        public byte[]? GetInputReport(byte reportId) => null;

        public void Dispose() => _reports.Dispose();
    }

    private sealed class FakeKeychronTransport(
        Dictionary<string, FakeReportStream> streams,
        List<HidCandidate> candidates
    ) : IHidTransport
    {
        private readonly Lock _gate = new();

        public void RemoveCandidate(string path)
        {
            lock (_gate)
            {
                candidates.RemoveAll(c => string.Equals(c.Path, path, StringComparison.OrdinalIgnoreCase));
            }
        }

        public IReadOnlyList<HidCandidate> FindCandidates(
            int vendorId,
            int productId,
            int? interfaceNumber,
            int minFeatureReportLength
        )
        {
            lock (_gate)
            {
                return candidates
                    .Where(c => c.VendorId == vendorId && c.ProductId == productId)
                    .ToArray();
            }
        }

        public IReadOnlyList<HidCandidate> ListFeatureReportDevices() => [];

        public IReportStream OpenReportStream(string devicePath) =>
            streams.TryGetValue(devicePath, out var stream)
                ? stream
                : throw new IOException($"Unknown path {devicePath}.");

        public Task<byte[]> ExchangeAsync(
            string devicePath,
            byte[] request,
            Func<byte[], bool> isComplete,
            TimeSpan budget,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        public Task<byte[]> ExchangeReportsAsync(
            string devicePath,
            byte[] request,
            Func<byte[], bool> isComplete,
            TimeSpan budget,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        public Task<byte[]> ExchangeGetInputReportAsync(
            string devicePath,
            byte[] request,
            Func<byte[], bool> isComplete,
            TimeSpan budget,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();
    }
}
