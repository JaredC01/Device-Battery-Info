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

    private static readonly TimeSpan ReadSlice = TimeSpan.FromMilliseconds(250);
    private static readonly BatteryReading OfflineReading = BatteryReading.Unavailable with
    {
        IsStale = true,
    };

    private readonly IHidTransport? _transport;
    private readonly RefreshRequests? _refreshRequests;
    private readonly KeychronReadingStore? _readings;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<string, PathListener> _listeners = new(
        StringComparer.OrdinalIgnoreCase
    );
    private volatile bool _disposed;

    internal KeychronProtocol()
        : this(null, null, null, null) { }

    public KeychronProtocol(
        IHidTransport? transport,
        RefreshRequests? refreshRequests,
        KeychronReadingStore? readings,
        ILogger? logger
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
        _logger = (logger ?? Serilog.Core.Logger.None).ForContext<KeychronProtocol>();
    }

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
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        var listener = EnsureListener(channel.DevicePath, channel.ProductId, device.Name, channel.OpenReportStream);

        // Keep the G3 receiver listening while wired so unplugging catches its single reconnect push.
        if (channel.ProductId == G3CableProductId)
        {
            PrewarmDongleListeners(device);
        }

        if (listener.IsDisconnected)
        {
            return OfflineReading;
        }

        if (listener.LastReading is { } live)
        {
            return live;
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
                return KeychronStatus.FromReading(new BatteryReading { Status = BatteryStatus.Charging });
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

    public void Dispose()
    {
        _disposed = true;
        foreach (var path in _listeners.Keys.ToArray())
        {
            if (_listeners.TryRemove(path, out var listener))
            {
                listener.Dispose();
            }
        }
    }

    private PathListener EnsureListener(
        string devicePath,
        int productId,
        string modelName,
        Func<IReportStream> openStream
    )
    {
        if (_listeners.TryGetValue(devicePath, out var existing) && !existing.HasEnded)
        {
            return existing;
        }

        var created = new PathListener(
            devicePath,
            productId,
            modelName,
            openStream,
            OnStatusChanged,
            OnListenerEnded,
            _logger
        );

        var active = _listeners.AddOrUpdate(
            devicePath,
            created,
            (_, current) => current.HasEnded ? created : current
        );
        if (ReferenceEquals(active, created))
        {
            created.Start();
        }
        else
        {
            created.Dispose();
        }

        return active;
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
                .Where(c =>
                    !c.CouldNotOpen
                    && c.OutputReportLength >= ReportLength
                    && c.HasUsage(UsagePage, Usage)
                )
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

    private void OnStatusChanged(string modelName, BatteryReading? reading)
    {
        if (_disposed)
        {
            return;
        }

        if (_readings is { } store)
        {
            _ = PersistQuietlyAsync(store, modelName, reading);
        }

        _refreshRequests?.Request();
    }

    private static async Task PersistQuietlyAsync(
        KeychronReadingStore store,
        string modelName,
        BatteryReading? reading
    )
    {
        try
        {
            if (reading is not null)
            {
                await store.RememberAsync(modelName, reading, CancellationToken.None).ConfigureAwait(false);
            }
            else
            {
                await store.ForgetAsync(modelName, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (ObjectDisposedException) { }
    }

    private void OnListenerEnded(string devicePath, PathListener listener) =>
        _listeners.TryRemove(new KeyValuePair<string, PathListener>(devicePath, listener));

    private sealed class PathListener : IDisposable
    {
        private readonly string _devicePath;
        private readonly int _productId;
        private readonly string _modelName;
        private readonly Func<IReportStream> _openStream;
        private readonly Action<string, BatteryReading?> _onStatusChanged;
        private readonly Action<string, PathListener> _onEnded;
        private readonly ILogger _logger;
        private readonly Lock _stateGate = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly CancellationToken _stopToken;
        private BatteryReading? _lastReading;
        private bool _isDisconnected;
        private int _started;
        private volatile bool _ended;

        public PathListener(
            string devicePath,
            int productId,
            string modelName,
            Func<IReportStream> openStream,
            Action<string, BatteryReading?> onStatusChanged,
            Action<string, PathListener> onEnded,
            ILogger logger
        )
        {
            _devicePath = devicePath;
            _productId = productId;
            _modelName = modelName;
            _openStream = openStream;
            _onStatusChanged = onStatusChanged;
            _onEnded = onEnded;
            _logger = logger;
            _stopToken = _cts.Token;
        }

        public BatteryReading? LastReading
        {
            get
            {
                lock (_stateGate)
                {
                    return _lastReading;
                }
            }
        }

        public bool IsDisconnected
        {
            get
            {
                lock (_stateGate)
                {
                    return _isDisconnected;
                }
            }
        }

        public bool HasEnded => _ended;

        public void Start()
        {
            if (Interlocked.Exchange(ref _started, 1) == 0)
            {
                _ = Task.Run(RunLoop, CancellationToken.None);
            }
        }

        private void RunLoop()
        {
            IReportStream? stream = null;
            try
            {
                stream = _openStream();
                _logger.Information(
                    "Listening for battery updates from Keychron {Model} ({ProductId:X4}); level will appear on the next wake, reconnect or change.",
                    _modelName,
                    _productId
                );

                while (!_stopToken.IsCancellationRequested)
                {
                    var report = stream.Read(ReadSlice);
                    if (report is null)
                    {
                        continue;
                    }

                    if (TryParseStatus(report) is { } status)
                    {
                        Apply(status);
                    }
                }
            }
            catch (OperationCanceledException) when (_stopToken.IsCancellationRequested)
            {
                // Normal shutdown.
            }
            catch (ObjectDisposedException) when (_stopToken.IsCancellationRequested)
            {
                // Normal shutdown.
            }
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
                _ended = true;
                stream?.Dispose();
                _onEnded(_devicePath, this);
                _cts.Dispose();
            }
        }

        private void Apply(KeychronStatus status)
        {
            bool changed;
            lock (_stateGate)
            {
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
            _ended = true;
            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException) { }

            if (Volatile.Read(ref _started) == 0)
            {
                _cts.Dispose();
            }
        }
    }
}

internal readonly record struct KeychronStatus(BatteryReading? Reading, bool IsDisconnected)
{
    public static KeychronStatus Disconnected => new(null, true);

    public static KeychronStatus FromReading(BatteryReading reading) => new(reading, false);
}
