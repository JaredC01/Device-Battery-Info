using System.Collections.Concurrent;
using DeviceBatteryInfo.Core;
using DeviceBatteryInfo.Sources.Hid;
using Serilog;

namespace DeviceBatteryInfo.Sources.Keychron;

// Passive listener for Keychron 8K mice on vendor collection FFC1:0001 (report 0xB6).
// Never writes to the device, so a sleeping mouse is never woken.
internal sealed class KeychronProtocol : HidProtocol, IDisposable
{
    internal const int FrameLength = 64;
    internal const int KeychronVendorId = 0x3434;
    internal const int VendorUsagePage = 0xFFC1;
    internal const int VendorUsage = 0x0001;

    internal const int G6HeDongleProductId = 0xD05A;
    internal const int G3DongleProductId = 0xD028;
    internal const int G3CableProductId = 0xD06E;

    private const byte StatusReportId = 0xB6;
    private const byte StatusOpcode = 0xE2;
    private const byte LinkWired = 0x00;
    private const byte LinkWireless = 0x01;
    private const byte WirelessConnected = 0x01;
    private const byte ChargeDischarging = 0x00;
    private const byte ChargeCharging = 0x03;

    // A listener whose path stops being polled (for example after removing the mouse) exits on its own.
    internal static readonly TimeSpan ListenerIdleTimeout = TimeSpan.FromMinutes(2);

    private static readonly TimeSpan ReadSlice = TimeSpan.FromMilliseconds(250);
    private static readonly BatteryReading OfflineReading = BatteryReading.Unavailable with
    {
        IsStale = true,
    };

    private readonly IHidTransport? _transport;
    private readonly RefreshRequests? _refreshRequests;
    private readonly KeychronReadingStore? _readings;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Lock _lifecycleGate = new();
    private readonly Dictionary<string, PathListener> _listeners = new(
        StringComparer.OrdinalIgnoreCase
    );
    private readonly ConcurrentDictionary<Task, byte> _pendingWrites = new();
    private bool _disposed;

    internal KeychronProtocol()
        : this(null, null, null, null, null) { }

    public KeychronProtocol(
        IHidTransport? transport,
        RefreshRequests? refreshRequests,
        KeychronReadingStore? readings,
        ILogger? logger
    )
        : this(transport, refreshRequests, readings, logger, null) { }

    internal KeychronProtocol(
        IHidTransport? transport,
        RefreshRequests? refreshRequests,
        KeychronReadingStore? readings,
        ILogger? logger,
        TimeProvider? time
    )
        : base(
            "Keychron",
            vendorId: KeychronVendorId,
            reportLength: FrameLength,
            HidReportKind.InputOutput,
            usagePage: VendorUsagePage,
            usage: VendorUsage
        )
    {
        _transport = transport;
        _refreshRequests = refreshRequests;
        _readings = readings;
        _time = time ?? TimeProvider.System;
        _logger = (logger ?? Serilog.Core.Logger.None).ForContext<KeychronProtocol>();
    }

    public override bool PreferEarlierProductId => true;

    // Cable before dongle on the G3 so wired charging takes priority when both are plugged in.
    // The G6 HE 8K uses a swappable battery, never charges over cable, and sends no reports wired.
    public override IReadOnlyList<HidDeviceInfo> Devices { get; } =
    [
        new("G6 HE 8K", G6HeDongleProductId),
        new("G3", G3CableProductId, G3DongleProductId),
    ];

    public override async Task<BatteryReading> ReadAsync(
        HidChannel channel,
        HidDeviceInfo device,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        var listener = EnsureListener(
            channel.DevicePath,
            channel.ProductId,
            device.Name,
            channel.OpenReportStream
        );

        // Keep the G3 receiver listening while wired so unplugging catches its single reconnect push.
        if (channel.ProductId == G3CableProductId)
        {
            PrewarmDongleListeners(device);
        }

        if (_readings is { HasPendingWrite: true })
        {
            await _readings.FlushIfPendingAsync(cancellationToken).ConfigureAwait(false);
        }

        var (live, disconnected) = listener.Snapshot();
        if (live is not null)
        {
            return disconnected ? live with { IsStale = true } : live;
        }

        if (
            _readings is not null
            && await _readings.RecallAsync(device.Name, cancellationToken).ConfigureAwait(false)
                is { } cached
        )
        {
            var status =
                channel.ProductId != G3CableProductId && cached.Status == BatteryStatus.Charging
                    ? BatteryStatus.Discharging
                    : cached.Status;
            return cached with { Status = status, IsStale = true };
        }

        return OfflineReading;
    }

    internal static bool IsStatusReport(ReadOnlySpan<byte> report) =>
        report.Length >= 6 && report[0] == StatusReportId && report[1] == StatusOpcode;

