using Catchlogr.Mobile.Core.Services;

namespace Catchlogr.Mobile;

/// <summary>Represents the Catchlogr MAUI application.</summary>
public partial class App : Microsoft.Maui.Controls.Application
{
    private readonly ForegroundSync _sync;
    private readonly TripReminder _reminder;

    /// <summary>Initializes the application resources and foreground retry controller.</summary>
    public App(ForegroundSync sync, TripReminder reminder)
    {
        InitializeComponent();
        _sync = sync;
        _reminder = reminder;
    }

    /// <inheritdoc/>
    protected override Window CreateWindow(IActivationState? activationState)
    {
        var shell = new AppShell();
        shell.Navigated += (_, _) => _reminder.Resume();
        var window = new Window(shell);
        window.Created += Start;
        window.Resumed += Start;
        window.Stopped += Stop;
        window.Destroying += Stop;
        return window;
    }

    private void Start(object? sender, EventArgs args)
    {
        _sync.Start();
        _reminder.Resume();
    }

    private void Stop(object? sender, EventArgs args)
    {
        _reminder.Stop();
        _sync.Stop();
    }
}
