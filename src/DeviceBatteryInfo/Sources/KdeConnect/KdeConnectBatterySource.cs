using DeviceBatteryInfo.Core;
using Serilog;

namespace DeviceBatteryInfo.Sources.KdeConnect;

internal sealed class KdeConnectBatterySource(BatterySlot slot, KdeConnectConnection connection)
    : IBatterySource
{
    public string Id { get; } = slot.Id;

    public string DisplayName { get; } = slot.DisplayName;

    public BatterySourceKind Kind { get; } = slot.Kind;

    internal KdeConnectConnection Connection { get; } = connection;

    public ValueTask<BatteryReading> ReadAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult(Connection.Read());
}

internal sealed class KdeConnectBatterySourceProvider(
    DeviceCatalog catalog,
    KdeConnectResolver resolver,
    RefreshRequests refreshRequests,
    KdeConnectAddressBook addresses,
    TimeProvider time,
    ILogger logger
) : IBatterySourceProvider, IAsyncDisposable, IDisposable
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, KdeConnectConnection> _connections = new(StringComparer.Ordinal);
    private bool _disposed;

    public ValueTask<IReadOnlyList<IBatterySource>> DiscoverAsync(CancellationToken cancellationToken)
    {
        var slots = catalog.Devices.Where(d => d.Type == DeviceType.KdeConnect && d.KdeConnect is not null).ToArray();
        var retired = new List<KdeConnectConnection>();
        var sources = new List<IBatterySource>(slots.Length);

        lock (_gate)
        {
            if (_disposed)
            {
                return ValueTask.FromResult<IReadOnlyList<IBatterySource>>([]);
            }

            foreach (var id in _connections.Keys.Where(id => slots.All(s => s.Id != id)).ToArray())
            {
                retired.Add(_connections[id]);
                _connections.Remove(id);
            }

            foreach (var slot in slots)
            {
                if (!_connections.TryGetValue(slot.Id, out var connection) || connection.Pairing != slot.KdeConnect)
                {
                    if (connection is not null)
                    {
                        retired.Add(connection);
                    }

                    connection = new KdeConnectConnection(slot.KdeConnect!, resolver.ResolveAsync, refreshRequests.Request, logger, time, addresses);
                    _connections[slot.Id] = connection;
                    connection.Start();
                }

                sources.Add(new KdeConnectBatterySource(slot, connection));
            }
        }

        foreach (var connection in retired)
        {
            _ = connection.DisposeAsync().AsTask();
        }

        return ValueTask.FromResult<IReadOnlyList<IBatterySource>>(sources);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var connection in TakeAll())
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        foreach (var connection in TakeAll())
        {
            _ = connection.DisposeAsync().AsTask();
        }
    }

    private KdeConnectConnection[] TakeAll()
    {
        lock (_gate)
        {
            _disposed = true;
            KdeConnectConnection[] connections = [.. _connections.Values];
            _connections.Clear();
            return connections;
        }
    }
}