    internal static KeychronStatus? TryParseStatus(ReadOnlySpan<byte> report)
    {
        if (!IsStatusReport(report))
        {
            return null;
        }

        var link = report[2];
        var connection = report[3];
        var chargeState = report[4];
        var level = report[5];

        if (link == LinkWireless)
        {
            if (connection != WirelessConnected)
            {
                return KeychronStatus.Disconnected;
            }

            // The TurboLink 8K receiver emits a zero-level frame ~200 ms before the real reading on wake.
            if (level is 0 or > 100)
            {
                return null;
            }

            return chargeState switch
            {
                ChargeDischarging => KeychronStatus.FromReading(
                    BatteryReading.FromPercent(level, BatteryStatus.Discharging)
                ),
                ChargeCharging => KeychronStatus.FromReading(
                    BatteryReading.FromPercent(
                        level,
                        level >= 100 ? BatteryStatus.Full : BatteryStatus.Charging
                    )
                ),
                _ => null,
            };
        }

        if (link == LinkWired)
        {
            if (chargeState != ChargeCharging)
            {
                return null;
            }

            if (level == 0)
            {
                return KeychronStatus.FromReading(
                    new BatteryReading { Status = BatteryStatus.Charging }
                );
            }

            if (level > 100)
            {
                return null;
            }

            return KeychronStatus.FromReading(
                BatteryReading.FromPercent(
                    level,
                    level >= 100 ? BatteryStatus.Full : BatteryStatus.Charging
                )
            );
        }

        return null;
    }

    public override void OnPathSwitched(string previousPath, string nextPath)
    {
        PathListener? previous;
        lock (_lifecycleGate)
        {
            _listeners.TryGetValue(previousPath, out previous);
        }

        previous?.MarkStale();
    }

    public void Dispose()
    {
        PathListener[] active;
        lock (_lifecycleGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            active = [.. _listeners.Values];
            _listeners.Clear();
        }

        foreach (var listener in active)
        {
            listener.Dispose();
        }

        var tasks = active.Select(l => l.Completion).Concat(_pendingWrites.Keys).ToArray();
        if (tasks.Length > 0)
        {
            try
            {
                Task.WhenAll(tasks).Wait(TimeSpan.FromSeconds(1));
            }
            catch (AggregateException) { }
        }
    }

    private PathListener EnsureListener(
        string devicePath,
        int productId,
        string modelName,
        Func<IReportStream> openStream
    )
    {
        PathListener created;
        lock (_lifecycleGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_listeners.TryGetValue(devicePath, out var existing) && existing.TryTouch())
            {
                return existing;
            }

            created = new PathListener(
                devicePath,
                productId,
                modelName,
                openStream,
                _time,
                OnStatusChanged,
                OnListenerEnded,
                _logger
            );
            _listeners[devicePath] = created;
            created.Start();
        }

