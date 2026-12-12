using DeviceBatteryInfo.Core;
using DeviceBatteryInfo.Sources.Bluetooth;
using DeviceBatteryInfo.Sources.Hid;
using DeviceBatteryInfo.Sources.KdeConnect;
using MacroDeck.Sdk.Android;

namespace DeviceBatteryInfo.ConfigFlow;

internal sealed class SystemDeviceDiscovery(
    IHidTransport hidTransport,
    IBluetoothBatteryReader bluetoothReader,
    IAndroidDeviceManager android,
    IKdeConnectBrowser kdeConnectBrowser
) : IDeviceDiscovery
{
    private static readonly TimeSpan KdeConnectBrowseWindow = TimeSpan.FromSeconds(3);

    public async Task<IReadOnlyList<KdeConnectDeviceCandidate>> ListKdeConnectDevicesAsync(
        CancellationToken cancellationToken
    )
    {
        var found = await kdeConnectBrowser.BrowseAsync(KdeConnectBrowseWindow, cancellationToken);
        return KdeConnectAnnouncements
            .WithoutThisMachine(found, KdeConnectAnnouncements.OwnHosts())
            .Select(a => new KdeConnectDeviceCandidate(
                a.DeviceId,
                a.Name,
                a.Type,
                [.. a.Endpoints.Select(e => e.ToString())]
            ))
            .ToArray();
    }

    public async Task<IReadOnlyList<BluetoothDeviceCandidate>> ListBluetoothDevicesAsync(
        CancellationToken cancellationToken
    )
    {
        var devices = await bluetoothReader.ListDevicesAsync(cancellationToken);
        return devices
            .Select(d => new BluetoothDeviceCandidate(
                d.Name,
                BluetoothBatteryParser.ParsePercent(d.RawBattery)
            ))
            .ToArray();
    }

    public async Task<IReadOnlyList<AndroidDeviceCandidate>> ListAndroidDevicesAsync(
        CancellationToken cancellationToken
    )
    {
        if (android.Access != AndroidDeviceAccess.Available)
        {
            return [];
        }

        var candidates = new List<AndroidDeviceCandidate>();
        foreach (var device in android.Devices)
        {
            candidates.Add(
                new AndroidDeviceCandidate(
                    device.Serial,
                    string.IsNullOrWhiteSpace(device.Info.Model)
                        ? device.Serial
                        : device.Info.Model,
                    await ReadPercentAsync(device, cancellationToken),
                    device.State == AndroidDeviceState.Unauthorized
                )
            );
        }

        return candidates;
    }

    private static async Task<int?> ReadPercentAsync(
        IAndroidDevice device,
        CancellationToken cancellationToken
    )
    {
        if (device.State != AndroidDeviceState.Online)
        {
            return null;
        }

        try
        {
            var battery = await device.GetBatteryStateAsync(cancellationToken);
            return Math.Clamp(battery.Level, 0, 100);
        }
        catch (AndroidDeviceException)
        {
            return null;
        }
    }

    public Task<IReadOnlyList<DiscoveredHidDevice>> ListHidDevicesAsync(
        CancellationToken cancellationToken
    ) =>
        // HidSharp opens every device to read its report descriptor, which can block.
        // Keep it off the caller's thread.
        Task.Run<IReadOnlyList<DiscoveredHidDevice>>(
            () =>
                hidTransport
                    .ListFeatureReportDevices()
                    .Select(c => new DiscoveredHidDevice(
                        c.VendorId,
                        c.ProductId,
                        c.InterfaceNumber,
                        c.ProductName
                    ))
                    .ToArray(),
            cancellationToken
        );
}
