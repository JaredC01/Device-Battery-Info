using DeviceBatteryInfo.Core;
using Serilog;

namespace DeviceBatteryInfo.Sources.KdeConnect;

internal sealed class KdeConnectConnection : IAsyncDisposable
{
    private static readonly TimeSpan[] Backoff =
    [
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromSeconds(60),
    ];

    private readonly KdeConnectPairing _pairing;
    private readonly Func<string, CancellationToken, Task<IReadOnlyList<KdeConnectEndpoint>>> _resolve;
    private readonly Action _changed;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _gate = new();
    private Task? _loop;
    private BatteryReading? _reading;
    private string _problem = "not connected yet";

    public KdeConnectConnection(
        KdeConnectPairing pairing,
        Func<string, CancellationToken, Task<IReadOnlyList<KdeConnectEndpoint>>> resolve,
        Action changed,
        ILogger logger
    )
    {
        _pairing = pairing;
        _resolve = resolve;
        _changed = changed;
        _logger = logger.ForContext<KdeConnectConnection>();
    }

    public KdeConnectPairing Pairing => _pairing;

    public void Start() => _loop ??= Task.Run(() => RunAsync(_stop.Token));

    public BatteryReading Read()
    {
        lock (_gate)
        {
            return _reading ?? throw new KdeConnectException($"KDE Connect device {_pairing.DeviceId}: {_problem}.");
        }
    }

    private async Task RunAsync(CancellationToken stop)
    {
        using var identity = KdeConnectIdentity.Import(_pairing.Identity);
        var pinned = Convert.FromBase64String(_pairing.PeerCertificate);
        KdeConnectEndpoint? lastGood = null;
        var failures = 0;

        while (!stop.IsCancellationRequested)
        {
            if (await OpenAsync(identity, pinned, lastGood, stop).ConfigureAwait(false) is not { } link)
            {
                await DelayAsync(Backoff[Math.Min(failures++, Backoff.Length - 1)], stop).ConfigureAwait(false);
                continue;
            }

            failures = 0;
            lastGood = link.Endpoint;
            await using (link.Link.ConfigureAwait(false))
            {
                var unpaired = await PumpAsync(link.Link, stop).ConfigureAwait(false);
                if (unpaired)
                {
                    failures = Backoff.Length - 1;
                }
            }

            await DelayAsync(Backoff[0], stop).ConfigureAwait(false);
        }
    }

    private async Task<(KdeConnectLink Link, KdeConnectEndpoint Endpoint)?> OpenAsync(
        KdeConnectIdentity identity,
        byte[] pinned,
        KdeConnectEndpoint? lastGood,
        CancellationToken stop
    )
    {
        IReadOnlyList<KdeConnectEndpoint> endpoints;
        try
        {
            endpoints = _pairing.Host is { Length: > 0 } host
                ? [ParseHost(host)]
                : [.. (lastGood is null ? [] : new[] { lastGood }), .. await _resolve(_pairing.DeviceId, stop).ConfigureAwait(false)];
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            SetProblem($"could not search the network ({exception.Message})");
            return null;
        }

        if (endpoints.Count == 0)
        {
            SetProblem("not found on the network");
            return null;
        }

        foreach (var endpoint in endpoints.Distinct())
        {
            try
            {
                var link = await KdeConnectLink
                    .ConnectAsync(endpoint, identity, _pairing.DeviceId, pinned, stop)
                    .ConfigureAwait(false);
                _logger.Information("KDE Connect device {DeviceId} connected at {Endpoint}.", _pairing.DeviceId, endpoint);
                return (link, endpoint);
            }
            catch (KdeConnectException exception)
            {
                SetProblem(exception.Message);
            }
        }

        return null;
    }

    // True when the device dropped the pairing, which needs the user to pair again.
    private async Task<bool> PumpAsync(KdeConnectLink link, CancellationToken stop)
    {
        try
        {
            await link.SendAsync(KdeConnectProtocol.BatteryRequest(), stop).ConfigureAwait(false);
            while (await link.ReadAsync(stop).ConfigureAwait(false) is { } packet)
            {
                if (KdeConnectProtocol.ParseBattery(packet) is { } reading)
                {
                    lock (_gate)
                    {
                        _reading = reading;
                    }

                    _changed();
                }
                else if (KdeConnectProtocol.ParsePairAnswer(packet) == false)
                {
                    _logger.Warning(
                        "KDE Connect device {DeviceId} is no longer paired with Macro Deck; edit the device to pair it again.",
                        _pairing.DeviceId
                    );
                    SetProblem("no longer paired, edit the device to pair it again");
                    return true;
                }
            }

            SetProblem("the device closed the connection");
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !stop.IsCancellationRequested)
        {
            SetProblem($"connection lost ({exception.Message})");
        }

        return false;
    }

    private void SetProblem(string problem)
    {
        bool hadReading;
        lock (_gate)
        {
            hadReading = _reading is not null;
            _reading = null;
            _problem = problem;
        }

        if (hadReading)
        {
            _changed();
        }
    }

    internal static KdeConnectEndpoint ParseHost(string host)
    {
        var trimmed = host.Trim();
        var colon = trimmed.LastIndexOf(':');
        return colon > 0 && trimmed.IndexOf(':') == colon && int.TryParse(trimmed[(colon + 1)..], out var port)
            ? new KdeConnectEndpoint(trimmed[..colon], port)
            : new KdeConnectEndpoint(trimmed, KdeConnectProtocol.DefaultPort);
    }

    private static async Task DelayAsync(TimeSpan delay, CancellationToken stop)
    {
        try
        {
            await Task.Delay(delay, stop).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        if (_loop is not null)
        {
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
        }

        _stop.Dispose();
    }
}
