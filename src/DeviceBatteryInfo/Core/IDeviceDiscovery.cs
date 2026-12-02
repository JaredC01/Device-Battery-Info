namespace DeviceBatteryInfo.Core;

public interface IDeviceDiscovery
{
    Task<IReadOnlyList<BluetoothDeviceCandidate>> ListBluetoothDevicesAsync(
        CancellationToken cancellationToken
    );

    Task<IReadOnlyList<AndroidDeviceCandidate>> ListAndroidDevicesAsync(
        CancellationToken cancellationToken
    );

    Task<IReadOnlyList<KdeConnectDeviceCandidate>> ListKdeConnectDevicesAsync(
        CancellationToken cancellationToken
    ) => Task.FromResult<IReadOnlyList<KdeConnectDeviceCandidate>>([]);

    // Not used by any picker today; kept for a future "scan for supported devices" step.
    Task<IReadOnlyList<DiscoveredHidDevice>> ListHidDevicesAsync(
        CancellationToken cancellationToken
    );
}

public sealed record DiscoveredHidDevice(
    int VendorId,
    int ProductId,
    int? InterfaceNumber,
    string ProductName
);

public sealed record BluetoothDeviceCandidate(string Name, int? Percent);

// Addresses are host:port, in the order to try them.
public sealed record KdeConnectDeviceCandidate(
    string DeviceId,
    string Name,
    string Type,
    IReadOnlyList<string> Addresses
);

public sealed record AndroidDeviceCandidate(
    string Serial,
    string Model,
    int? Percent,
    bool NeedsAuthorization
);
