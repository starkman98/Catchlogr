using Catchlogr.Mobile.Core.Services;
using Catchlogr.Mobile.Core.Services.Navigation;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Catchlogr.Mobile.Core.Data;
using Catchlogr.Mobile.Core.Services.Authentication;
using Catchlogr.Sync.Abstractions;
using Catchlogr.Sync.Entities;
using Microsoft.Extensions.Logging;
using System.Collections.ObjectModel;

namespace Catchlogr.Mobile.Core.ViewModels;

/// <summary>
/// ViewModel for the fishing trips list page.
/// Loads local trips, triggers sync and navigates to add/edit.
/// </summary>
public partial class FishingTripsViewModel : BaseViewModel
{
    /// <summary>Foreground save recovery shared by both trip screens.</summary>
    public SaveRetry? Retry => _refresh?.Retry;

    private readonly IConnectivityService _connectivity;
    private readonly IAppInteraction _interaction;

    private readonly ISyncOrchestrator _syncOrchestrator;
    private readonly IApiHealthClient _healthClient;
    private readonly ILogoutService _logoutService;
    private readonly ILogoutDialogService _logoutDialogService;
    private readonly IAppNavigator _navigator;
    private readonly ILogger<FishingTripsViewModel> _logger;

    private readonly SemaphoreSlim _syncLock = new(1, 1);

    [ObservableProperty]
    public partial ObservableCollection<FishingTripLocalEntity> Trips { get; set; } = [];

    /// <summary>Local filters and matching trips for the current activation.</summary>
    public TripHistory History { get; }

    private AccountActivation? _displayed;
    private readonly TripRefresh? _refresh;
    private bool _returningFromDetails;
    private int _appearance;
    private bool _isRefreshing;

    /// <summary>Gets or sets whether the pull-to-refresh spinner is active.</summary>
    public bool IsRefreshing
    {
        get => _isRefreshing;
        set => SetProperty(ref _isRefreshing, value);
    }

    /// <summary>
    /// Initializes a new instance of <see cref="FishingTripsViewModel"/>.
    /// </summary>
    public FishingTripsViewModel(
        IConnectivityService connectivity,
        IAppInteraction interaction,
        TripHistory history,
        ISyncOrchestrator syncOrchestrator,
        IApiHealthClient healthClient,
        ILogoutService logoutService,
        ILogoutDialogService logoutDialogService,
        IAppNavigator navigator,
        ILogger<FishingTripsViewModel> logger,
        TripRefresh? refresh = null)
    {
        History = history;
        History.Picker.Invalidated += ClearHistory;
        _refresh = refresh;
        _connectivity = connectivity;
        _interaction = interaction;
        _syncOrchestrator = syncOrchestrator;
        _healthClient = healthClient;
        _logoutService = logoutService;
        _logoutDialogService = logoutDialogService;
        _navigator = navigator;
        _logger = logger;
        Title = "Fishing Trips";
    }

    private void ClearHistory()
    {
        _displayed = null;
        Trips.Clear();
        History.Clear();
        _returningFromDetails = false;
    }

    /// <summary>Open the local active outing immediately, then refresh it after download.</summary>
    public async Task OnPageAppearingAsync(CancellationToken ct = default)
    {
        _interaction.BeginInvokeOnMainThread(() => IsRefreshing = false);
        var resume = !_returningFromDetails;
        _returningFromDetails = false;
        var appearance = ++_appearance;
        var owner = _refresh?.Owner;
        await LoadDashboardAsync(appearance, resume, ct);
        if (!IsCurrent(owner)) return;
        await RunSyncAsync(false, ct);
        if (resume && IsCurrent(appearance, owner))
            await OpenActiveAsync(ct);
    }

    /// <summary>Resume only while the dashboard is still visible, never over a draft.</summary>
    public Task ResumeActiveAsync(CancellationToken ct = default) => LoadDashboardAsync(++_appearance, true, ct);

    private bool IsCurrent(AccountActivation? owner) => _refresh is null || _refresh.IsCurrent(owner);

