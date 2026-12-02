namespace DeviceBatteryInfo.Core;

public sealed class RefreshRequests
{
    public event EventHandler? Requested;

    public void Request() => Requested?.Invoke(this, EventArgs.Empty);
}
