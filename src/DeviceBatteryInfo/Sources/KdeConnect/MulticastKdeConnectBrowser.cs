using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Serilog;

namespace DeviceBatteryInfo.Sources.KdeConnect;

internal sealed class MulticastKdeConnectBrowser(ILogger logger) : IKdeConnectBrowser
{
    private static readonly IPAddress Group = IPAddress.Parse("224.0.0.251");
    private const int Port = 5353;

    private readonly ILogger _logger = logger.ForContext<MulticastKdeConnectBrowser>();

    public async Task<IReadOnlyList<KdeConnectAnnouncement>> BrowseAsync(
        TimeSpan window,
        CancellationToken cancellationToken
    )
    {
        using var socket = Open();
        var query = MdnsMessage.Query(KdeConnectAnnouncements.ServiceName);
        foreach (var address in LocalAddresses())
        {
            try
            {
                socket.SetSocketOption(
                    SocketOptionLevel.IP,
                    SocketOptionName.MulticastInterface,
                    BitConverter.ToInt32(address.GetAddressBytes())
                );
                await socket.SendToAsync(query, new IPEndPoint(Group, Port), cancellationToken).ConfigureAwait(false);
            }
            catch (SocketException exception)
            {
                _logger.Debug("Could not query mDNS on {Address}: {Error}", address, exception.SocketErrorCode);
            }
        }

        var records = new List<MdnsRecord>();
        var buffer = new byte[9000];
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(window);
        try
        {
            while (records.Count < KdeConnectAnnouncements.MaxRecords)
            {
                var received = await socket
                    .ReceiveFromAsync(buffer, new IPEndPoint(IPAddress.Any, 0), deadline.Token)
                    .ConfigureAwait(false);
                var sender = (received.RemoteEndPoint as IPEndPoint)?.Address;
                records.AddRange(MdnsMessage.Parse(buffer.AsSpan(0, received.ReceivedBytes), sender));
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }

        return KdeConnectAnnouncements.Assemble(records);
    }

    // Answers are multicast to 5353, so share that port with the system responder.
    private Socket Open()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            socket.Bind(new IPEndPoint(IPAddress.Any, Port));
            foreach (var address in LocalAddresses())
            {
                try
                {
                    socket.SetSocketOption(
                        SocketOptionLevel.IP,
                        SocketOptionName.AddMembership,
                        new MulticastOption(Group, address)
                    );
                }
                catch (SocketException exception)
                {
                    _logger.Debug("Could not join mDNS on {Address}: {Error}", address, exception.SocketErrorCode);
                }
            }

            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static IEnumerable<IPAddress> LocalAddresses() =>
        NetworkInterface
            .GetAllNetworkInterfaces()
            .Where(n =>
                n.OperationalStatus == OperationalStatus.Up
                && n.NetworkInterfaceType != NetworkInterfaceType.Loopback
                && n.SupportsMulticast
            )
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address)
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork);
}
