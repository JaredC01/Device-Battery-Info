using System.Collections.Concurrent;
using DeviceBatteryInfo.Core;
using DeviceBatteryInfo.HostBatteries;
using DeviceBatteryInfo.Sources;
using DeviceBatteryInfo.Sources.Hid;
using DeviceBatteryInfo.Sources.KdeConnect;
using DeviceBatteryInfo.Sources.Keychron;
using MacroDeck.Plugin.Testing.Fakes;
using MacroDeck.Sdk.Storage;
using Microsoft.Extensions.Options;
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
    private static readonly byte[] UnrelatedReport = Convert.FromHexString("B6E40701000000000000");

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
    public async Task Passive_listener_waits_offline_then_updates_and_dims_last_level_on_sleep()
    {
        var stream = new FakeReportStream();
        var transport = new FakeKeychronTransport(
            new Dictionary<string, FakeReportStream>(StringComparer.OrdinalIgnoreCase)
            {
                ["g6-dongle"] = stream,
            },
            [G6Candidate("g6-dongle")]
        );
        var refreshes = new RefreshRequests();
        var refreshSignal = new SemaphoreSlim(0);
        refreshes.Requested += (_, _) => refreshSignal.Release();

        using var protocol = new KeychronProtocol(transport, refreshes, null, Serilog.Core.Logger.None);
        var provider = CreateProvider(protocol, transport, G6Slot("g6"));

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

        stream.Push(G6HeDisconnected);
        Assert.That(await refreshSignal.WaitAsync(TimeSpan.FromSeconds(2)), Is.True);
        var asleep = await source.ReadAsync(CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(asleep.Percent, Is.EqualTo(99));
            Assert.That(asleep.Status, Is.EqualTo(BatteryStatus.Discharging));
            Assert.That(asleep.IsStale, Is.True);
        }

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
        var transport = new FakeKeychronTransport(
            new Dictionary<string, FakeReportStream>(StringComparer.OrdinalIgnoreCase)
            {
                ["g3-dongle"] = dongleStream,
                ["g3-cable"] = cableStream,
            },
            [G3DongleCandidate("g3-dongle"), G3CableCandidate("g3-cable")]
        );
        var refreshes = new RefreshRequests();
        var refreshSignal = new SemaphoreSlim(0);
        refreshes.Requested += (_, _) => refreshSignal.Release();

        using var protocol = new KeychronProtocol(transport, refreshes, null, Serilog.Core.Logger.None);
        var provider = CreateProvider(protocol, transport, G3Slot("g3"));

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

    [TestCase(false)]
    [TestCase(true)]
    public async Task G3_switches_wireless_to_cable_and_back_without_exposing_obsolete_wireless_reading(
        bool sendDongleDisconnectOnPlugIn
    )
    {
        var time = new TestTimeProvider();
        var dongleStream = new FakeReportStream();
        var cableStream = new FakeReportStream();
        var cableCandidate = G3CableCandidate("g3-cable");
        var transport = new FakeKeychronTransport(
            new Dictionary<string, FakeReportStream>(StringComparer.OrdinalIgnoreCase)
            {
                ["g3-dongle"] = dongleStream,
                ["g3-cable"] = cableStream,
            },
            [G3DongleCandidate("g3-dongle")]
        );
        var refreshes = new RefreshRequests();
        var refreshSignal = new SemaphoreSlim(0);
        refreshes.Requested += (_, _) => refreshSignal.Release();

        using var protocol = new KeychronProtocol(
            transport,
            refreshes,
            null,
            Serilog.Core.Logger.None,
            time
        );
        var provider = CreateProvider(protocol, transport, G3Slot("g3"));

        var wirelessSource = (await provider.DiscoverAsync(CancellationToken.None)).Single();
        dongleStream.Push(G3Wireless79);
        Assert.That(await refreshSignal.WaitAsync(TimeSpan.FromSeconds(2)), Is.True);
        var initialWireless = await wirelessSource.ReadAsync(CancellationToken.None);
        Assert.That(initialWireless.Percent, Is.EqualTo(79));

        if (sendDongleDisconnectOnPlugIn)
        {
            dongleStream.Push(G3Disconnected);
            Assert.That(await refreshSignal.WaitAsync(TimeSpan.FromSeconds(2)), Is.True);
        }

        // Plug in cable: HidFamily re-resolves to the higher-priority cable candidate without throwing.
        time.Advance(TimeSpan.FromSeconds(5));
        transport.AddCandidate(cableCandidate);
        var wiredSource = (await provider.DiscoverAsync(CancellationToken.None)).Single();
        cableStream.Push(G3WiredCharging62);
        Assert.That(await refreshSignal.WaitAsync(TimeSpan.FromSeconds(2)), Is.True);
        var charging = await wiredSource.ReadAsync(CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(charging.Percent, Is.EqualTo(62));
            Assert.That(charging.Status, Is.EqualTo(BatteryStatus.Charging));
            Assert.That(charging.IsStale, Is.False);
        }

        // Unplug before the receiver pushes a reconnect frame: pre-cable 79% must stay dimmed, not live.
        transport.RemoveCandidate("g3-cable");
        cableStream.Disconnect();
        var wirelessAgain = (await provider.DiscoverAsync(CancellationToken.None)).Single();
        var beforeReconnect = await wirelessAgain.ReadAsync(CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(beforeReconnect.Percent, Is.EqualTo(79));
            Assert.That(beforeReconnect.IsStale, Is.True);
        }

        time.Advance(TimeSpan.FromSeconds(2));
        dongleStream.Push(G3Wireless77);
        Assert.That(await refreshSignal.WaitAsync(TimeSpan.FromSeconds(2)), Is.True);
        var afterReconnect = await wirelessAgain.ReadAsync(CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(afterReconnect.Percent, Is.EqualTo(77));
            Assert.That(afterReconnect.Status, Is.EqualTo(BatteryStatus.Discharging));
            Assert.That(afterReconnect.IsStale, Is.False);
        }
    }

    [Test]
    public async Task Two_G3_units_do_not_loop_or_invalidate_each_other_when_one_is_wired_and_one_is_wireless()
    {
        var cablePath = @"\\?\hid#vid_3434&pid_d06e&mi_04#8&aaaa&0&0000#{4d1e55b2}";
        var donglePath = @"\\?\hid#vid_3434&pid_d028&mi_04#8&bbbb&0&0000#{4d1e55b2}";
        var cableStream = new FakeReportStream();
        var dongleStream = new FakeReportStream();
        var transport = new FakeKeychronTransport(
            new Dictionary<string, FakeReportStream>(StringComparer.OrdinalIgnoreCase)
            {
                [cablePath] = cableStream,
                [donglePath] = dongleStream,
            },
            [G3DongleCandidate(donglePath)]
        );
        var refreshes = new RefreshRequests();
        var refreshSignal = new SemaphoreSlim(0);
        var refreshCount = 0;
        refreshes.Requested += (_, _) =>
        {
            Interlocked.Increment(ref refreshCount);
            refreshSignal.Release();
        };

        using var protocol = new KeychronProtocol(transport, refreshes, null, Serilog.Core.Logger.None);
        var provider = CreateProvider(protocol, transport, G3Slot("g3-desk"), G3Slot("g3-travel"));

        var initialSources = await provider.DiscoverAsync(CancellationToken.None);
        Assert.That(initialSources, Has.Count.EqualTo(1));
        dongleStream.Push(G3Wireless79);
        Assert.That(await refreshSignal.WaitAsync(TimeSpan.FromSeconds(2)), Is.True);
        var mouseALive = await initialSources[0].ReadAsync(CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(mouseALive.Percent, Is.EqualTo(79));
            Assert.That(mouseALive.IsStale, Is.False);
        }

        // Plugging in a second G3 on cable must neither trigger a refresh loop nor mark mouse A stale.
        transport.AddCandidate(G3CableCandidate(cablePath));
        var bothSources = await provider.DiscoverAsync(CancellationToken.None);
        Assert.That(bothSources, Has.Count.EqualTo(2));
        cableStream.Push(G3WiredCharging62);
        Assert.That(await refreshSignal.WaitAsync(TimeSpan.FromSeconds(2)), Is.True);

        var readings = new List<BatteryReading>();
        foreach (var source in bothSources)
        {
            readings.Add(await source.ReadAsync(CancellationToken.None));
        }

        var wirelessAfter = readings.Single(r => r.Status == BatteryStatus.Discharging);
        var wiredAfter = readings.Single(r => r.Status == BatteryStatus.Charging);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(wirelessAfter.Percent, Is.EqualTo(79));
            Assert.That(wirelessAfter.IsStale, Is.False);
            Assert.That(wiredAfter.Percent, Is.EqualTo(62));
            Assert.That(wiredAfter.IsStale, Is.False);
            Assert.That(Volatile.Read(ref refreshCount), Is.EqualTo(2));
        }
    }

    [Test]
    public async Task Idle_listener_stops_even_under_continuous_unrelated_reports_and_restarts_if_readded()
    {
        var time = new TestTimeProvider();
        var firstStream = new FakeReportStream();
        var secondStream = new FakeReportStream();
        var secondOpened = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var openCount = 0;
        var transport = new FakeKeychronTransport(
            new Dictionary<string, FakeReportStream>(StringComparer.OrdinalIgnoreCase),
            [G6Candidate("g6-dongle")],
            _ =>
            {
                if (Interlocked.Increment(ref openCount) == 1)
                {
                    return firstStream;
                }

                secondOpened.TrySetResult();
                return secondStream;
            }
        );

        using var protocol = new KeychronProtocol(
            transport,
            null,
            null,
            Serilog.Core.Logger.None,
            time
        );
        var provider = CreateProvider(protocol, transport, G6Slot("g6"));

        var source = (await provider.DiscoverAsync(CancellationToken.None)).Single();
        _ = await source.ReadAsync(CancellationToken.None);
        Assert.That(firstStream.Disposed.IsCompleted, Is.False);

        time.Advance(KeychronProtocol.ListenerIdleTimeout + TimeSpan.FromSeconds(1));
        firstStream.Push(UnrelatedReport);
        var completed = await Task.WhenAny(firstStream.Disposed, Task.Delay(TimeSpan.FromSeconds(3)));
        Assert.That(completed, Is.SameAs(firstStream.Disposed));

        _ = await source.ReadAsync(CancellationToken.None);
        var reopened = await Task.WhenAny(secondOpened.Task, Task.Delay(TimeSpan.FromSeconds(3)));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reopened, Is.SameAs(secondOpened.Task));
            Assert.That(Volatile.Read(ref openCount), Is.EqualTo(2));
            Assert.That(secondStream.Disposed.IsCompleted, Is.False);
        }
    }

    [Test]
    public async Task Remembered_readings_persist_after_late_attach_and_retry_failed_writes()
    {
        var storage = new MemoryStorage { FailWrites = true };
        using (var store = new KeychronReadingStore(Serilog.Core.Logger.None))
        {
            await store.RememberAsync(
                "G6 HE 8K",
                BatteryReading.FromPercent(96, BatteryStatus.Discharging),
                CancellationToken.None
            );
            await store.RememberAsync("G3", BatteryReading.Unavailable, CancellationToken.None);

            // Attaching storage after a reading was already learned must still flush it once writes succeed.
            store.Attach(storage);
            await store.RememberAsync(
                "G6 HE 8K",
                BatteryReading.FromPercent(96, BatteryStatus.Discharging),
                CancellationToken.None
            );
            Assert.That(storage.Files, Is.Empty);

            storage.FailWrites = false;
            await store.RememberAsync(
                "G6 HE 8K",
                BatteryReading.FromPercent(96, BatteryStatus.Discharging),
                CancellationToken.None
            );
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
    public async Task Protocol_flushes_late_attached_and_recovered_writes_on_next_poll_without_percent_change()
    {
        var storage = new MemoryStorage { FailWrites = true };
        var stream = new FakeReportStream();
        var transport = new FakeKeychronTransport(
            new Dictionary<string, FakeReportStream>(StringComparer.OrdinalIgnoreCase)
            {
                ["g3-dongle"] = stream,
            },
            [G3DongleCandidate("g3-dongle")]
        );
        var refreshes = new RefreshRequests();
        var refreshSignal = new SemaphoreSlim(0);
        refreshes.Requested += (_, _) => refreshSignal.Release();

        using var store = new KeychronReadingStore(Serilog.Core.Logger.None);
        using var protocol = new KeychronProtocol(transport, refreshes, store, Serilog.Core.Logger.None);
        var provider = CreateProvider(protocol, transport, G3Slot("g3"));

        var source = (await provider.DiscoverAsync(CancellationToken.None)).Single();
        stream.Push(G3Wireless79);
        Assert.That(await refreshSignal.WaitAsync(TimeSpan.FromSeconds(2)), Is.True);
        var live = await source.ReadAsync(CancellationToken.None);
        Assert.That(live.Percent, Is.EqualTo(79));

        // Attach failing storage after the reading was learned, then recover writes and poll again.
        store.Attach(storage);
        _ = await source.ReadAsync(CancellationToken.None);
        Assert.That(storage.Files, Is.Empty);

        storage.FailWrites = false;
        _ = await source.ReadAsync(CancellationToken.None);

        using var check = new KeychronReadingStore(Serilog.Core.Logger.None);
        check.Attach(storage);
        var persisted = await check.RecallAsync("G3", CancellationToken.None);
        Assert.That(persisted?.Percent, Is.EqualTo(79));
    }

    [Test]
    public async Task Disposing_store_completes_queued_operations_without_throwing()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockingStorage = new BlockingReadStorage(entered, release);

        var store = new KeychronReadingStore(Serilog.Core.Logger.None);
        store.Attach(blockingStorage);

        var first = store.RecallAsync("G3", CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var queued = store.RecallAsync("G6 HE 8K", CancellationToken.None);
        var disposeTask = Task.Run(() => store.Dispose());

        release.SetResult();
        await Task.WhenAll(first, queued, disposeTask).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.That(await queued, Is.Null);
    }

    [Test]
    public async Task Restored_reading_stays_stale_across_failures_trends_and_events_until_live_frame_arrives()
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
            [G3DongleCandidate("g3-dongle")]
        );
        var refreshes = new RefreshRequests();
        var refreshSignal = new SemaphoreSlim(0);
        refreshes.Requested += (_, _) => refreshSignal.Release();

        using var store = new KeychronReadingStore(Serilog.Core.Logger.None);
        store.Attach(storage);
        using var protocol = new KeychronProtocol(transport, refreshes, store, Serilog.Core.Logger.None);
        var provider = CreateProvider(protocol, transport, G3Slot("g3"));

        var source = (await provider.DiscoverAsync(CancellationToken.None)).Single();
        var restored = await source.ReadAsync(CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(restored.Percent, Is.EqualTo(82));
            Assert.That(restored.Status, Is.EqualTo(BatteryStatus.Discharging));
            Assert.That(restored.IsStale, Is.True);
        }

        var time = new TestTimeProvider();
        var registry = new BatteryRegistry(time);
        var trend = new BatteryTrendTracker(registry);
        registry.Update(source, restored);
        registry.RecordFailure(source, staleAfter: 3);
        Assert.That(registry.TryGet("g3", out var afterFailure), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(afterFailure.IsStale, Is.True);
            Assert.That(trend.GetTrend(afterFailure), Is.Null);
        }

        // Build live trend history, then go stale and verify GetTrend withholds the stale snapshot.
        registry.Update(source, BatteryReading.FromPercent(90, BatteryStatus.Discharging));
        time.Advance(TimeSpan.FromMinutes(10));
        registry.Update(source, BatteryReading.FromPercent(80, BatteryStatus.Discharging));
        time.Advance(TimeSpan.FromMinutes(50));
        registry.Update(
            source,
            BatteryReading.FromPercent(80, BatteryStatus.Discharging) with { IsStale = true }
        );
        Assert.That(registry.TryGet("g3", out var staleWithHistory), Is.True);
        Assert.That(trend.GetTrend(staleWithHistory), Is.Null);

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

        stream.Push(G3Disconnected);
        Assert.That(await refreshSignal.WaitAsync(TimeSpan.FromSeconds(2)), Is.True);
        var asleep = await source.ReadAsync(CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(asleep.Percent, Is.EqualTo(79));
            Assert.That(asleep.Status, Is.EqualTo(BatteryStatus.Discharging));
            Assert.That(asleep.IsStale, Is.True);
        }

        using var afterRestart = new KeychronReadingStore(Serilog.Core.Logger.None);
        afterRestart.Attach(storage);
        var stillPersisted = await afterRestart.RecallAsync("G3", CancellationToken.None);
        Assert.That(stillPersisted?.Percent, Is.EqualTo(79));
    }

    [Test]
    public async Task Stale_intermediate_readings_preserve_charging_stopped_and_suppress_duplicate_battery_low()
    {
        var time = new TestTimeProvider();
        var catalog = new DeviceCatalog();
        var registry = new BatteryRegistry(time);
        var polling = new BatteryPollingService(
            Array.Empty<IBatterySourceProvider>(),
            registry,
            new ChargingInference(registry, time),
            new StaticOptionsMonitor<BatteryPluginOptions>(new BatteryPluginOptions()),
            new RefreshRequests(),
            Serilog.Core.Logger.None
        );
        using var keychronStore = new KeychronReadingStore(Serilog.Core.Logger.None);
        var integration = new BatteryIntegration(
            polling,
            registry,
            new BatteryTrendTracker(registry),
            catalog,
            TestModels.Catalog(),
            new NoDiscovery(),
            new FakeKdeConnectPairer(),
            new DeviceAccessProblems(),
            new HostBatteryPublisher(catalog, registry, Serilog.Core.Logger.None),
            new KdeConnectAddressBook(Serilog.Core.Logger.None),
            keychronStore,
            Serilog.Core.Logger.None
        );

        var context = new FakeIntegrationContext();
        await integration.InitializeAsync(context);

        var g3 = new StubBatterySource("g3", "Keychron G3");
        registry.Update(g3, BatteryReading.FromPercent(82, BatteryStatus.Charging));
        registry.Update(
            g3,
            BatteryReading.FromPercent(82, BatteryStatus.Discharging) with { IsStale = true }
        );
        registry.Update(g3, BatteryReading.FromPercent(79, BatteryStatus.Discharging));

        var g6 = new StubBatterySource("g6", "Keychron G6 HE 8K");
        registry.Update(
            g6,
            BatteryReading.FromPercent(16, BatteryStatus.Discharging) with { IsStale = true }
        );
        registry.Update(g6, BatteryReading.FromPercent(15, BatteryStatus.Discharging));

        var events = context.Events.Published.Select(e => e.EventId).ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(events, Does.Contain(BatteryIntegration.ChargingStartedEventId));
            Assert.That(events, Does.Contain(BatteryIntegration.ChargingStoppedEventId));
            Assert.That(events, Does.Not.Contain(BatteryIntegration.BatteryLowEventId));
        }

        await integration.ShutdownAsync();
    }

    private static DeviceFamilyProvider CreateProvider(
        KeychronProtocol protocol,
        IHidTransport transport,
        params BatterySlot[] slots
    )
    {
        var family = new HidFamily([protocol], transport, Serilog.Core.Logger.None);
        var catalog = new DeviceCatalog();
        catalog.Set(slots);
        return new DeviceFamilyProvider([family], catalog);
    }

    private static BatterySlot G6Slot(string id) =>
        new(
            id,
            "Keychron G6 HE 8K",
            BatterySourceKind.Mouse,
            DeviceType.Catalog,
            CatalogDeviceId: "keychron-g6-he-8k"
        );

    private static BatterySlot G3Slot(string id) =>
        new(
            id,
            "Keychron G3",
            BatterySourceKind.Mouse,
            DeviceType.Catalog,
            CatalogDeviceId: "keychron-g3"
        );

    private static HidCandidate G6Candidate(string path) =>
        new(
            path,
            KeychronProtocol.KeychronVendorId,
            KeychronProtocol.G6HeDongleProductId,
            1,
            "Keychron TurboLink 8K",
            0,
            InputReportLength: 64,
            OutputReportLength: 64,
            UsagePage: KeychronProtocol.VendorUsagePage,
            Usage: KeychronProtocol.VendorUsage
        );

    private static HidCandidate G3DongleCandidate(string path) =>
        new(
            path,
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

    private static HidCandidate G3CableCandidate(string path) =>
        new(
            path,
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

    private sealed class MemoryStorage : IIntegrationStorage
    {
        public Dictionary<string, string> Files { get; } = [];

        public bool FailWrites { get; set; }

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
            if (FailWrites)
            {
                throw new IOException("Simulated write failure.");
            }

            Files[key] = content;
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string key, CancellationToken cancellationToken)
        {
            Files.Remove(key);
            return Task.CompletedTask;
        }
    }

    private sealed class BlockingReadStorage(
        TaskCompletionSource entered,
        TaskCompletionSource release
    ) : IIntegrationStorage
    {
        public async Task<IntegrationStorageReadResult> ReadAsync(
            string key,
            Func<string, bool>? isValid,
            CancellationToken cancellationToken
        )
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return IntegrationStorageReadResult.Missing;
        }

        public Task WriteAsync(string key, string content, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task DeleteAsync(string key, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class TestTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;

        public T Get(string? name) => value;

        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private sealed class NoDiscovery : IDeviceDiscovery
    {
        public Task<IReadOnlyList<BluetoothDeviceCandidate>> ListBluetoothDevicesAsync(
            CancellationToken cancellationToken
        ) => Task.FromResult<IReadOnlyList<BluetoothDeviceCandidate>>([]);

        public Task<IReadOnlyList<AndroidDeviceCandidate>> ListAndroidDevicesAsync(
            CancellationToken cancellationToken
        ) => Task.FromResult<IReadOnlyList<AndroidDeviceCandidate>>([]);

        public Task<IReadOnlyList<DiscoveredHidDevice>> ListHidDevicesAsync(
            CancellationToken cancellationToken
        ) => Task.FromResult<IReadOnlyList<DiscoveredHidDevice>>([]);
    }

    private sealed class StubBatterySource(string id, string name) : IBatterySource
    {
        public string Id => id;

        public string DisplayName => name;

        public BatterySourceKind Kind => BatterySourceKind.Mouse;

        public ValueTask<BatteryReading> ReadAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(BatteryReading.Unavailable);
    }

    private sealed class FakeReportStream : IReportStream
    {
        private readonly BlockingCollection<byte[]> _reports = new();
        private readonly TaskCompletionSource _disposed = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private volatile bool _disconnected;

        public int WriteCount { get; private set; }

        public Task Disposed => _disposed.Task;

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

        public void Dispose()
        {
            _reports.Dispose();
            _disposed.TrySetResult();
        }
    }

    private sealed class FakeKeychronTransport(
        Dictionary<string, FakeReportStream> streams,
        List<HidCandidate> candidates,
        Func<string, IReportStream>? streamFactory = null
    ) : IHidTransport
    {
        private readonly Lock _gate = new();

        public void AddCandidate(HidCandidate candidate)
        {
            lock (_gate)
            {
                candidates.Add(candidate);
            }
        }

        public void RemoveCandidate(string path)
        {
            lock (_gate)
            {
                candidates.RemoveAll(c =>
                    string.Equals(c.Path, path, StringComparison.OrdinalIgnoreCase)
                );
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
            streamFactory is not null
                ? streamFactory(devicePath)
                : streams.TryGetValue(devicePath, out var stream)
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
