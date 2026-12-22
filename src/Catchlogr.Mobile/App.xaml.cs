using Catchlogr.Mobile.Core.Services;

namespace Catchlogr.Mobile;

/// <summary>Represents the Catchlogr MAUI application.</summary>
public partial class App : Microsoft.Maui.Controls.Application
{
    private readonly ForegroundSync _sync;

    /// <summary>Initializes the application resources and foreground retry controller.</summary>
    public App(ForegroundSync sync)
    {
        InitializeComponent();
        _sync = sync;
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

    private void Start(object? sender, EventArgs args) => _sync.Start();

    private void Stop(object? sender, EventArgs args) => _sync.Stop();
}
