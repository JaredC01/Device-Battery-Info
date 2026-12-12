using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace DeviceBatteryInfo.Sources.KdeConnect;

internal abstract record MdnsRecord(string Name);

internal sealed record MdnsPointer(string Name, string Target) : MdnsRecord(Name);

internal sealed record MdnsService(string Name, string Host, int Port) : MdnsRecord(Name);

internal sealed record MdnsText(string Name, IReadOnlyList<string> Entries) : MdnsRecord(Name);

internal sealed record MdnsAddress(string Name, IPAddress Address) : MdnsRecord(Name);

internal sealed record KdeConnectAnnouncement(
    string DeviceId,
    string Name,
    string Type,
    IReadOnlyList<KdeConnectEndpoint> Endpoints
);

internal interface IKdeConnectBrowser
{
    Task<IReadOnlyList<KdeConnectAnnouncement>> BrowseAsync(
        TimeSpan window,
        CancellationToken cancellationToken
    );
}

internal static class KdeConnectAnnouncements
{
    public const string ServiceName = "_kdeconnect._udp.local";

    // Far more than a home network announces.
    public const int MaxRecords = 4096;

    public static IReadOnlyList<KdeConnectAnnouncement> Assemble(IEnumerable<MdnsRecord> records)
    {
        var all = records.Take(MaxRecords).ToArray();
        var texts = all.OfType<MdnsText>().ToLookup(t => Key(t.Name), StringComparer.OrdinalIgnoreCase);
        var services = all.OfType<MdnsService>()
            .GroupBy(s => Key(s.Name), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var addresses = all.OfType<MdnsAddress>()
            .Where(a => Dialable(a.Address))
            .ToLookup(a => Key(a.Name), StringComparer.OrdinalIgnoreCase);
        var found = new Dictionary<string, KdeConnectAnnouncement>(StringComparer.Ordinal);

        foreach (var instance in all.OfType<MdnsPointer>().Where(p => Same(p.Name, ServiceName)).Select(p => Key(p.Target)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var text = texts[instance]
                .SelectMany(t => t.Entries)
                .Select(e => e.Split('=', 2))
                .Where(kv => kv.Length == 2)
                .GroupBy(kv => kv[0], StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Last()[1], StringComparer.OrdinalIgnoreCase);
            var deviceId = text.GetValueOrDefault("id") is { Length: > 0 } id ? id : instance.Split('.')[0];
            if (found.ContainsKey(deviceId))
            {
                continue;
            }

            if (!services.TryGetValue(instance, out var service))
            {
                continue;
            }

            // The desktop app announces port 0 and listens on its default port.
            var port = service.Port > 0 ? service.Port : KdeConnectProtocol.DefaultPort;
            var endpoints = addresses[Key(service.Host)]
                .OrderBy(a => a.Address.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)
                .Select(a => a.Address.ToString())
                .Distinct(StringComparer.Ordinal)
                .DefaultIfEmpty(service.Host.TrimEnd('.'))
                .Select(host => new KdeConnectEndpoint(host, port))
                .ToArray();

            found[deviceId] = new KdeConnectAnnouncement(
                deviceId,
                text.GetValueOrDefault("name") is { Length: > 0 } name ? name : deviceId,
                text.GetValueOrDefault("type") ?? "",
                endpoints
            );
        }

        return [.. found.Values.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    public static IReadOnlyList<KdeConnectAnnouncement> WithoutThisMachine(
        IEnumerable<KdeConnectAnnouncement> announcements,
        IReadOnlySet<string> ownHosts
    ) =>
        [.. announcements.Where(a => !a.Endpoints.Any(e => ownHosts.Contains(e.Host.TrimEnd('.'))))];

    public static IReadOnlySet<string> OwnHosts()
    {
        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var name = Dns.GetHostName();
            hosts.Add(name);
            hosts.Add(name + ".local");
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                foreach (var address in nic.GetIPProperties().UnicastAddresses)
                {
                    hosts.Add(address.Address.ToString());
                }
            }
        }
        catch (Exception e) when (e is NetworkInformationException or SocketException)
        {
            return hosts;
        }

        return hosts;
    }

    private static bool Same(string a, string b) =>
        string.Equals(Key(a), Key(b), StringComparison.OrdinalIgnoreCase);

    private static string Key(string name) => name.TrimEnd('.');

    // A link-local IPv6 address needs a scope id the announcement does not carry.
    private static bool Dialable(IPAddress address) =>
        address.AddressFamily == AddressFamily.InterNetwork
        || (address.AddressFamily == AddressFamily.InterNetworkV6 && !address.IsIPv6LinkLocal);
}
