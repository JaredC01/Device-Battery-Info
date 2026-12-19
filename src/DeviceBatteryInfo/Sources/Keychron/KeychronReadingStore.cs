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
    private Dictionary<string, StoredReading> _persisted = new(StringComparer.OrdinalIgnoreCase);
    private IIntegrationStorage? _storage;
    private bool _loaded;
    private bool _disposed;
    private bool _hasPendingWrite;

    internal bool HasPendingWrite => Volatile.Read(ref _hasPendingWrite);

    // A development run has no storage; readings then live only in memory.
    internal void Attach(IIntegrationStorage storage)
    {
        _gate.Wait();
        try
        {
            if (_disposed)
            {
                return;
            }

            _storage = storage is UnavailableIntegrationStorage ? null : storage;
            _loaded = false;
            _persisted.Clear();
            Volatile.Write(ref _hasPendingWrite, _storage is not null && _readings.Count > 0);
            if (_storage is null)
            {
                _logger.Debug("No integration storage; Keychron readings are kept in memory only.");
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    internal void Detach()
    {
        _gate.Wait();
        try
        {
            if (_disposed)
            {
                return;
            }

            _storage = null;
            _loaded = false;
            _persisted.Clear();
            Volatile.Write(ref _hasPendingWrite, false);
        }
        finally
        {
            _gate.Release();
        }
    }

    // Retain the managed semaphore (no WaitHandle is ever allocated) so queued waiters never fault.
    public void Dispose()
    {
        _gate.Wait();
        try
        {
            _disposed = true;
            _storage = null;
            Volatile.Write(ref _hasPendingWrite, false);
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task<BatteryReading?> RecallAsync(
        string modelName,
        CancellationToken cancellationToken
    )
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return null;
            }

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
            if (_disposed)
            {
                return;
            }

            await LoadAsync(cancellationToken).ConfigureAwait(false);
            _readings[modelName] = next;
            if (_storage is null)
            {
                return;
            }

            if (_persisted.TryGetValue(modelName, out var written) && written == next && !HasPendingWrite)
            {
                return;
            }

            await FlushAsync(modelName, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task FlushIfPendingAsync(CancellationToken cancellationToken)
    {
        if (!HasPendingWrite)
        {
            return;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed || _storage is null)
            {
                return;
            }

            await LoadAsync(cancellationToken).ConfigureAwait(false);
            if (HasPendingWrite)
            {
                await FlushAsync("cached", cancellationToken).ConfigureAwait(false);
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
        var hasDirtyInMemory = _readings.Count > 0;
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
                _persisted = new Dictionary<string, StoredReading>(
                    stored,
                    StringComparer.OrdinalIgnoreCase
                );
                hasDirtyInMemory = false;
                foreach (var (model, reading) in _readings)
                {
                    if (!_persisted.TryGetValue(model, out var disk) || disk != reading)
                    {
                        hasDirtyInMemory = true;
                    }

                    stored[model] = reading;
                }

                _readings = stored;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.Warning(exception, "Could not read the stored Keychron battery readings.");
        }

        if (hasDirtyInMemory)
        {
            Volatile.Write(ref _hasPendingWrite, true);
            await FlushAsync("cached", cancellationToken).ConfigureAwait(false);
        }
        else
        {
            Volatile.Write(ref _hasPendingWrite, false);
        }
    }

    private async Task FlushAsync(string modelName, CancellationToken cancellationToken)
    {
        if (_storage is not { } storage)
        {
            return;
        }

        var snapshot = new Dictionary<string, StoredReading>(
            _readings,
            StringComparer.OrdinalIgnoreCase
        );
        try
        {
            await storage
                .WriteAsync(StorageKey, JsonSerializer.Serialize(snapshot), cancellationToken)
                .ConfigureAwait(false);
            _persisted = snapshot;
            Volatile.Write(ref _hasPendingWrite, false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Volatile.Write(ref _hasPendingWrite, true);
            _logger.Warning(
                exception,
                "Could not store the battery reading of Keychron {Model}.",
                modelName
            );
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
