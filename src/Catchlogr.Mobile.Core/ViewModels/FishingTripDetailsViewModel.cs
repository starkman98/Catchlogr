using Catchlogr.Mobile.Core.Data;
using Catchlogr.Mobile.Core.Services;
using Catchlogr.Mobile.Core.Services.Navigation;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Catchlogr.Application.Weather;
using Catchlogr.Mobile.Core.Presentation;
using Catchlogr.Mobile.Core.Services.Photos;
using Catchlogr.Sync.Abstractions;
using Catchlogr.Sync.Entities;
using System.Collections.ObjectModel;

namespace Catchlogr.Mobile.Core.ViewModels;

/// <summary>
/// ViewModel for displaying one fishing trip and its local catches.
/// </summary>
public partial class FishingTripDetailsViewModel : BaseViewModel
{
    /// <summary>Foreground save recovery shared by both trip screens.</summary>
    public SaveRetry? Retry => _refresh?.Retry;

    /// <summary>Optional species memberships and their live detail totals.</summary>
    public TallyPanel? Tallies { get; }

    private readonly IAppInteraction _interaction;
    private readonly IAppNavigator _navigator;

    private static readonly Uri WeatherProviderUri = new("https://open-meteo.com/");

    private readonly IFishingTripLocalRepository _tripRepo;
    private readonly ICatchLocalRepository _catchRepo;
    private readonly ISyncOrchestrator _syncOrchestrator;
    private readonly IPhotoCaptureService _photoCaptureService;

    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private AccountBinding _account;
    private readonly TripRefresh? _refresh;
    // Reloading the same page preserves its visit. A departure invalidates pending UI work.
    private object? _visit = new();
    private int _loadVersion;
    private int _tripLocalId;

    /// <summary>Optional local reminder time, also retained in history.</summary>
    [ObservableProperty] public partial string? PlanLabel { get; set; }

    /// <summary>Current lifecycle state.</summary>
    [ObservableProperty] public partial string Status { get; set; } = string.Empty;

    /// <summary>Shows end actions on active or unreviewed outings.</summary>
    [ObservableProperty] public partial bool CanEnd { get; set; }

    /// <summary>Shows the explicit legacy resolution option.</summary>
    [ObservableProperty] public partial bool CanKeepActive { get; set; }

    /// <summary>Catches connected to the selected fishing trip.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CatchesCount))]
    public partial ObservableCollection<CatchLocalEntity> Catches { get; set; } = [];

    /// <summary>Display name of the selected fishing trip.</summary>
    [ObservableProperty] public partial string Name { get; set; } = string.Empty;

    /// <summary>Human-readable location name for the selected fishing trip.</summary>
    [ObservableProperty] public partial string? LocationName { get; set; }

    /// <summary>Free-text notes for the selected fishing trip.</summary>
    [ObservableProperty] public partial string? Note { get; set; }

    /// <summary>Local calendar date when the trip started.</summary>
    [ObservableProperty] public partial DateTime StartDate { get; set; } = DateTime.Today;

    /// <summary>Local time of day when the trip started.</summary>
    [ObservableProperty] public partial TimeSpan StartTimeOfDay { get; set; } = DateTime.Now.TimeOfDay;

    /// <summary>True when the selected trip has an end date.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEndDateVisible))]
    public partial bool HasEndDate { get; set; }

    /// <summary>Local calendar date when the trip ended.</summary>
    [ObservableProperty] public partial DateTime EndDate { get; set; } = DateTime.Today;

    /// <summary>Local time of day when the trip ended.</summary>
    [ObservableProperty] public partial TimeSpan EndTimeOfDay { get; set; } = DateTime.Now.TimeOfDay;

    /// <summary>True while the page is running pull-to-refresh sync.</summary>
    [ObservableProperty] public partial bool IsRefreshing { get; set; }

    /// <summary>True when provider weather is available for the selected trip.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConditionsCardAvailable))]
    public partial bool IsWeatherAvailable { get; set; }