        return created;
    }

    private void PrewarmDongleListeners(HidDeviceInfo device)
    {
        if (_transport is null)
        {
            return;
        }

        foreach (
            var candidate in _transport
                .FindCandidates(VendorId, G3DongleProductId, interfaceNumber: null, 0)
                .Where(MatchesVendorInterface)
        )
        {
            var path = candidate.Path;
            _ = EnsureListener(
                path,
                candidate.ProductId,
                device.Name,
                () => _transport.OpenReportStream(path)
            );
        }
    }

    private bool MatchesVendorInterface(HidCandidate candidate) =>
        !candidate.CouldNotOpen
        && candidate.OutputReportLength >= ReportLength
        && candidate.HasUsage(UsagePage, Usage);

    private void OnStatusChanged(string modelName, BatteryReading? reading)
    {
        lock (_lifecycleGate)
        {
            if (_disposed)
            {
                return;
            }

            if (reading is not null && _readings is { } store)
            {
                var task = RememberQuietlyAsync(store, modelName, reading);
                _pendingWrites[task] = 0;
                _ = task.ContinueWith(
                    t => _pendingWrites.TryRemove(t, out _),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default
                );
            }
        }

        _refreshRequests?.Request();
    }

    private static async Task RememberQuietlyAsync(
        KeychronReadingStore store,
        string modelName,
        BatteryReading reading
    )
    {
        try
        {
            await store.RememberAsync(modelName, reading, CancellationToken.None).ConfigureAwait(false);
        }
        catch (ObjectDisposedException) { }
    }

    private void OnListenerEnded(string devicePath, PathListener listener)
    {
        lock (_lifecycleGate)
        {
            if (
                _listeners.TryGetValue(devicePath, out var current)
                && ReferenceEquals(current, listener)
            )
            {
                _listeners.Remove(devicePath);
            }
        }
    }

    private sealed class PathListener : IDisposable
    {
        private readonly string _devicePath;
        private readonly int _productId;
        private readonly string _modelName;
        private readonly Func<IReportStream> _openStream;
        private readonly TimeProvider _time;
        private readonly Action<string, BatteryReading?> _onStatusChanged;
        private readonly Action<string, PathListener> _onEnded;
        private readonly ILogger _logger;
        private readonly Lock _stateGate = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly CancellationToken _stopToken;
        private readonly TaskCompletionSource _completed = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private BatteryReading? _lastReading;
        private bool _isDisconnected;
        private bool _retired;
        private long _lastTouchedTicks;
        private int _started;

        public PathListener(
            string devicePath,
            int productId,
            string modelName,
            Func<IReportStream> openStream,
            TimeProvider time,
            Action<string, BatteryReading?> onStatusChanged,
            Action<string, PathListener> onEnded,
            ILogger logger
        )
        {
            _devicePath = devicePath;
            _productId = productId;
            _modelName = modelName;
            _openStream = openStream;
            _time = time;
            _onStatusChanged = onStatusChanged;
            _onEnded = onEnded;
            _logger = logger;
            _stopToken = _cts.Token;
            _lastTouchedTicks = time.GetUtcNow().UtcTicks;
        }

        public Task Completion => _completed.Task;

        public (BatteryReading? Reading, bool IsDisconnected) Snapshot()
        {
            lock (_stateGate)
            {
                return (_lastReading, _isDisconnected);
            }
        }

        public bool TryTouch()
        {
            lock (_stateGate)
            {
                if (_retired)
                {
                    return false;
                }

                _lastTouchedTicks = _time.GetUtcNow().UtcTicks;
                return true;
            }
        }

        public void MarkStale()
        {
            lock (_stateGate)
            {
                if (_lastReading is not null)
                {
                    _isDisconnected = true;
                }
            }
        }

        public void Start()
        {
            if (Interlocked.Exchange(ref _started, 1) == 0)
            {
                _ = Task.Factory.StartNew(
                    RunLoop,
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default
                );
            }
        }

        private void RunLoop()
        {
            IReportStream? stream = null;
            try
            {
                if (_stopToken.IsCancellationRequested)
                {
                    return;
                }

                stream = _openStream();
                _logger.Information(
                    "Listening for battery updates from Keychron {Model} ({ProductId:X4}); "
                        + "level will appear on the next wake, reconnect or change.",
                    _modelName,
                    _productId
                );

                while (!_stopToken.IsCancellationRequested)
                {
                    var report = stream.Read(ReadSlice);
                    if (report is not null && TryParseStatus(report) is { } status)
                    {
                        Apply(status);
                    }

                    if (TryRetireIfIdle())
                    {
                        break;
                    }
                }
            }
            catch (OperationCanceledException) when (_stopToken.IsCancellationRequested) { }
            catch (ObjectDisposedException) when (_stopToken.IsCancellationRequested) { }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.Debug(
                    exception,
                    "Keychron passive listener on {Model} ({ProductId:X4}) stopped.",
                    _modelName,
                    _productId
                );
            }
            finally
            {
                lock (_stateGate)
                {
                    _retired = true;
                }

                try
                {
                    stream?.Dispose();
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    _logger.Debug(
                        exception,
                        "Disposing Keychron stream on {Model} ({ProductId:X4}) failed.",
                        _modelName,
                        _productId
                    );
                }

                _onEnded(_devicePath, this);
                _cts.Dispose();
                _completed.TrySetResult();
            }
        }

        private bool TryRetireIfIdle()
        {
            lock (_stateGate)
            {
                if (_retired)
                {
                    return true;
                }

                if (_time.GetUtcNow().UtcTicks - _lastTouchedTicks >= ListenerIdleTimeout.Ticks)
                {
                    _retired = true;
                    return true;
                }

                return false;
            }
        }

        private void Apply(KeychronStatus status)
        {
            bool changed;
            lock (_stateGate)
            {
                if (_retired)
                {
                    return;
                }

                if (status.IsDisconnected)
                {
                    changed = !_isDisconnected;
                    _isDisconnected = true;
                }
                else
                {
                    changed = _isDisconnected || _lastReading != status.Reading;
                    _isDisconnected = false;
                    _lastReading = status.Reading;
                }
            }

            if (changed)
            {
                _onStatusChanged(_modelName, status.IsDisconnected ? null : status.Reading);
            }
        }

            public void Dispose()
        {
            lock (_stateGate)
            {
                _retired = true;
            }

            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException) { }

            if (Volatile.Read(ref _started) == 0)
            {
                _cts.Dispose();
                _completed.TrySetResult();
            }
        }
    }
}

internal readonly record struct KeychronStatus(BatteryReading? Reading, bool IsDisconnected)
{
    public static KeychronStatus Disconnected => new(null, true);

    public static KeychronStatus FromReading(BatteryReading reading) => new(reading, false);
}
