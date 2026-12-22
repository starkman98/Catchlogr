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

    internal void Display(FishingTripLocalEntity trip, TallyRow[] rows, Func<CancellationToken, Task> reload)
    {
        if (!Current(trip.Id, _choices.Scope) || trip.IsActive != true) Clear();
        _trip = trip.Id;
        _scope = _choices.Scope;
        _reload = reload;
        CanEdit = trip.IsActive == true;
        Rows = rows;
    }

    private bool Current(int trip, object? scope) => _trip == trip && _scope == scope;

    private bool Editable => CanEdit && _scope == _choices.Scope;

    internal void Clear()
    {
        _scope = null;
        _reload = null;
        Rows = [];
        CanEdit = Picking = false;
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

    [RelayCommand]
    private void Cancel() => Picking = false;

    [RelayCommand]
    private Task CreditAsync() => _ui.DisplayAlertAsync("Fish catalogue", FishCatalogue.Credit, "OK");

    [RelayCommand]
    private Task AddAsync(CancellationToken ct)
    {
        if (!Picking) return Task.CompletedTask;
        if (Picker.IsUnidentified || !string.IsNullOrWhiteSpace(Picker.Query))
            return _ui.DisplayAlertAsync("Tally", "Select a species from the results.", "OK");
        return ChangeAsync(new(_trip, Picker.SpeciesId, Picker.CustomSpeciesId), true, ct);
    }

    [RelayCommand]
    private Task RemoveAsync(TallyRow row, CancellationToken ct) =>
        Rows.Contains(row) ? ChangeAsync(new(_trip, row.SpeciesId, row.CustomSpeciesId), false, ct) : Task.CompletedTask;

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
        var message = error is TripValidationException ? error.Message : "Could not update tallies. Reopen the trip and try again.";
        await _ui.DisplayAlertAsync("Tally", message, "OK");
    }
}