    /// <summary>True when a server-calculated moon phase is available.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConditionsCardAvailable))]
    public partial bool IsMoonPhaseAvailable { get; set; }

    /// <summary>Lunar symbol representing the moon phase at the trip start.</summary>
    [ObservableProperty] public partial string MoonPhaseIcon { get; set; } = string.Empty;

    /// <summary>Readable moon-phase name at the trip start.</summary>
    [ObservableProperty] public partial string MoonPhaseName { get; set; } = string.Empty;

    /// <summary>App-native symbol representing the WMO weather condition.</summary>
    [ObservableProperty] public partial string WeatherIcon { get; set; } = string.Empty;

    /// <summary>Readable description of the WMO weather condition.</summary>
    [ObservableProperty] public partial string WeatherCondition { get; set; } = string.Empty;

    /// <summary>Formatted air temperature measured in degrees Celsius.</summary>
    [ObservableProperty] public partial string AirTemperature { get; set; } = string.Empty;

    /// <summary>Formatted wind speed measured in metres per second.</summary>
    [ObservableProperty] public partial string WindSpeed { get; set; } = string.Empty;

    /// <summary>Arrow showing the direction in which the wind travels.</summary>
    [ObservableProperty] public partial string WindDirectionArrow { get; set; } = string.Empty;

    /// <summary>Formatted meteorological direction from which the wind originates.</summary>
    [ObservableProperty] public partial string WindDirectionDegrees { get; set; } = string.Empty;

    /// <summary>Formatted mean sea-level pressure measured in hectopascals.</summary>
    [ObservableProperty] public partial string Pressure { get; set; } = string.Empty;

    /// <summary>Local display time represented by the provider weather sample.</summary>
    [ObservableProperty] public partial string WeatherSampleTime { get; set; } = string.Empty;

    /// <summary>Visible attribution for the weather-data provider.</summary>
    [ObservableProperty] public partial string WeatherAttribution { get; set; } = string.Empty;

    /// <summary>Controls visibility of the end date fields.</summary>
    public bool IsEndDateVisible => HasEndDate;

    /// <summary>Controls visibility of the combined weather and moon-phase card.</summary>
    public bool IsConditionsCardAvailable => IsWeatherAvailable || IsMoonPhaseAvailable;

    /// <summary>Number of catches connected to the selected trip.</summary>
    public long CatchesCount => Catches.Count + (Tallies?.Rows.Sum(row => row.Quick) ?? 0);

    /// <summary>
    /// Set by Shell navigation when opening the trip details page.
    /// </summary>
    public string? TripLocalIdQuery
    {
        set
        {
            if (int.TryParse(value, out var id) && id > 0)
            {
                if (id == _tripLocalId || !TryEnterAccount()) return;
                ++_loadVersion;
                if (_visit is not null) _visit = new();
                Tallies?.Clear();
                _tripLocalId = id;
                if (_refresh?.IsVisible(LoadAsync) == true)
                    _ = OnPageAppearingAsync();
            }
        }
    }

    /// <summary>
    /// Initializes a new instance of <see cref="FishingTripDetailsViewModel"/>.
    /// </summary>
    public FishingTripDetailsViewModel(
        IAppInteraction interaction,
        IAppNavigator navigator,
        IFishingTripLocalRepository tripRepo,
        ICatchLocalRepository catchRepo,
        ISyncOrchestrator syncOrchestrator,
        IPhotoCaptureService photoCaptureService,
        TripRefresh? refresh = null,
        TallyPanel? tallies = null)
    {
        _refresh = refresh;
        _account = refresh?.Bind() ?? new(null);
        Tallies = tallies;
        _interaction = interaction;
        _navigator = navigator;
        _tripRepo = tripRepo;
        _catchRepo = catchRepo;
        _syncOrchestrator = syncOrchestrator;
        _photoCaptureService = photoCaptureService;
        Title = "Trip Details";
    }

