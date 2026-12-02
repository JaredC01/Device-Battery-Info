namespace DeviceBatteryInfo.Sources.KdeConnect;

internal sealed class KdeConnectResolver(IKdeConnectBrowser browser, TimeProvider time) : IDisposable
{
    private static readonly TimeSpan BrowseWindow = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan FreshFor = TimeSpan.FromSeconds(20);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private IReadOnlyList<KdeConnectAnnouncement> _last = [];
    private DateTimeOffset _browsedAt = DateTimeOffset.MinValue;

    public async Task<IReadOnlyList<KdeConnectEndpoint>> ResolveAsync(
        string deviceId,
        CancellationToken cancellationToken
    )
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (time.GetUtcNow() - _browsedAt > FreshFor || Find(deviceId) is null)
            {
                _last = await browser.BrowseAsync(BrowseWindow, cancellationToken).ConfigureAwait(false);
                _browsedAt = time.GetUtcNow();
            }

            return Find(deviceId)?.Endpoints ?? [];
        }
        finally
        {
            _gate.Release();
        }
    }

    private KdeConnectAnnouncement? Find(string deviceId) =>
        _last.FirstOrDefault(a => a.DeviceId == deviceId);

    public void Dispose() => _gate.Dispose();
}
