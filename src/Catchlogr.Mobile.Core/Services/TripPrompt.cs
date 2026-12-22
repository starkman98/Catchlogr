using Catchlogr.Mobile.Core.Services.Navigation;
using Catchlogr.Mobile.Core.ViewModels;
using Microsoft.Extensions.Logging;

namespace Catchlogr.Mobile.Core.Services;

/// <summary>Offers explicit end choices once per foreground visit to a due plan.</summary>
public sealed class TripPrompt(IAppInteraction ui, IAppNavigator navigator, ILogger<TripPrompt> logger, TripRefresh visible)
{
    private readonly object _gate = new();
    private (int Id, DateTime Due)? _plan;
    private object? _ticket;
    private bool _showing;

    internal void Clear(bool keepOpenDialog = false)
    {
        lock (_gate)
        {
            if (keepOpenDialog && _showing) return;
            _ticket = null;
            _plan = null;
            _showing = false;
        }
    }

    internal void Offer(int id, DateTime due, Func<bool> isCurrent)
    {
        lock (_gate)
        {
            if (_plan == (id, due)) return;
            _plan = (id, due);
            var ticket = _ticket = new object();
            _showing = false;
            ui.BeginInvokeOnMainThread(() => _ = PromptAsync(ticket, id, isCurrent));
        }
    }

    private bool IsCurrentPrompt(object ticket, Func<bool> isCurrent)
        => _ticket == ticket && isCurrent();

    private async Task PromptAsync(object ticket, int id, Func<bool> isCurrent)
    {
        try
        {
            Task<bool> answer;
            lock (_gate)
            {
                if (!IsCurrentPrompt(ticket, isCurrent)) return;
                _showing = true;
                answer = ui.DisplayAlertAsync("Planned end",
                    "Your planned time has arrived. Open trip details to choose an actual end?",
                    "End trip", "Keep fishing");
            }
            if (!await answer) return;
            lock (_gate)
                if (!IsCurrentPrompt(ticket, isCurrent)) return;
            if (visible.IsShowing(id)) return;
            // Shell navigation can synchronously publish a new lifecycle event.
            await navigator.GoToAsync($"FishingTripDetailsPage?tripLocalId={id}");
        }
        catch (Exception ex)
        {
            logger.LogWarning("Cannot display trip reminder ({ErrorType}).", ex.GetType().Name);
        }
        finally
        {
            lock (_gate)
                if (_ticket == ticket) _showing = false;
        }
    }
}
