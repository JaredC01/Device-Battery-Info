using DeviceBatteryInfo.ConfigFlow;
using DeviceBatteryInfo.Core;
using DeviceBatteryInfo.Sources.Adb;
using DeviceBatteryInfo.Sources.Bluetooth;
using DeviceBatteryInfo.Sources.Hid;
using DeviceBatteryInfo.Sources.KdeConnect;
using DeviceBatteryInfo.Sources.Keychron;
using DeviceBatteryInfo.Sources.SystemBattery;
using Microsoft.Extensions.DependencyInjection;

namespace DeviceBatteryInfo.Sources;

internal static class BatterySourceRegistration
{
    public static IServiceCollection AddBatterySources(this IServiceCollection services)
    {
        services.AddSingleton<IHidTransport, HidSharpTransport>();
        services.AddSingleton<DeviceAccessProblems>();
        services.AddSingleton<IDeviceDiscovery, SystemDeviceDiscovery>();

        if (OperatingSystem.IsMacOS())
        {
            services.AddSingleton<IBluetoothBatteryReader, MacBluetoothBatteryReader>();
            services.AddSingleton<ISystemPowerReader, MacSystemPowerReader>();
        }
        else if (OperatingSystem.IsLinux())
        {
            services.AddSingleton<IBluetoothBatteryReader, BlueZBatteryReader>();
            services.AddSingleton<ISystemPowerReader, LinuxSystemPowerReader>();
        }
        else if (OperatingSystem.IsWindows())
        {
            services.AddSingleton<IBluetoothBatteryReader, WindowsBluetoothBatteryReader>();
            services.AddSingleton<ISystemPowerReader, WindowsSystemPowerReader>();
        }

        if (OperatingSystem.IsWindows())
        {
            services.AddSingleton<IKdeConnectBrowser, WindowsKdeConnectBrowser>();
        }
        else
        {
            services.AddSingleton<IKdeConnectBrowser, MulticastKdeConnectBrowser>();
        }

        services.AddSingleton<RefreshRequests>();
        services.AddSingleton<KdeConnectResolver>();
        services.AddSingleton<KdeConnectAddressBook>();
        services.AddSingleton<KeychronReadingStore>();
        services.AddSingleton<IKdeConnectPairer, KdeConnectPairer>();

        services.AddSingleton<IBatterySourceProvider, SystemBatterySourceProvider>();
        services.AddSingleton<IBatterySourceProvider, AdbBatterySourceProvider>();
        services.AddSingleton<IBatterySourceProvider, BluetoothBatterySourceProvider>();
        services.AddSingleton<IBatterySourceProvider, KdeConnectBatterySourceProvider>();

        // Families and HID protocols in this assembly register themselves, so adding one needs no wiring.
        AddAll<IDeviceFamily>(services);
        AddAll<HidProtocol>(services);
        services.AddSingleton<DeviceModelCatalog>();
        services.AddSingleton<IBatterySourceProvider, DeviceFamilyProvider>();

        return services;
    }

    private static void AddAll<T>(IServiceCollection services)
    {
        foreach (
            var type in typeof(T)
                .Assembly.GetTypes()
                .Where(t => t is { IsAbstract: false, IsInterface: false } && t.IsAssignableTo(typeof(T)))
        )
        {
            services.AddSingleton(typeof(T), type);
        }
    }
}
