using Catchlogr.Mobile.Core.Data;
using Catchlogr.Mobile.Core.Services;

namespace Catchlogr.Mobile.Core.ViewModels;

/// <summary>Shares account-scoped retry state and the visible trip refresh target on the UI thread.</summary>
public sealed class TripRefresh(AccountSession session, SaveRetry? retry = null)
{
    internal AccountBinding Bind() => new(session);
    internal SaveRetry? Retry { get; } = retry;
    internal AccountActivation? Owner => session.Active;
    internal bool IsCurrent(AccountActivation? owner) => session.IsCurrent(owner);

    private (AccountActivation? Owner, int TripId) _outing;
    private Func<CancellationToken, Task>? _reload;

    internal void Show(int tripId, Func<CancellationToken, Task> reload)
    {
        _outing = (Owner, tripId);
        _reload = reload;
        if (Retry is not null) Retry.VisibleTrip = Capture();
    }

    internal bool IsVisible(Func<CancellationToken, Task> reload) => _reload == reload;

    internal bool IsShowing(int tripId) => _reload is not null && _outing.TripId == tripId && IsCurrent(_outing.Owner);

    internal void Hide(Func<CancellationToken, Task> reload)
    {
        if (!IsVisible(reload)) return;
        _outing = default;
        _reload = null;
        if (Retry is not null) Retry.VisibleTrip = null;
    }

    // A cancelled editor can return to this outing before the download finishes.
    internal Func<CancellationToken, Task> Capture()
    {
        var outing = _outing;
        if (outing.Owner is null || outing.TripId <= 0) return _ => Task.CompletedTask;
        return ct =>
        {
            if (outing != _outing || !IsCurrent(outing.Owner)) return Task.CompletedTask;
            return _reload?.Invoke(ct) ?? Task.CompletedTask;
        };
    }
}
