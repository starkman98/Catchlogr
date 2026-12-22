namespace Catchlogr.Mobile.Core.Services;

/// <summary>Reports whether the device has Internet connectivity.</summary>
public interface IConnectivityService
{
    /// <summary>Raised when the host reports a change in network access.</summary>
    event EventHandler? ConnectivityChanged;

    /// <summary>Gets whether an Internet connection is available.</summary>
    bool IsInternetAvailable { get; }
}
