using DeviceBatteryInfo.Core;

namespace DeviceBatteryInfo.Sources.Hid;

// List every product id: a wireless mouse has one for its dongle and another for the cable.
internal sealed record HidDeviceInfo(string Name, params int[] ProductIds)
{
    public BatterySourceKind Kind { get; init; } = BatterySourceKind.Mouse;
}

internal enum HidReportKind
{
    // Request and answer share one feature-report call (Razer).
    Feature,

    // Output report out, input reports back, on a vendor usage page (Logitech HID++).
    InputOutput,

    // Output report out, input report fetched with GetInputReport rather than streamed (Rapoo office).
    GetInputReport,
}

internal sealed class HidChannel(
    IHidTransport transport,
    string devicePath,
    int productId,
    HidReportKind kind = HidReportKind.Feature,
    TimeSpan? budget = null
)
{
    public static readonly TimeSpan ReadBudget = TimeSpan.FromMilliseconds(2000);

    // Finding the right interface tries every candidate, so a silent one must not stall the poll for long.
    public static readonly TimeSpan ProbeBudget = TimeSpan.FromMilliseconds(400);

    public int ProductId { get; } = productId;

    public string DevicePath { get; } = devicePath;

    // Returns the first response isComplete accepts. Throws when none does, so the poll keeps
    // the last good value.
    public Task<byte[]> ExchangeAsync(
        byte[] request,
        Func<byte[], bool> isComplete,
        CancellationToken cancellationToken
    ) =>
        kind switch
        {
            HidReportKind.Feature => transport.ExchangeAsync(
                DevicePath,
                request,
                isComplete,
                budget ?? ReadBudget,
                cancellationToken
            ),
            HidReportKind.InputOutput => transport.ExchangeReportsAsync(
                DevicePath,
                request,
                isComplete,
                budget ?? ReadBudget,
                cancellationToken
            ),
            HidReportKind.GetInputReport => transport.ExchangeGetInputReportAsync(
                DevicePath,
                request,
                isComplete,
                budget ?? ReadBudget,
                cancellationToken
            ),
            _ => throw new NotSupportedException($"Unsupported HID report kind: {kind}"),
        };

    public Task<byte[]> GetFeatureAsync(byte reportId, CancellationToken cancellationToken) =>
        transport.GetFeatureAsync(DevicePath, reportId, budget ?? ReadBudget, cancellationToken);

    public IReportStream OpenReportStream() => transport.OpenReportStream(DevicePath);
}

// Subclass it, list the devices and implement ReadAsync. Finding the device is done for you.
internal abstract class HidProtocol(
    string brand,
    int vendorId,
    int reportLength,
    HidReportKind reportKind = HidReportKind.Feature,
    int? usagePage = null,
    int? usage = null
)
{
    public string Brand { get; } = brand;

    public int VendorId { get; } = vendorId;

    // Smallest report length the right interface must support (the output length for InputOutput).
    public int ReportLength { get; } = reportLength;

    public HidReportKind ReportKind { get; } = reportKind;

    // InputOutput only: the vendor usage of the right interface.
    public int? UsagePage { get; } = usagePage;

    public int? Usage { get; } = usage;

    // How long one read (and the interface probe) may wait. Override for a device that only reports
    // on its own schedule, slower than the default budgets.
    public virtual TimeSpan? ReadBudget => null;

    // True when HidFamily should re-resolve a cached path if an earlier ProductId appears for this unit.
    public virtual bool PreferEarlierProductId => false;

    public virtual void OnPathSwitched(string previousPath, string nextPath) { }

    public abstract IReadOnlyList<HidDeviceInfo> Devices { get; }

    // Send the request through the channel and parse the response. Throw when the device does not
    // answer: the same call is used to find the right interface.
    public abstract Task<BatteryReading> ReadAsync(
        HidChannel channel,
        HidDeviceInfo device,
        CancellationToken cancellationToken
    );
}
