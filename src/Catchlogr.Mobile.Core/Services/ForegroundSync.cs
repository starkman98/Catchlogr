namespace Catchlogr.Mobile.Core.Services;

/// <summary>Enables pending saves only while the host is foregrounded and connected.</summary>
public sealed class ForegroundSync(IConnectivityService network, SaveRetry retry)
{
    private readonly object _gate = new();
    private bool _visible;

    /// <summary>Subscribes on creation or resume and samples the current connection.</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_visible) return;
            _visible = true;
            network.ConnectivityChanged += NetworkChanged;
            retry.SetAvailable(network.IsInternetAvailable);
        }
    }

    /// <summary>Stops pending checks even if a network callback is already queued.</summary>
    public void Stop()
    {
        lock (_gate)
        {
            _visible = false;
            network.ConnectivityChanged -= NetworkChanged;
            retry.SetAvailable(false);
        }
    }

    private void NetworkChanged(object? sender, EventArgs args)
    {
        lock (_gate)
        {
            if (_visible) retry.SetAvailable(network.IsInternetAvailable);
        }
    }
}