    // Explicit entry may resume this user after restart. Pending commands retain their original owner.
    private bool TryEnterAccount()
    {
        if (_account.IsCurrent) return true;
        var next = _refresh?.Bind();
        if (next is not { IsCurrent: true } || next.Owner?.UserId != _account.Owner?.UserId) return false;
        if (_visit is not null) _visit = new();
        _account = next;
        return true;
    }

    /// <summary>Register for completion of the local-first dashboard refresh.</summary>
    public Task OnPageAppearingAsync(CancellationToken ct = default)
    {
        if (!TryEnterAccount()) return Task.CompletedTask;
        _visit ??= new();
        _refresh?.Show(_tripLocalId, LoadAsync);
        return LoadAsync(ct);
    }

    /// <summary>Ignore late reads while History or an editor is visible.</summary>
    public void OnPageDisappearing()
    {
        ++_loadVersion;
        _visit = null;
        _refresh?.Hide(LoadAsync);
        Tallies?.Clear();
    }

    private bool IsCurrent(int version, AccountActivation? owner)
        => version == _loadVersion && (_refresh is null || _refresh.IsCurrent(owner));

    /// <summary>Reloads the selected trip and its catches from the local database.</summary>
    public Task LoadAsync(CancellationToken ct = default) => _account.RunAsync(() => LoadTripAsync(ct));

    private async Task LoadTripAsync(CancellationToken ct)
    {
        var id = _tripLocalId;
        if (id <= 0) return;
        var version = ++_loadVersion;
        var owner = _account.Owner;

        await WaitForTapsAsync(owner, id, ct);
        if (!IsCurrent(version, owner)) return;
        var trip = await _tripRepo.GetByIdAsync(id, ct);
        ct.ThrowIfCancellationRequested();
        if (trip is null || !IsCurrent(version, owner)) return;
        var catches = await _catchRepo.GetByTripIdAsync(id, ct);
        ct.ThrowIfCancellationRequested();
        if (!IsCurrent(version, owner)) return;

        if (Tallies is not null)
        {
            var rows = await Tallies.ReadAsync(id, catches, ct);
            ct.ThrowIfCancellationRequested();
            if (!IsCurrent(version, owner)) return;
            Tallies.Display(trip, rows, LoadAsync, owner?.Taps);
        }
        DisplayTrip(trip);
        Catches = new ObservableCollection<CatchLocalEntity>(catches);
    }

    private void DisplayTrip(FishingTripLocalEntity trip)
    {
        Status = trip.Status;
        PlanLabel = trip.PlannedEndTime is DateTime plan
            ? $"Planned end · {DateTime.SpecifyKind(plan, DateTimeKind.Utc).ToLocalTime():g}"
            : null;
        CanEnd = trip.NeedsResolution;
        CanKeepActive = CanEnd && trip.IsActive is null;
        Name = trip.Name;
        LocationName = trip.LocationName;
        Note = trip.Note;
        PopulateWeather(trip);
        PopulateMoonPhase(trip);

        var localStart = trip.StartTime.ToLocalTime();
        StartDate = localStart.Date;
        StartTimeOfDay = localStart.TimeOfDay;

        HasEndDate = trip.EndTime.HasValue;
        if (trip.EndTime.HasValue)
        {
            var localEnd = trip.EndTime.Value.ToLocalTime();
            EndDate = localEnd.Date;
            EndTimeOfDay = localEnd.TimeOfDay;
        }

        Title = trip.Name;
    }

    [RelayCommand]
    private Task EndTripAsync(CancellationToken ct) => ResolveAsync(false, DateTime.UtcNow, ct);

    [RelayCommand]
    private Task EndUnknownAsync(CancellationToken ct) => ResolveAsync(false, null, ct);

    [RelayCommand]
    private Task KeepActiveAsync(CancellationToken ct) => ResolveAsync(true, null, ct);

    private static Task WaitForTapsAsync(AccountActivation? owner, int trip, CancellationToken ct) =>
        owner?.Taps.Pending(trip).WaitAsync(ct) ?? Task.CompletedTask;

