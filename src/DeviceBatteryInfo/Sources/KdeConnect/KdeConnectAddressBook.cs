using System.Text.Json;
using MacroDeck.Sdk.Storage;
using Serilog;

namespace DeviceBatteryInfo.Sources.KdeConnect;

// A locked phone ignores mDNS but still accepts a connection at its last address.
public sealed class KdeConnectAddressBook(ILogger logger) : IDisposable
{
    internal const string StorageKey = "kde-connect-addresses";

    private readonly ILogger _logger = logger.ForContext<KdeConnectAddressBook>();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Dictionary<string, string> _addresses = new(StringComparer.Ordinal);
    private IIntegrationStorage? _storage;
    private bool _loaded;

    // A development run has no storage; addresses then live only in memory.
    internal void Attach(IIntegrationStorage storage)
    {
        _storage = storage is UnavailableIntegrationStorage ? null : storage;
        _loaded = false;
        if (_storage is null)
        {
            _logger.Debug("No integration storage; KDE Connect addresses are kept in memory only.");
        }
    }

    internal void Detach() => _storage = null;

    public void Dispose() => _gate.Dispose();

    internal async Task<KdeConnectEndpoint?> RecallAsync(string deviceId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await LoadAsync(cancellationToken).ConfigureAwait(false);
            return _addresses.TryGetValue(deviceId, out var address)
                ? KdeConnectConnection.ParseHost(address)
                : null;
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task RememberAsync(string deviceId, KdeConnectEndpoint endpoint, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await LoadAsync(cancellationToken).ConfigureAwait(false);
            var address = endpoint.ToString();
            if (_addresses.TryGetValue(deviceId, out var known) && known == address)
            {
                return;
            }

            _addresses[deviceId] = address;
            if (_storage is { } storage)
            {
                try
                {
                    await storage
                        .WriteAsync(StorageKey, JsonSerializer.Serialize(_addresses), cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    _logger.Warning(exception, "Could not store the address of KDE Connect device {DeviceId}.", deviceId);
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    // What this run already learned is newer than what is stored.
    private async Task LoadAsync(CancellationToken cancellationToken)
    {
        if (_loaded || _storage is not { } storage)
        {
            return;
        }

        _loaded = true;
        try
        {
            var result = await storage.ReadAsync(StorageKey, IsValid, cancellationToken).ConfigureAwait(false);
            if (result.Status == IntegrationStorageReadStatus.Found && Parse(result.Content) is { } stored)
            {
                foreach (var (deviceId, address) in _addresses)
                {
                    stored[deviceId] = address;
                }

                _addresses = stored;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.Warning(exception, "Could not read the stored KDE Connect addresses.");
        }
    }

    private static bool IsValid(string content) => Parse(content) is not null;

    private static Dictionary<string, string>? Parse(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(content) is { } map
                ? new Dictionary<string, string>(map, StringComparer.Ordinal)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
