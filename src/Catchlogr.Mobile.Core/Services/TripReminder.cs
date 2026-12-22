using Catchlogr.Mobile.Core.Data;
using Catchlogr.Sync.Entities;
using Microsoft.Extensions.Logging;

namespace Catchlogr.Mobile.Core.Services;

/// <summary>Tracks the active account's plan independently of connectivity and device delivery.</summary>
public sealed class TripReminder
{
    private readonly AccountSession _session;
    private readonly ITripAlarm _alarm;
    private readonly TimeProvider _clock;
    private readonly TripPrompt _prompt;
    private readonly ILogger<TripReminder> _logger;
    private readonly object _gate = new();
    private ITimer? _timer;
    private long _revision;
    private bool _visible;
    private DateTime? _armed;

    internal Task CurrentRun { get; private set; } = Task.CompletedTask;

    /// <summary>Observe local commits, remote reconciliation and account changes.</summary>
    public TripReminder(AccountSession session, ITripAlarm alarm, TimeProvider clock,
        TripPrompt prompt, ILogger<TripReminder> logger)
    {
        _session = session;
        _alarm = alarm;
        _clock = clock;
        _prompt = prompt;
        _logger = logger;
        session.ActivationChanged += Reset;
        session.Edited += Refresh;
        session.TripsCommitted += RefreshAsync;
    }

    /// <summary>Recheck persisted state after sign-in, offline restoration or resume.</summary>
    public void Resume()
    {
        lock (_gate)
        {
            _visible = true;
            if (_session.Active is { } owner)
                Refresh(owner);
            else
                ReplaceAlarm(null);
        }
    }

    /// <summary>Leave background delivery armed and allow another prompt on return.</summary>
    public void Stop()
    {
        lock (_gate)
        {
            _visible = false;
            _prompt.Clear(keepOpenDialog: true);
            _timer?.Dispose();
        }
    }

    private void Reset()
    {
        lock (_gate)
        {
            Stop();
            _prompt.Clear();
            _revision++;
            ReplaceAlarm(null);
        }
    }

    private void Refresh(AccountActivation owner) => _ = RefreshAsync(owner);

    private Task RefreshAsync(AccountActivation owner)
    {
        lock (_gate)
        {
            if (!_session.IsCurrent(owner)) return Task.CompletedTask;
            _timer?.Dispose();
            CurrentRun = ReadAsync(owner, ++_revision);
            return CurrentRun;
        }
    }

    private async Task ReadAsync(AccountActivation owner, long revision)
    {
        try
        {
            var trip = await owner.Connection.Table<FishingTripLocalEntity>()
                .Where(t => t.IsActive == true && !t.IsDeleted && t.EndTime == null)
                .FirstOrDefaultAsync().ConfigureAwait(false);
            lock (_gate)
            {
                if (revision != _revision || !_session.IsCurrent(owner)) return;
                if (trip?.PlannedEndTime is DateTime plan)
                    Schedule(owner, trip.Id, DateTime.SpecifyKind(plan, DateTimeKind.Utc));
                else
                {
                    _prompt.Clear();
                    ReplaceAlarm(null);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Cannot read trip reminder ({ErrorType}).", ex.GetType().Name);
        }
    }

    private void Schedule(AccountActivation owner, int id, DateTime due)
    {
        var delay = due - _clock.GetUtcNow().UtcDateTime;
        if (delay > TimeSpan.Zero)
        {
            _prompt.Clear();
            if (_armed != due) ReplaceAlarm(due);
            // Recheck long plans within the system timer's supported range.
            var wait = delay > TimeSpan.FromDays(1) ? TimeSpan.FromDays(1) : delay;
            if (_visible)
                _timer = _clock.CreateTimer(_ => Refresh(owner), null, wait, Timeout.InfiniteTimeSpan);
            return;
        }

        if (!_visible && _armed == due) return;
        ReplaceAlarm(null);
        if (!_visible) return;
        _prompt.Offer(id, due, () => _session.IsCurrent(owner));
    }

    private void ReplaceAlarm(DateTime? due)
    {
        try
        {
            _armed = null;
            _alarm.Replace(due);
            _armed = due;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Device reminder unavailable ({ErrorType}).", ex.GetType().Name);
        }
    }
}
