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

    // The phone only pushes changes, so the last value has to outlive a reconnect.
    internal static readonly TimeSpan KeepThroughDrop = TimeSpan.FromMinutes(5);

    private readonly KdeConnectPairing _pairing;
    private readonly Func<string, CancellationToken, Task<IReadOnlyList<KdeConnectEndpoint>>> _resolve;
    private readonly Action _changed;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly KdeConnectAddressBook? _addresses;
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _gate = new();
    private Task? _loop;
    private BatteryReading? _reading;
    private DateTimeOffset? _droppedAt;
    private string _problem = "not connected yet";

    public KdeConnectConnection(
        KdeConnectPairing pairing,
        Func<string, CancellationToken, Task<IReadOnlyList<KdeConnectEndpoint>>> resolve,
        Action changed,
        ILogger logger,
        TimeProvider? time = null,
        KdeConnectAddressBook? addresses = null
    )
    {
        _pairing = pairing;
        _resolve = resolve;
        _changed = changed;
        _logger = logger.ForContext<KdeConnectConnection>();
        _time = time ?? TimeProvider.System;
        _addresses = addresses;
    }

    public KdeConnectPairing Pairing => _pairing;

    public void Start() => _loop ??= Task.Run(() => RunAsync(_stop.Token));

    public BatteryReading Read()
    {
        lock (_gate)
        {
            if (_reading is { } reading && (_droppedAt is not { } since || _time.GetUtcNow() - since < KeepThroughDrop))
            {
                return reading;
            }

            throw new KdeConnectException($"KDE Connect device {_pairing.DeviceId}: {_problem}.");
        }
    }

    private async Task RunAsync(CancellationToken stop)
    {
        using var identity = KdeConnectIdentity.Import(_pairing.Identity);
        var pinned = Convert.FromBase64String(_pairing.PeerCertificate);
        var failures = 0;

        while (!stop.IsCancellationRequested)
        {
            if (await OpenAsync(identity, pinned, stop).ConfigureAwait(false) is not { } link)
            {
                await DelayAsync(Backoff[Math.Min(failures++, Backoff.Length - 1)], stop).ConfigureAwait(false);
                continue;
            }

            failures = 0;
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
        CancellationToken stop
    )
    {
        if (_pairing.Host is { Length: > 0 } host)
        {
            return await TryAsync(ParseHost(host)).ConfigureAwait(false);
        }

        // A locked phone ignores mDNS but still accepts a connection.
        var remembered = _addresses is null
            ? null
            : await _addresses.RecallAsync(_pairing.DeviceId, stop).ConfigureAwait(false);
        if (remembered is not null && await TryAsync(remembered).ConfigureAwait(false) is { } direct)
        {
            return direct;
        }

        IReadOnlyList<KdeConnectEndpoint> found;
        try
        {
            found = await _resolve(_pairing.DeviceId, stop).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            SetProblem($"could not search the network ({exception.Message})");
            return null;
        }

        var endpoints = found.Distinct().Where(e => e != remembered).ToArray();
        if (endpoints.Length == 0)
        {
            if (remembered is null)
            {
                SetProblem("not found on the network");
            }

            return null;
        }

        foreach (var endpoint in endpoints)
        {
            if (await TryAsync(endpoint).ConfigureAwait(false) is { } link)
            {
                if (_addresses is not null)
                {
                    await _addresses.RememberAsync(_pairing.DeviceId, endpoint, stop).ConfigureAwait(false);
                }

                return link;
            }
        }

        return null;

        async Task<(KdeConnectLink Link, KdeConnectEndpoint Endpoint)?> TryAsync(KdeConnectEndpoint endpoint)
        {
            try
            {
                var link = await KdeConnectLink
                    .ConnectAsync(endpoint, identity, _pairing.DeviceId, pinned, stop)
                    .ConfigureAwait(false);
                _logger.Information("KDE Connect device {DeviceId} connected at {Endpoint}.", _pairing.DeviceId, endpoint);
                lock (_gate)
                {
                    _droppedAt = null;
                }

                return (link, endpoint);
            }
            catch (KdeConnectException exception)
            {
                SetProblem(exception.Message);
                return null;
            }
        }
    }

    // True when the device dropped the pairing.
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
                    SetProblem("no longer paired, edit the device to pair it again", forget: true);
                    return true;
                }
            }

            SetProblem("the device closed the connection");
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !stop.IsCancellationRequested)
        {
            SetProblem($"connection lost ({exception.Message})");
        }

        if (!stop.IsCancellationRequested)
        {
            _logger.Information("KDE Connect device {DeviceId} disconnected: {Problem}.", _pairing.DeviceId, _problem);
        }

        return false;
    }

    private void SetProblem(string problem, bool forget = false)
    {
        bool hadReading;
        lock (_gate)
        {
            hadReading = _reading is not null;
            _problem = problem;
            if (forget)
            {
                _reading = null;
                _droppedAt = null;
            }
            else
            {
                _droppedAt ??= _time.GetUtcNow();
            }
        }

        if (hadReading && forget)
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
