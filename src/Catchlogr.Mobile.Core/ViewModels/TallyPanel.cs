using Catchlogr.Application.Services;
using Catchlogr.Mobile.Core.Data;
using Catchlogr.Mobile.Core.Services;
using Catchlogr.Sync.Abstractions;
using Catchlogr.Sync.Entities;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.Logging;

namespace Catchlogr.Mobile.Core.ViewModels;

/// <summary>Prepare memberships on the active trip and display totals in history.</summary>
public sealed partial class TallyPanel : BaseViewModel
{
    internal TimeProvider Clock { get; init; } = TimeProvider.System;
    private TapQueue? _queue;
    private CancellationTokenSource? _view;
    private readonly ILogger<TallyPanel> _logger;
    private readonly ITallyStore _store;
    private readonly ICustomSpeciesStore _choices;
    private readonly IAppInteraction _ui;
    private object? _scope;
    private int _trip;
    private Func<CancellationToken, Task>? _reload;

    /// <summary>Keep selection state separate from the detailed catch editor.</summary>
    public TallyPanel(ITallyStore store, ICustomSpeciesStore choices, SpeciesPickerViewModel picker, IAppInteraction ui,
        ILogger<TallyPanel> logger)
    {
        _logger = logger;
        _store = store;
        _choices = choices;
        Picker = picker;
        _ui = ui;
        WeakReferenceMessenger.Default.Register<TallyPanel, AccountClosed>(this,
            static (panel, message) => panel._ui.BeginInvokeOnMainThread(() =>
            {
                if (panel._scope == message.Scope) panel.Clear();
            }));
    }

    /// <summary>The same offline picker as detailed logging.</summary>
    public SpeciesPickerViewModel Picker { get; }

    /// <summary>Memberships, including those without fish.</summary>
    [ObservableProperty] public partial TallyRow[] Rows { get; private set; } = [];

    /// <summary>Membership editing is available on an active trip only.</summary>
    [ObservableProperty] public partial bool CanEdit { get; private set; }

    /// <summary>Show the selection form.</summary>
    [ObservableProperty] public partial bool Picking { get; private set; }

    internal async Task<TallyRow[]> ReadAsync(int trip, List<CatchLocalEntity> catches, CancellationToken ct)
    {
        var rows = await _store.ListAsync(trip, ct);
        return rows.Count == 0 ? [] : TallyRow.Project(rows, await _choices.ListAsync(ct), catches);
    }

    internal void Display(FishingTripLocalEntity trip, TallyRow[] rows, Func<CancellationToken, Task> reload, TapQueue? queue = null)
    {
        if (!Current(trip.Id, _choices.Scope) || trip.IsActive != true) Clear();
        _trip = trip.Id;
        _scope = _choices.Scope;
        ObserveInput(queue, trip.IsActive == true);
        _view ??= new();
        _reload = reload;
        UpdateRows(rows);
    }

    private void UpdateRows(TallyRow[] rows)
    {
        var existing = Rows.ToDictionary(Identity);
        for (var i = 0; i < rows.Length; i++)
        {
            var next = rows[i];
            if (!existing.TryGetValue(Identity(next), out var current)) continue;
            rows[i] = current;
            if (!current.Sources.SequenceEqual(next.Sources))
            {
                var selected = current.Selected;
                current.Sources = next.Sources;
                current.Selected = next.Sources.SingleOrDefault(s => s.Addition == selected?.Addition);
            }
            current.Quick = next.Quick;
            if (_queue?.Pending(_trip).IsCompleted == true) current.AdditionPending = false;
            current.Total = next.Total;
        }
        if (!Rows.SequenceEqual(rows)) Rows = rows;
    }

    private void ObserveInput(TapQueue? queue, bool active)
    {
        CanEdit = active && queue?.AcceptsInput(_trip) != false;
        if (!active) queue = null;
        if (_queue == queue) return;
        if (_queue is not null) _queue.InputChanged -= UpdateInput;
        _queue = queue;
        if (_queue is not null) _queue.InputChanged += UpdateInput;
    }

    private void UpdateInput(int trip)
    {
        if (trip == _trip) CanEdit = _queue?.AcceptsInput(trip) == true;
    }

    private static (string?, Guid?, string) Identity(TallyRow row) => (row.SpeciesId, row.CustomSpeciesId, row.Label);

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task PlusAsync(TallyRow row) => Enqueue(row, new(Guid.NewGuid(), Clock.GetUtcNow().UtcDateTime));

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task MinusAsync(TallyRow row) => Enqueue(row, new(Guid.NewGuid(), null));

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task SaveBatchAsync(TallyRow row)
    {
        if (!CanCount(row) || !row.Editor.IsOpen) return Task.CompletedTask;
        if (_scope is null || _queue is null) return Task.CompletedTask;
        try
        {
            return Enqueue(row, row.Editor.Submit());
        }
        catch (TripValidationException error)
        {
            return _ui.DisplayAlertAsync("Add several", error.Message, "OK");
        }
    }

    internal bool CanDetail(TallyRow row) => CanCount(row) && row.Selected is { } source && row.Sources.Contains(source);

    private bool CanCount(TallyRow row) => Editable && Rows.Contains(row);