    private async Task<FishingTripLocalEntity?> ReadForResolutionAsync(int id, AccountActivation? owner, CancellationToken ct)
    {
        await WaitForTapsAsync(owner, id, ct);
        if (!IsSelected(id, owner)) return null;
        var trip = await _tripRepo.GetByIdAsync(id, ct);
        return IsSelected(id, owner) ? trip : null;
    }

    private Task ResolveAsync(bool active, DateTime? end, CancellationToken ct) =>
        _account.RunAsync(() => ResolveTripAsync(active, end, ct));

    private bool IsSelected(int id, AccountActivation? owner) =>
        _visit is not null && id == _tripLocalId && _account.Owner == owner && _account.IsCurrent;

    private bool IsCurrentVisit(object? visit) =>
        visit is not null && visit == _visit && _account.IsCurrent;

    private async Task ResolveTripAsync(bool active, DateTime? end, CancellationToken ct)
    {
        if (IsBusy) return;
        var id = _tripLocalId;
        var owner = _account.Owner;
        var visit = _visit;
        var closing = active ? null : owner?.Taps;
        if (closing?.TryStopInput(id) == false) return;
        IsBusy = true;
        try
        {
            var trip = await ReadForResolutionAsync(id, owner, ct);
            if (trip is not { NeedsResolution: true }) return;
            var wasActive = trip.IsActive == true;
            trip.EndTime = end;
            trip.IsActive = active;
            await _tripRepo.UpdateAsync(trip, ct);
            closing = null; // A later reload or navigation failure must not reopen input.
            await ReloadResolvedAsync((id, owner), visit, wasActive && !active, ct);
        }
        catch (TripValidationException ex)
        {
            if (IsCurrentVisit(visit)) await _interaction.DisplayAlertAsync("Trip", ex.Message, "OK");
        }
        finally
        {
            closing?.ResumeInput(id);
            IsBusy = false;
        }
    }

    private async Task ReloadResolvedAsync((int Id, AccountActivation? Owner) trip, object? visit,
        bool returnToTrips, CancellationToken ct)
    {
        if (!IsSelected(trip.Id, trip.Owner)) return;
        await LoadAsync(ct);
        if (returnToTrips && IsCurrentVisit(visit)) await ReturnToTripsAsync();
    }

    private void PopulateWeather(FishingTripLocalEntity trip)
    {
        IsWeatherAvailable = trip.WeatherSampleTimeUtc.HasValue;

        if (!IsWeatherAvailable)
        {
            WeatherIcon = string.Empty;
            WeatherCondition = string.Empty;
            AirTemperature = string.Empty;
            WindSpeed = string.Empty;
            WindDirectionArrow = string.Empty;
            WindDirectionDegrees = string.Empty;
            Pressure = string.Empty;
            WeatherSampleTime = string.Empty;
            WeatherAttribution = string.Empty;
            return;
        }

        WeatherIcon = WeatherPresentationFormatter.GetConditionIcon(trip.WeatherCode);
        WeatherCondition = WmoWeatherCodeDescriptions.GetDescription(trip.WeatherCode);
        AirTemperature = WeatherPresentationFormatter.FormatTemperature(trip.AirTemperatureC);
        WindSpeed = WeatherPresentationFormatter.FormatWindSpeed(trip.WindSpeedMps);
        WindDirectionArrow = WeatherPresentationFormatter.GetWindDirectionArrow(trip.WindDirectionDegrees);
        WindDirectionDegrees = WeatherPresentationFormatter.FormatWindDirectionDegrees(trip.WindDirectionDegrees);
        Pressure = WeatherPresentationFormatter.FormatPressure(trip.PressureHpa);
        WeatherSampleTime = WeatherPresentationFormatter.FormatSampleTime(trip.WeatherSampleTimeUtc!.Value);
        WeatherAttribution = WeatherPresentationFormatter.FormatAttribution(trip.WeatherProvider);
    }

