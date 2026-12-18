using System.Text.Json;
using DeviceBatteryInfo.Core;
using MacroDeck.Sdk.Storage;
using Serilog;

namespace DeviceBatteryInfo.Sources.Keychron;

public sealed class KeychronReadingStore(ILogger logger) : IDisposable
{
    internal const string StorageKey = "keychron-readings";

    private readonly ILogger _logger = logger.ForContext<KeychronReadingStore>();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Dictionary<string, StoredReading> _readings = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _forgotten = new(StringComparer.OrdinalIgnoreCase);
    private IIntegrationStorage? _storage;
    private bool _loaded;

    // A development run has no storage; readings then live only in memory.
    internal void Attach(IIntegrationStorage storage)
    {
        _storage = storage is UnavailableIntegrationStorage ? null : storage;
        _loaded = false;
        if (_storage is null)
        {
            _logger.Debug("No integration storage; Keychron readings are kept in memory only.");
        }
    }

    internal void Detach() => _storage = null;

    public void Dispose() => _gate.Dispose();

    internal async Task<BatteryReading?> RecallAsync(
        string modelName,
        CancellationToken cancellationToken
    )
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await LoadAsync(cancellationToken).ConfigureAwait(false);
            return _readings.TryGetValue(modelName, out var stored) ? stored.ToReading() : null;
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task RememberAsync(
        string modelName,
        BatteryReading reading,
        CancellationToken cancellationToken
    )
    {
        if (reading.Percent is not ({ } percent and >= 1 and <= 100))
        {
            return;
        }

        var next = new StoredReading(percent, reading.Status.ToString());
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await LoadAsync(cancellationToken).ConfigureAwait(false);
            _forgotten.Remove(modelName);
            if (_readings.TryGetValue(modelName, out var known) && known == next)
            {
                return;
            }

            _readings[modelName] = next;
            await WriteAsync(modelName, "store", cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task ForgetAsync(string modelName, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await LoadAsync(cancellationToken).ConfigureAwait(false);
            _forgotten.Add(modelName);
            if (!_readings.Remove(modelName))
            {
                return;
            }

            await WriteAsync(modelName, "clear", cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task WriteAsync(
        string modelName,
        string action,
        CancellationToken cancellationToken
    )
    {
        if (_storage is not { } storage)
        {
            return;
        }

        try
        {
            await storage
                .WriteAsync(
                    StorageKey,
                    JsonSerializer.Serialize(_readings),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.Warning(
                exception,
                "Could not {Action} the stored battery reading of Keychron {Model}.",
                action,
                modelName
            );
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
            var result = await storage
                .ReadAsync(StorageKey, IsValid, cancellationToken)
                .ConfigureAwait(false);
            if (
                result.Status == IntegrationStorageReadStatus.Found
                && Parse(result.Content) is { } stored
            )
            {
                foreach (var model in _forgotten)
                {
                    stored.Remove(model);
                }

                foreach (var (model, reading) in _readings)
                {
                    stored[model] = reading;
                }

                _readings = stored;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.Warning(exception, "Could not read the stored Keychron battery readings.");
        }
    }

    private static bool IsValid(string content) => Parse(content) is not null;

    private static Dictionary<string, StoredReading>? Parse(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return null;
        }

        try
        {
            if (JsonSerializer.Deserialize<Dictionary<string, StoredReading>>(content) is not { } map)
            {
                return null;
            }

            var parsed = new Dictionary<string, StoredReading>(StringComparer.OrdinalIgnoreCase);
            foreach (var (model, entry) in map)
            {
                if (entry.ToReading() is not null)
                {
                    parsed[model] = entry;
                }
            }

            return parsed;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record StoredReading(int Percent, string Status)
    {
        public BatteryReading? ToReading()
        {
            if (Percent is < 1 or > 100)
            {
                return null;
            }

            var status = Enum.TryParse<BatteryStatus>(Status, ignoreCase: true, out var parsed)
                ? parsed
                : BatteryStatus.Unknown;
            return BatteryReading.FromPercent(Percent, status);
        }
    }
}