    // Capture on the UI thread before waiting for any older write. Navigation may
    // detach the view, but a submitted edit still belongs to the original account.
    private async Task Enqueue(TallyRow row, PendingTap operation)
    {
        if (!CanCount(row)) return;
        if (_scope is null || _queue is null) return;
        var queue = _queue;
        var scope = _scope;
        var key = new TallyKey(_trip, row.SpeciesId, row.CustomSpeciesId);
        if (operation.IsAddition) row.AdditionPending = true;
        var saved = await SaveTapAsync(queue, scope, key, operation);
        row.Editor.Complete(operation, saved);
        if (queue.Pending(key.TripId).IsCompleted && Current(key.TripId, scope))
            await RefreshCountsAsync(saved);
    }

    private async Task<bool> SaveTapAsync(TapQueue queue, object scope, TallyKey key, PendingTap operation)
    {
        try
        {
            await queue.WriteAsync(key.TripId, ct => _store.TapAsync(scope, key, operation, ct));
            return true;
        }
        catch (Exception ex)
        {
            await ReportFailureAsync(scope, "save", ex);
            return false;
        }
    }

    private async Task RefreshCountsAsync(bool saved)
    {
        if (_scope != _choices.Scope) return;
        if (_view is null || _reload is null) return;
        var ct = _view.Token;
        var read = _reload;
        if (await TryRefreshAsync(read, ct) || ct.IsCancellationRequested) return;
        await OfferRefreshAsync(saved, read, ct);
    }

    private async Task OfferRefreshAsync(bool saved, Func<CancellationToken, Task> read, CancellationToken ct)
    {
        var message = saved ? "Your tap was saved. The displayed counts may be out of date."
            : "The displayed counts may be out of date.";
        if (!await _ui.DisplayAlertAsync("Tally", message, "Refresh", "Later")) return;
        if (!await TryRefreshAsync(read, ct) && !ct.IsCancellationRequested)
            await _ui.DisplayAlertAsync("Tally", "Reopen the trip to refresh the counts.", "OK");
    }

    private async Task<bool> TryRefreshAsync(Func<CancellationToken, Task> read, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            await read(ct);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _logger.LogWarning("Tally reload failed ({ErrorType}).", ex.GetType().Name);
        }
        return false;
    }

    private bool Current(int trip, object? scope) => _trip == trip && _scope == scope;

    private bool Editable => CanEdit && _scope == _choices.Scope;

    internal void Clear()
    {
        _view?.Cancel();
        _view?.Dispose();
        _view = null;
        ObserveInput(null, false);
        _scope = null;
        _reload = null;
        Rows = [];
        Picking = false;
        Picker.Load(null);
    }

    [RelayCommand]
    private async Task OpenAsync()
    {
        if (!Editable) return;
        Picker.Load(null);
        Picking = true;
        await Picker.RefreshCommand.ExecuteAsync(null);
    }

    private bool PickerSaving => IsBusy || Picker.CreatePrivateCommand.IsRunning;

    [RelayCommand]
    private void Cancel()
    {
        if (!PickerSaving) Picking = false;
    }

    [RelayCommand]
    private Task CreditAsync() => _ui.DisplayAlertAsync("Fish catalogue", FishCatalogue.Credit, "OK");

    [RelayCommand]
    private Task AddAsync(CancellationToken ct)
    {
        if (!Picking || PickerSaving) return Task.CompletedTask;
        if (Picker.IsUnidentified || !string.IsNullOrWhiteSpace(Picker.Query))
            return _ui.DisplayAlertAsync("Tally", "Select a species from the results.", "OK");
        return ChangeAsync(new(_trip, Picker.SpeciesId, Picker.CustomSpeciesId), true, ct);
    }

    [RelayCommand]
    private Task RemoveAsync(TallyRow row, CancellationToken ct) =>
        row.CanRemove && Rows.Contains(row) ? ChangeAsync(new(_trip, row.SpeciesId, row.CustomSpeciesId), false, ct) : Task.CompletedTask;

    private async Task ReloadAsync(TallyKey key, object scope, CancellationToken ct)
    {
        if (!Current(key.TripId, scope) || !Editable) return;
        Picking = false;
        if (_reload is not null) await _reload(ct);
    }

    private async Task ChangeAsync(TallyKey key, bool present, CancellationToken ct)
    {
        var scope = _scope;
        if (IsBusy || !Editable) return;
        if (scope is null) return;
        var operation = "save";
        IsBusy = true;
        try
        {
            if (_queue is not null) await _queue.Pending(key.TripId).WaitAsync(ct);
            if (!Current(key.TripId, scope) || !Editable) return;
            await _store.SetAsync(scope, key, present, ct);
            operation = "reload";
            await ReloadAsync(key, scope, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            await ReportFailureAsync(scope, operation, ex);
        }
        finally { IsBusy = false; }
    }

    private async Task ReportFailureAsync(object scope, string operation, Exception error)
    {
        if (error is not TripValidationException)
            _logger.LogWarning("Tally {Operation} failed ({ErrorType}).", operation, error.GetType().Name);
        if (scope != _choices.Scope) return;
        var message = operation == "reload" ? "Tally saved. Reopen the trip to refresh the counts."
            : error is TripValidationException ? error.Message : "Could not save your change. Reopen the trip to check the counts.";
        await _ui.DisplayAlertAsync("Tally", message, "OK");
    }
}
