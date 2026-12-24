using Catchlogr.Mobile.Core.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;

namespace Catchlogr.Mobile.Core.Services;

/// <summary>Schedules one-shot checks while the app is visible and connected.</summary>
public sealed class SaveRetry : ObservableObject
{
    private readonly AccountSession _session;
    private readonly Func<AccountSyncOrchestrator> _resolve;
    private readonly IAppInteraction _ui;
    private readonly TimeProvider _clock;
    private readonly ILogger<SaveRetry> _logger;
    private readonly object _gate = new();
    private CancellationTokenSource? _lifetime;
    private ITimer? _timer;
    private bool _enabled;
    private bool _running;
    private int? _nextDelay;
    internal Task CurrentRun { get; private set; } = Task.CompletedTask;
    internal volatile Func<CancellationToken, Task>? VisibleTrip;
    private bool _needsLogin;
    private string _problem = string.Empty;

    internal SaveRetry(AccountSession session, Func<AccountSyncOrchestrator> resolve,
        IAppInteraction ui, TimeProvider clock, ILogger<SaveRetry> logger)
    {
        _session = session;
        _resolve = resolve;
        _ui = ui;
        _clock = clock;
        _logger = logger;
        session.ActivationChanged += Reset;
        session.Edited += Schedule;
        session.Checked += OnChecked;
    }

    /// <summary>Actionable issue for the current account, empty during ordinary saves.</summary>
    public string Problem
    {
        get => _problem;
        private set
        {
            if (SetProperty(ref _problem, value))
                OnPropertyChanged(nameof(HasProblem));
        }
    }

    /// <summary>Whether to show the recovery controls.</summary>
    public bool HasProblem => Problem.Length > 0;

    /// <summary>Whether the account requires a fresh login.</summary>
    public bool NeedsLogin => _needsLogin;

    /// <summary>Retry is available while credentials remain usable.</summary>
    public bool CanRetry => !NeedsLogin;

    /// <summary>Updates foreground and Internet availability from host lifecycle events.</summary>
    internal void SetAvailable(bool available)
    {
        lock (_gate)
        {
            if (_enabled == available) return;
            _enabled = available;
            Restart();
        }
    }

    private void Reset()
    {
        lock (_gate)
        {
            Restart();
            Publish(_session.Active, string.Empty);
        }
    }

    private void Restart()
    {
        _timer?.Dispose();
        _timer = null;
        _lifetime?.Cancel();
        _lifetime?.Dispose();
        _lifetime = null;
        _running = false;
        _nextDelay = null;
        if (!_enabled || _session.Active is not { } account) return;
        _lifetime = new();
        Schedule(account);
    }

    private void Schedule(AccountActivation account) => Schedule(account, 1);

    private void Schedule(AccountActivation account, int seconds)
    {
        lock (_gate)
        {
            if (_timer is not null || _lifetime is null) return;
            if (!_session.IsCurrent(account) || account.Saves.NeedsLogin) return;
            if (_running)
            {
                _nextDelay = Math.Max(seconds, _nextDelay ?? 0);
                return;
            }

            var ct = _lifetime.Token;
            // Capturing the caller's AsyncLocal here would bypass the account lock.
            using (ExecutionContext.SuppressFlow())
                _timer = _clock.CreateTimer(_ => BeginRun(account, ct), null,
                    TimeSpan.FromSeconds(seconds), Timeout.InfiniteTimeSpan);
        }
    }

    private void BeginRun(AccountActivation account, CancellationToken ct)
    {
        lock (_gate)
        {
            if (ct.IsCancellationRequested) return;
            _running = true;
            _timer?.Dispose();
            _timer = null;
        }
        CurrentRun = TickAsync(account, ct);
    }

    private async Task TickAsync(AccountActivation account, CancellationToken ct)
    {
        try
        {
            // Keep the original target. If none was visible, a trip may have opened during the fetch.
            var reload = VisibleTrip;
            await _resolve().RetryAsync(account, token => ReloadAsync(reload ?? VisibleTrip, token), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || !_session.IsCurrent(account)) { }
        catch (Exception ex)
        {
            _logger.LogWarning("Pending save check failed ({ErrorType}).", ex.GetType().Name);
            Publish(account, "Couldn’t sync. Changes are saved locally.");
            Schedule(account, 30);
        }
        finally
        {
            FinishRun(account, ct);
        }
    }

    // Wait for the guarded local read before publishing a cleared warning.
    private Task ReloadAsync(Func<CancellationToken, Task>? reload, CancellationToken ct)
    {
        if (reload is null) return Task.CompletedTask;
        var dispatched = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ui.BeginInvokeOnMainThread(() =>
        {
            if (ct.IsCancellationRequested) return;
            try { dispatched.TrySetResult(reload(ct)); }
            catch (Exception ex) { dispatched.TrySetException(ex); }
        });
        return dispatched.Task.WaitAsync(ct).Unwrap();
    }

    private void FinishRun(AccountActivation account, CancellationToken ct)
    {
        lock (_gate)
        {
            if (ct.IsCancellationRequested) return;
            _running = false;
            if (_nextDelay is int delay) Schedule(account, delay);
            _nextDelay = null;
        }
    }

    private void OnChecked(AccountActivation account, bool retry, string problem)
    {
        Publish(account, problem);
        if (retry) Schedule(account, Math.Min(30, 1 << account.Saves.Attempts));
    }

    private void Publish(AccountActivation? owner, string problem)
        => _ui.BeginInvokeOnMainThread(() =>
        {
            if (!_session.IsCurrent(owner)) return;
            _needsLogin = owner?.Saves.NeedsLogin == true;
            Problem = problem;
            OnPropertyChanged(nameof(NeedsLogin));
            OnPropertyChanged(nameof(CanRetry));
        });
}