    private bool IsCurrent(int appearance, AccountActivation? owner)
        => appearance == _appearance && IsCurrent(owner);

    private async Task PrepareSnapshotAsync(AccountActivation? owner, CancellationToken ct)
    {
        if (_displayed != owner) ClearHistory();
        if (owner is not null) await owner.Taps.All.WaitAsync(ct);
    }

    private async Task LoadDashboardAsync(int appearance, bool resume, CancellationToken ct)
    {
        try
        {
            var owner = _refresh?.Owner;
            await PrepareSnapshotAsync(owner, ct);
            if (!IsCurrent(appearance, owner)) return;
            var rows = await History.ReadAsync(ct);
            ct.ThrowIfCancellationRequested();
            if (!IsCurrent(appearance, owner)) return;
            _displayed = owner;
            Trips = new(rows);
            History.Display(Trips);
            await History.Picker.RefreshCommand.ExecuteAsync(null);
            if (!IsCurrent(appearance, owner)) return;
            if (resume) await OpenActiveAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unable to open the local trip dashboard.");
        }
    }

    private Task OpenActiveAsync(CancellationToken ct) => Trips.FirstOrDefault(IsActive) is { } active
        ? SelectTripAsync(active, ct) : Task.CompletedTask;

    private static bool IsActive(FishingTripLocalEntity trip)
        => trip.IsActive == true && trip.NeedsResolution;

    private Task NavigateAsync(string route, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ++_appearance;
        return _navigator.GoToAsync(route, ct);
    }

    /// <summary>Runs the sync service then reloads the list. Used by pull-to-refresh.</summary>
    [RelayCommand]
    private Task SyncAsync(CancellationToken ct) => RunSyncAsync(true, ct);