    private void PopulateMoonPhase(FishingTripLocalEntity trip)
    {
        MoonPhaseIcon = MoonPhasePresentationFormatter.GetIcon(trip.MoonPhase);
        MoonPhaseName = MoonPhasePresentationFormatter.GetDisplayName(trip.MoonPhase);
        IsMoonPhaseAvailable = !string.IsNullOrEmpty(MoonPhaseIcon);
    }

    /// <summary>Opens the weather provider's website for attribution details.</summary>
    [RelayCommand]
    private async Task OpenWeatherProviderAsync()
        => await _interaction.OpenUriAsync(WeatherProviderUri);

    /// <summary>Runs a full sync and reloads the selected trip and its catches.</summary>
    [RelayCommand]
    private async Task SyncAsync()
    {
        var visit = _visit;
        if (!IsCurrentVisit(visit) || !await _syncLock.WaitAsync(0))
            return;

        try
        {
            IsRefreshing = true;
            await _syncOrchestrator.SyncAsync();
            if (IsCurrentVisit(visit)) await LoadAsync();
        }
        catch (OperationCanceledException)
        {
            // The account was closed during refresh.
        }
        finally
        {
            IsRefreshing = false;
            _syncLock.Release();
        }
    }

    private Task NavigateAsync(string route) =>
        IsCurrentVisit(_visit) ? _navigator.GoToAsync(route) : Task.CompletedTask;

    /// <summary>Returns to the list for its guarded sign-out flow.</summary>
    [RelayCommand]
    private Task ReturnToTripsAsync() => NavigateAsync("..");

    /// <summary>Navigates to the edit page for the selected trip.</summary>
    [RelayCommand]
    private Task EditTripAsync()
        => NavigateAsync($"AddEditFishingTripPage?localId={_tripLocalId}");

    /// <summary>Navigates to the add catch page for the selected trip.</summary>
    [RelayCommand]
    private Task AddCatchAsync()
        => NavigateAsync(AppRoutes.NewCatch(_tripLocalId));

    [RelayCommand]
    private Task DetailAsync(TallyRow row)
    {
        if (Tallies?.CanDetail(row) != true || row.Selected is not { } choice) return Task.CompletedTask;
        return NavigateAsync($"{AppRoutes.NewCatch(_tripLocalId)}&tally={choice.Tally}&source={choice.Addition}");
    }

    /// <summary>Navigates to the edit catch page for the selected catch.</summary>
    [RelayCommand]
    private Task SelectCatchAsync(CatchLocalEntity localCatch) =>
        IsDisplayed(localCatch)
            ? NavigateAsync($"AddEditCatchPage?tripLocalId={_tripLocalId}&catchLocalId={localCatch.Id}")
            : Task.CompletedTask;

    private bool IsDisplayed(CatchLocalEntity fish) =>
        fish.FishingTripLocalId == _tripLocalId && Catches.Contains(fish);

    /// <summary>Soft-deletes a catch after confirmation.</summary>
    [RelayCommand]
    private Task DeleteCatchAsync(CatchLocalEntity localCatch) =>
        _account.RunAsync(() => ConfirmDeleteAsync(localCatch));

    private async Task ConfirmDeleteAsync(CatchLocalEntity localCatch)
    {
        var account = _account;
        var visit = _visit;
        bool CanDelete() => IsCurrentVisit(visit) && IsDisplayed(localCatch);
        if (!CanDelete()) return;
        var confirmed = await _interaction.DisplayAlertAsync(
            "Delete catch",
            $"Delete \"{localCatch.Species}\"?",
            "Delete",
            "Cancel");

        if (!confirmed || !CanDelete())
            return;

        await _catchRepo.DeleteAsync(localCatch.Id);
        if (!account.IsCurrent) return;
        await _photoCaptureService.DeleteAsync(localCatch.LocalPhotoPath);
        if (IsCurrentVisit(visit)) await LoadAsync();
    }
}
