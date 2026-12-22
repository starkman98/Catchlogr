using Catchlogr.Mobile.Core.Data;
using Catchlogr.Mobile.Core.Services;

namespace Catchlogr.Mobile.Core.ViewModels;

/// <summary>Shares account-scoped retry state and the visible trip refresh target on the UI thread.</summary>
public sealed class TripRefresh(AccountSession session, SaveRetry? retry = null)
{
    internal SaveRetry? Retry { get; } = retry;
    internal AccountActivation? Owner => session.Active;
    internal bool IsCurrent(AccountActivation? owner) => session.IsCurrent(owner);

    private int _appearance;
    private AccountActivation? _owner;
    private Func<CancellationToken, Task>? _reload;

    internal void Show(Func<CancellationToken, Task> reload)
    {
        ++_appearance;
        _owner = Owner;
        _reload = reload;
    }

    internal bool IsVisible(Func<CancellationToken, Task> reload) => _reload == reload;

    internal void Hide(Func<CancellationToken, Task> reload)
    {
        if (!IsVisible(reload)) return;
        ++_appearance;
        _reload = null;
        _owner = null;
    }

    // Returning from an editor can reuse the same view model and local ID.
    internal Func<CancellationToken, Task> Capture()
    {
        var appearance = _appearance;
        var target = _reload;
        if (target is null) return _ => Task.CompletedTask;
        return ct => appearance == _appearance && IsCurrent(_owner) ? target(ct) : Task.CompletedTask;
    }
}
