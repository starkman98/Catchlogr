using Catchlogr.Mobile.Core.Services;

namespace Catchlogr.Mobile.DevHost;

/// <summary>Allows sync attempts; the HTTP clients establish actual API availability.</summary>
public sealed class DevHostConnectivity : IConnectivityService
{
    /// <summary>The console host has fixed connectivity and never raises changes.</summary>
    public event EventHandler? ConnectivityChanged { add { } remove { } }

    /// <inheritdoc/>
    public bool IsInternetAvailable => true;
}
