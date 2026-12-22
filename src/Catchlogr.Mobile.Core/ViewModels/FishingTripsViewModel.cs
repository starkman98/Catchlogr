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
    public SaveRetry? Retry { get; }

    private readonly IConnectivityService _connectivity;
    private readonly IAppInteraction _interaction;

    private readonly IFishingTripLocalRepository _tripRepo;
    private readonly ISyncOrchestrator _syncOrchestrator;
    private readonly IApiHealthClient _healthClient;
    private readonly ILogoutService _logoutService;
    private readonly ILogoutDialogService _logoutDialogService;
    private readonly IAppNavigator _navigator;
    private readonly ILogger<FishingTripsViewModel> _logger;

    private readonly SemaphoreSlim _syncLock = new(1, 1);

    [ObservableProperty]
    public partial ObservableCollection<FishingTripLocalEntity> Trips { get; set; } = [];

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
        IFishingTripLocalRepository tripRepo,
        ISyncOrchestrator syncOrchestrator,
        IApiHealthClient healthClient,
        ILogoutService logoutService,
        ILogoutDialogService logoutDialogService,
        IAppNavigator navigator,
        ILogger<FishingTripsViewModel> logger,
        SaveRetry? retry = null)
    {
        _connectivity = connectivity;
        Retry = retry;
        _interaction = interaction;
        _tripRepo = tripRepo;
        _syncOrchestrator = syncOrchestrator;
        _healthClient = healthClient;
        _logoutService = logoutService;
        _logoutDialogService = logoutDialogService;
        _navigator = navigator;
        _logger = logger;
        Title = "Fishing Trips";
    }

    /// <summary>Loads all non-deleted trips from the local database.</summary>
    [RelayCommand]
    private async Task LoadTripsAsync()
    {
        if (IsBusy) return;
        try
        {
            IsBusy = true;
            var trips = await _tripRepo.GetAllAsync();
            Trips = new ObservableCollection<FishingTripLocalEntity>(trips);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// Resets the refresh spinner and runs auto-sync. Call from OnAppearing
    /// so a spinner stuck from a previous background/foreground cycle is cleared.
    /// </summary>
    public async Task OnPageAppearingAsync()
    {
        // Ensure spinner is never stuck when the page re-appears
        _interaction.BeginInvokeOnMainThread(() => IsRefreshing = false);
        var resume = !_returningFromDetails;
        _returningFromDetails = false;
        var appearance = ++_appearance;
        await LoadDashboardAsync(appearance, resume);
        await RunSyncAsync(showRefreshSpinner: false);
        if (resume && appearance == _appearance)
            await OpenActiveAsync();
    }

    /// <summary>Resume only while the dashboard is still visible, never over a draft.</summary>
    public Task ResumeActiveAsync() => LoadDashboardAsync(++_appearance, true);

    private async Task LoadDashboardAsync(int appearance, bool resume)
    {
        try
        {
            var rows = await _tripRepo.GetAllAsync();
            if (appearance != _appearance) return;
            Trips = new(rows);
            if (resume) await OpenActiveAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unable to open the local trip dashboard.");
        }
    }

    private Task OpenActiveAsync() => Trips.FirstOrDefault(IsActive) is { } active
        ? SelectTripAsync(active) : Task.CompletedTask;

    private static bool IsActive(FishingTripLocalEntity trip)
        => trip.IsActive == true && trip.NeedsResolution;

    private Task NavigateAsync(string route)
    {
        ++_appearance;
        return _navigator.GoToAsync(route);
    }

    /// <summary>Runs the sync service then reloads the list. Used by pull-to-refresh.</summary>
    [RelayCommand]
    private Task SyncAsync() => RunSyncAsync(showRefreshSpinner: true);

    /// <summary>Internal sync logic shared by auto-sync and pull-to-refresh.</summary>
    private async Task RunSyncAsync(bool showRefreshSpinner)
    {
        if (!await _syncLock.WaitAsync(0))
        {
            _logger.LogInformation("[VM] SyncCommand skipped — sync already in progress.");
            return;
        }

        _logger.LogInformation("[VM] SyncCommand started.");
        try
        {
            if (showRefreshSpinner)
                IsRefreshing = true;

            if (showRefreshSpinner)
                await LoadTripsAsync();

            if (!await CanSyncAsync(showRefreshSpinner))
                return;

            if (showRefreshSpinner)
                await _syncOrchestrator.SyncAsync();
            else
                await _syncOrchestrator.RefreshAsync();

            var syncedTrips = await _tripRepo.GetAllAsync();
            Trips = new ObservableCollection<FishingTripLocalEntity>(syncedTrips);
            _logger.LogInformation("[VM] SyncCommand finished. Trips loaded: {Count}", Trips.Count);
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

    private async Task<bool> CanSyncAsync(bool requested)
    {
        if (_connectivity.IsInternetAvailable && await _healthClient.IsHealthyAsync())
            return true;

        if (requested && Retry?.HasProblem == true)
            await _interaction.DisplayAlertAsync("Sync unavailable",
                "Couldn’t reach the server. Your changes are saved locally. Tap Retry again when connected.", "OK");
        return false;
    }

    /// <summary>Navigates to the add trip page.</summary>
    [RelayCommand]
    private Task AddTripAsync() => OpenFormAsync(logCatch: false);

    [RelayCommand]
    private Task LogCatchAsync() => OpenFormAsync(logCatch: true);

    private async Task OpenFormAsync(bool logCatch)
    {
        var appearance = ++_appearance;
        var open = (await _tripRepo.GetAllAsync()).Where(t => t.NeedsResolution).ToList();
        if (appearance != _appearance) return;
        if (logCatch && open.FirstOrDefault(IsActive) is { } active)
            await NavigateAsync($"AddEditCatchPage?tripLocalId={active.Id}");
        else if (open.Count == 0)
            await NavigateAsync(logCatch ? "AddEditCatchPage?firstCatch=1" : "AddEditFishingTripPage");
        else if (await _interaction.DisplayAlertAsync("Resolve previous trips",
            $"End open trips before starting another. Review {open[0].Name}? " +
            "To keep one active, end the others first. Then try again.", "Review", "Cancel"))
            await SelectTripAsync(open[0]);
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
            Trips.Clear();
            await _navigator.GoToAsync(AppRoutes.Login, ct);
        }
        finally
        {
            _syncLock.Release();
        }
    }

    /// <summary>Navigates to the details page for the selected trip.</summary>
    [RelayCommand]
    private async Task SelectTripAsync(FishingTripLocalEntity trip)
    {
        // Back and History must expose the list without immediately reopening details.
        _returningFromDetails = true;
        await NavigateAsync($"FishingTripDetailsPage?tripLocalId={trip.Id}");
    }

    /// <summary>Soft-deletes a trip after confirmation.</summary>
    [RelayCommand]
    private async Task DeleteTripAsync(FishingTripLocalEntity trip)
    {
        bool confirmed = await _interaction.DisplayAlertAsync(
            "Delete trip",
            $"Delete \"{trip.Name}\"?",
            "Delete",
            "Cancel");

        if (!confirmed) return;

        await _tripRepo.DeleteAsync(trip.Id);
        Trips.Remove(trip);
    }
}