    /// <summary>Internal sync logic shared by auto-sync and pull-to-refresh.</summary>
    private async Task RunSyncAsync(bool showRefreshSpinner, CancellationToken ct)
    {
        if (!await _syncLock.WaitAsync(0, ct))
        {
            _logger.LogInformation("[VM] SyncCommand skipped — sync already in progress.");
            return;
        }

        _logger.LogInformation("[VM] SyncCommand started.");
        try
        {
            await RefreshTripsAsync(showRefreshSpinner, ct);
            _logger.LogInformation("[VM] SyncCommand finished. Trips loaded: {Count}", Trips.Count);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            _logger.LogWarning(ex, "[VM] SyncCommand: offline/timeout — {Type}: {Message}", ex.GetType().Name, ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[VM] SyncCommand: unexpected error — {Type}: {Message}", ex.GetType().Name, ex.Message);
        }
        finally
        {
            IsRefreshing = false;
            _syncLock.Release();
            _logger.LogInformation("[VM] SyncCommand finally. IsRefreshing reset to false.");
        }
    }

    private async Task RefreshTripsAsync(bool showRefreshSpinner, CancellationToken ct)
    {
        var owner = _refresh?.Owner;
        var reload = _refresh?.Capture();
        if (showRefreshSpinner)
        {
            IsRefreshing = true;
            await LoadDashboardAsync(_appearance, false, ct);
        }

        if (!await CanSyncAsync(showRefreshSpinner, ct) || !IsCurrent(owner)) return;

        if (showRefreshSpinner)
            await _syncOrchestrator.SyncAsync(ct);
        else
            await _syncOrchestrator.RefreshAsync(ct);

        ct.ThrowIfCancellationRequested();
        if (!IsCurrent(owner)) return;
        if (reload is not null)
            await reload(ct);
        if (IsCurrent(owner))
            await LoadDashboardAsync(_appearance, false, ct);
    }

    private async Task<bool> CanSyncAsync(bool requested, CancellationToken ct)
    {
        if (_connectivity.IsInternetAvailable && await _healthClient.IsHealthyAsync(ct))
            return true;

        if (requested && Retry?.HasProblem == true)
            await _interaction.DisplayAlertAsync("Sync unavailable",
                "Couldn’t reach the server. Your changes are saved locally. Tap Retry again when connected.", "OK");
        return false;
    }

    [RelayCommand]
    private Task HistoryCreditAsync() =>
        _interaction.DisplayAlertAsync("Fish catalogue", Catchlogr.Application.Services.FishCatalogue.Credit, "OK");

    /// <summary>Navigates to the add trip page.</summary>
    [RelayCommand]
    private Task AddTripAsync(CancellationToken ct) => OpenFormAsync(false, ct);

    [RelayCommand]
    private Task LogCatchAsync(CancellationToken ct) => OpenFormAsync(true, ct);

    private static string? FormRoute(bool logCatch, List<FishingTripLocalEntity> open)
    {
        if (open.Count == 0) return logCatch ? AppRoutes.FirstCatch : AppRoutes.NewTrip;
        return logCatch && open.FirstOrDefault(IsActive) is { } active ? AppRoutes.NewCatch(active.Id) : null;
    }

    private async Task OpenFormAsync(bool logCatch, CancellationToken ct)
    {
        var appearance = ++_appearance;
        var owner = _refresh?.Owner;
        var open = (await History.ReadAsync(ct)).Where(t => t.NeedsResolution).ToList();
        ct.ThrowIfCancellationRequested();
        if (!IsCurrent(appearance, owner)) return;
        if (FormRoute(logCatch, open) is { } route)
            await NavigateAsync(route, ct);
        else if (await _interaction.DisplayAlertAsync("Resolve previous trips",
            $"End open trips before starting another. Review {open[0].Name}? " +
            "To keep one active, end the others first. Then try again.", "Review", "Cancel")
            && IsCurrent(appearance, owner))
            await OpenDetailsAsync(open[0], ct);
    }

    /// <summary>Synchronizes pending changes when possible and signs out locally.</summary>
    [RelayCommand]
    private async Task LogoutAsync(CancellationToken ct)
    {
        ++_appearance;
        await _syncLock.WaitAsync(ct);
        try
        {
            while (true)
            {
                var preparation = await _logoutService.PrepareAsync(ct);
                if (preparation.Status == LogoutPreparationStatus.Ready)
                    break;

                var decision = await _logoutDialogService.ConfirmAsync(
                    preparation,
                    ct);
                if (decision == LogoutDecision.Cancel)
                    return;

                if (decision == LogoutDecision.SignOutAnyway)
                    break;
            }

            await _logoutService.CompleteAsync(ct);
            ClearHistory();
            await _navigator.GoToAsync(AppRoutes.Login, ct);
        }
        finally
        {
            _syncLock.Release();
        }
    }

    private bool IsDisplayed(FishingTripLocalEntity trip) => IsCurrent(_displayed) && Trips.Contains(trip);

    /// <summary>Navigates to the details page for the selected trip.</summary>
    [RelayCommand]
    private async Task SelectTripAsync(FishingTripLocalEntity trip, CancellationToken ct)
    {
        if (!IsDisplayed(trip)) return;
        await OpenDetailsAsync(trip, ct);
    }

    private async Task OpenDetailsAsync(FishingTripLocalEntity trip, CancellationToken ct)
    {
        // Back and History must expose the list without immediately reopening details.
        _returningFromDetails = true;
        await NavigateAsync(AppRoutes.TripDetails(trip.Id), ct);
    }

    /// <summary>Soft-deletes a trip after confirmation.</summary>
    [RelayCommand]
    private async Task DeleteTripAsync(FishingTripLocalEntity trip, CancellationToken ct)
    {
        if (!IsDisplayed(trip)) return;
        bool confirmed = await _interaction.DisplayAlertAsync(
            "Delete trip",
            $"Delete \"{trip.Name}\"?",
            "Delete",
            "Cancel");

        if (!confirmed || !IsDisplayed(trip)) return;

        await History.DeleteAsync(trip.Id, ct);
        Trips.Remove(trip);
        History.Display(Trips);
    }
}

