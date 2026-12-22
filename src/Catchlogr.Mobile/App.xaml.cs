using Catchlogr.Mobile.Core.Services;

namespace Catchlogr.Mobile;

/// <summary>Represents the Catchlogr MAUI application.</summary>
public partial class App : Microsoft.Maui.Controls.Application
{
    private readonly SaveRetry _retry;
    private readonly IConnectivityService _network;

    /// <summary>Initializes the application resources and foreground retry controller.</summary>
    public App(SaveRetry retry, IConnectivityService network)
    {
        InitializeComponent();
        _retry = retry;
        _network = network;
    }

    /// <inheritdoc/>
    protected override Window CreateWindow(IActivationState? activationState)
    {
        var window = new Window(new AppShell());
        window.Created += Start;
        window.Resumed += Start;
        window.Stopped += Stop;
        window.Destroying += Stop;
        return window;
    }

    private void Start(object? sender, EventArgs args)
    {
        Connectivity.Current.ConnectivityChanged -= NetworkChanged;
        Connectivity.Current.ConnectivityChanged += NetworkChanged;
        _retry.SetAvailable(_network.IsInternetAvailable);
    }

    private void Stop(object? sender, EventArgs args)
    {
        Connectivity.Current.ConnectivityChanged -= NetworkChanged;
        _retry.SetAvailable(false);
    }

    private void NetworkChanged(object? sender, ConnectivityChangedEventArgs args)
        => _retry.SetAvailable(_network.IsInternetAvailable);
}
