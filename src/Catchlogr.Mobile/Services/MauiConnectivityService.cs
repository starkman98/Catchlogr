using Catchlogr.Mobile.Core.Services;

namespace Catchlogr.Mobile.Services;

/// <summary>Reports connectivity through MAUI.</summary>
public sealed class MauiConnectivityService : IConnectivityService, IDisposable
{
    /// <summary>Forwards native network changes for the host lifetime.</summary>
    public MauiConnectivityService() => Connectivity.Current.ConnectivityChanged += OnChanged;

    /// <inheritdoc/>
    public event EventHandler? ConnectivityChanged;

    private void OnChanged(object? sender, ConnectivityChangedEventArgs args)
        => ConnectivityChanged?.Invoke(this, EventArgs.Empty);

    /// <inheritdoc/>
    public void Dispose() => Connectivity.Current.ConnectivityChanged -= OnChanged;

    /// <inheritdoc/>
    public bool IsInternetAvailable => Connectivity.Current.NetworkAccess == NetworkAccess.Internet;
}
