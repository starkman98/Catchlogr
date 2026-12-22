using Catchlogr.Mobile.Core.Data;
using Catchlogr.Mobile.Core.Services;
using Catchlogr.Mobile.Core.Services.Navigation;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Catchlogr.Contracts.CatchDTOs;
using Catchlogr.Mobile.Core.Services.Photos;
using Catchlogr.Sync.Abstractions;
using Catchlogr.Sync.Entities;
using Catchlogr.Sync.Services;
using System.Collections.ObjectModel;
using Microsoft.Extensions.Logging;

namespace Catchlogr.Mobile.Core.ViewModels;

/// <summary>
/// ViewModel for adding and editing catches for a fishing trip.
/// </summary>
public partial class AddEditCatchViewModel : BaseViewModel
{
    private readonly IAppInteraction _interaction;
    private readonly IAppNavigator _navigator;

    private readonly ICatchLocalRepository _catchRepo;
    private readonly ICatchTripRepository _tripRepo;
    private readonly IPhotoCaptureService _photoCaptureService;

    private bool _firstCatch;
    private bool _saved;
    private int _tripLocalId;
    private int _catchLocalId;
    private int _loadVersion;
    private DateTime _loadedLocal;
    private bool _photoChanged;
    private string? _originalLocalPhotoPath;
    private string? _localPhotoPathPendingDeletion;

    /// <summary>Available bait type names for the picker.</summary>
    public ObservableCollection<string> BaitTypes { get; } = new(Enum.GetNames<BaitType>());

    /// <summary>Offline catalogue search and explicit identification.</summary>
    public SpeciesPickerViewModel Picker { get; }

    [RelayCommand]
    private Task ShowCreditAsync() => _interaction.DisplayAlertAsync(
        "Fish catalogue", Application.Services.FishCatalogue.Credit, "OK");

    /// <summary>Free text for a catch without a catalogue selection.</summary>
    [ObservableProperty] public partial string Species { get; set; } = string.Empty;

    /// <summary>Optional catch length in centimeters.</summary>
    [ObservableProperty] public partial int? Length { get; set; }

    /// <summary>Optional catch weight in grams.</summary>
    [ObservableProperty] public partial int? Weight { get; set; }

    /// <summary>Private on-device path used to preview and upload a captured photo.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PhotoSource))]
    [NotifyPropertyChangedFor(nameof(HasPhoto))]
    public partial string? LocalPhotoPath { get; set; }

    /// <summary>Public URL assigned by the API after photo upload.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PhotoSource))]
    [NotifyPropertyChangedFor(nameof(HasPhoto))]
    public partial string? PhotoUrl { get; set; }

    /// <summary>True when the local photo must be uploaded during the next sync.</summary>
    [ObservableProperty] public partial bool IsPhotoUploadPending { get; set; }

    /// <summary>Old server photo URL to remove after the catch update succeeds.</summary>
    [ObservableProperty] public partial string? PhotoUrlPendingDeletion { get; set; }

    /// <summary>Optional notes for the catch.</summary>
    [ObservableProperty] public partial string? Note { get; set; }

    /// <summary>Local calendar date when the fish was caught.</summary>
    [ObservableProperty] public partial DateTime CaughtDate { get; set; } = DateTime.Today;

    /// <summary>Local time of day when the fish was caught.</summary>
    [ObservableProperty] public partial TimeSpan CaughtTimeOfDay { get; set; } = DateTime.Now.TimeOfDay;

    /// <summary>Optional water depth at the catch location.</summary>
    [ObservableProperty] public partial double? Depth { get; set; }

    /// <summary>Optional GPS latitude for the catch.</summary>
    [ObservableProperty] public partial double? Latitude { get; set; }

    /// <summary>Optional GPS longitude for the catch.</summary>
    [ObservableProperty] public partial double? Longitude { get; set; }

    /// <summary>Optional bait name.</summary>
    [ObservableProperty] public partial string? BaitName { get; set; }

    /// <summary>Optional bait type name.</summary>
    [ObservableProperty] public partial string? BaitType { get; set; }

    /// <summary>Optional bait color.</summary>
    [ObservableProperty] public partial string? BaitColor { get; set; }

    /// <summary>Optional bait weight in grams.</summary>
    [ObservableProperty] public partial int? BaitWeightGrams { get; set; }

    /// <summary>Optional bait length in millimeters.</summary>
    [ObservableProperty] public partial int? BaitLengthMm { get; set; }

    /// <summary>Only new forms and successfully loaded edits can be committed.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    public partial bool CanSave { get; private set; }

    /// <summary>True when editing an existing catch.</summary>
    public bool IsEditMode => _catchLocalId > 0;

    /// <summary>Best available source for the photo preview.</summary>
    public string? PhotoSource => LocalPhotoPath ?? PhotoUrl;

    /// <summary>True when the form currently has a photo.</summary>
    public bool HasPhoto => !string.IsNullOrWhiteSpace(PhotoSource);

    /// <summary>
    /// Initializes a new instance of <see cref="AddEditCatchViewModel"/>.
    /// </summary>
    public AddEditCatchViewModel(
        IAppInteraction interaction,
        IAppNavigator navigator,
        CatchEditorData data,
        IPhotoCaptureService photoCaptureService,
        ILogger<SpeciesPickerViewModel>? pickerLogger = null)
    {
        Picker = new(data.Choices, interaction, data.Preferences, pickerLogger);
        Picker.Invalidated += DiscardAccount;
        _interaction = interaction;
        _navigator = navigator;
        _catchRepo = data.Catches;
        _tripRepo = data.Trips;
        _photoCaptureService = photoCaptureService;
        ResetForm();
    }

    /// <inheritdoc/>
    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        _loadVersion++;
        _ = Picker.RefreshCommand.ExecuteAsync(null);
        _tripLocalId = GetQueryInt(query, "tripLocalId");
        _catchLocalId = GetQueryInt(query, "catchLocalId");

        _firstCatch = GetQueryInt(query, "firstCatch") == 1 && _tripLocalId == 0 && !IsEditMode;
        if (_catchLocalId > 0)
            _ = LoadCatchAsync(_catchLocalId, _loadVersion);
        else
            ResetForm();
    }

    private bool IsBusyOrSaved => IsBusy || _saved;

    /// <summary>Validates and saves the catch locally, then navigates back.</summary>
    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync(CancellationToken ct)
    {
        if (IsBusyOrSaved || !CanSave) return;
        IsBusy = true;
        try
        {
            await SaveFormAsync(ct);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task SaveFormAsync(CancellationToken ct)
    {
        if (ValidationError() is string error)
        {
            await _interaction.DisplayAlertAsync("Validation", error, "OK");
            return;
        }

        try
        {
            if (IsEditMode)
                await UpdateExistingCatchAsync(ct);
            else
                await AddNewCatchAsync(ct);
            _saved = true;
        }
        catch (TripValidationException ex)
        {
            await _interaction.DisplayAlertAsync("Validation", ex.Message, "OK");
            return;
        }
        catch (IOException)
        {
            await _interaction.DisplayAlertAsync("Save failed", "Couldn’t save the catch on this device. Try again.", "OK");
            return;
        }

        await _photoCaptureService.DeleteAsync(_localPhotoPathPendingDeletion);
        _localPhotoPathPendingDeletion = null;
        await _navigator.GoToAsync("..");
    }

    private string? ValidationError()
    {
        if (!_firstCatch && _tripLocalId <= 0)
            return "A catch must belong to a fishing trip.";
        if (!string.IsNullOrWhiteSpace(Picker.Query))
            return "Select a fish or clear the search.";
        if (Picker.IsUnidentified && string.IsNullOrWhiteSpace(Species))
            return "Species is required.";
        return null;
    }

    /// <summary>Navigates back without saving.</summary>
    [RelayCommand]
    private async Task CancelAsync()
    {
        if (IsBusyOrSaved) return;
        if (!string.Equals(LocalPhotoPath, _originalLocalPhotoPath, StringComparison.Ordinal))
            await _photoCaptureService.DeleteAsync(LocalPhotoPath);

        await _navigator.GoToAsync("..");
    }

    /// <summary>Opens the device camera and stores the captured photo privately.</summary>
    [RelayCommand]
    private async Task CapturePhotoAsync()
    {
        try
        {
            var capturedPath = await _photoCaptureService.CaptureAsync();
            if (capturedPath is null)
                return;

            if (!string.IsNullOrWhiteSpace(LocalPhotoPath))
            {
                if (string.Equals(LocalPhotoPath, _originalLocalPhotoPath, StringComparison.Ordinal))
                    _localPhotoPathPendingDeletion = LocalPhotoPath;
                else
                    await _photoCaptureService.DeleteAsync(LocalPhotoPath);
            }

            if (!string.IsNullOrWhiteSpace(PhotoUrl))
                PhotoUrlPendingDeletion ??= PhotoUrl;

            _photoChanged = true;
            LocalPhotoPath = capturedPath;
            IsPhotoUploadPending = true;
        }
        catch (NotSupportedException ex)
        {
            await _interaction.DisplayAlertAsync("Camera unavailable", ex.Message, "OK");
        }
        catch (Exception)
        {
            await _interaction.DisplayAlertAsync(
                "Photo error",
                "The photo could not be captured. Please check the camera permission and try again.",
                "OK");
        }
    }

    /// <summary>Removes the selected photo from this catch.</summary>
    [RelayCommand]
    private async Task RemovePhotoAsync()
    {
        if (!string.IsNullOrWhiteSpace(LocalPhotoPath))
        {
            if (string.Equals(LocalPhotoPath, _originalLocalPhotoPath, StringComparison.Ordinal))
                _localPhotoPathPendingDeletion = LocalPhotoPath;
            else
                await _photoCaptureService.DeleteAsync(LocalPhotoPath);
        }

        if (!string.IsNullOrWhiteSpace(PhotoUrl))
            PhotoUrlPendingDeletion ??= PhotoUrl;

        _photoChanged = true;
        LocalPhotoPath = null;
        PhotoUrl = null;
        IsPhotoUploadPending = false;
    }

    private async Task LoadCatchAsync(int id, int version)
    {
        CanSave = false;
        IsBusy = true;
        try
        {
            var row = await ReadCatchAsync(id);
            if (version != _loadVersion)
                return;
            if (row is not null)
            {
                PopulateForm(row);
                CanSave = true;
            }
        }
        finally
        {
            if (version == _loadVersion)
                IsBusy = false;
        }

        if (!CanSave)
            await _interaction.DisplayAlertAsync("Catch unavailable",
                "This catch could not be loaded. Cancel and reopen it to try again.", "OK");
        OnPropertyChanged(nameof(IsEditMode));
    }

    private async Task<CatchLocalEntity?> ReadCatchAsync(int id)
    {
        try
        {
            return await _catchRepo.GetByIdAsync(id);
        }
        catch (Exception)
        {
            // Use the same unavailable state for read failures and deleted rows.
            return null;
        }
    }

    private void PopulateForm(CatchLocalEntity localCatch)
    {
        _tripLocalId = localCatch.FishingTripLocalId;
        Picker.Load(localCatch);
        Species = localCatch.Species;
        Length = localCatch.Length;
        Weight = localCatch.Weight;
        LocalPhotoPath = localCatch.LocalPhotoPath;
        PhotoUrl = localCatch.PhotoUrl;
        IsPhotoUploadPending = localCatch.IsPhotoUploadPending;
        PhotoUrlPendingDeletion = localCatch.PhotoUrlPendingDeletion;
        _photoChanged = false;
        _originalLocalPhotoPath = localCatch.LocalPhotoPath;
        Note = localCatch.Note;
        Depth = localCatch.Depth;
        Latitude = localCatch.Latitude;
        Longitude = localCatch.Longitude;
        BaitName = localCatch.BaitName;
        BaitType = localCatch.BaitType;
        BaitColor = localCatch.BaitColor;
        BaitWeightGrams = localCatch.BaitWeightGrams;
        BaitLengthMm = localCatch.BaitLengthMm;

        _loadedLocal = DateTime.SpecifyKind(localCatch.CaughtAt, DateTimeKind.Utc).ToLocalTime();
        CaughtDate = _loadedLocal.Date;
        CaughtTimeOfDay = _loadedLocal.TimeOfDay;
        Title = "Edit Catch";
    }

    private async Task AddNewCatchAsync(CancellationToken ct)
    {
        var caughtAtUtc = CatchInstant();
        if (!_firstCatch)
            CatchParent.Require(await _tripRepo.GetByIdAsync(_tripLocalId, ct), caughtAtUtc);
        var localCatch = new CatchLocalEntity
        {
            FishingTripLocalId = _tripLocalId,
            Length = Length,
            Weight = Weight,
            LocalPhotoPath = LocalPhotoPath,
            PhotoUrl = PhotoUrl,
            IsPhotoUploadPending = IsPhotoUploadPending,
            PhotoUrlPendingDeletion = PhotoUrlPendingDeletion,
            Note = Note,
            CaughtAt = caughtAtUtc,
            Depth = Depth,
            Latitude = Latitude,
            Longitude = Longitude,
            BaitName = BaitName,
            BaitType = BaitType,
            BaitColor = BaitColor,
            BaitWeightGrams = BaitWeightGrams,
            BaitLengthMm = BaitLengthMm
        };

        Picker.Apply(localCatch, Species);
        if (_firstCatch)
        {
            ValidateFirstCatch(localCatch);
            await _tripRepo.StartWithCatchAsync(localCatch, ct);
        }
        else
            await _catchRepo.AddAsync(localCatch, ct);
    }

    private static void ValidateFirstCatch(CatchLocalEntity fish)
    {
        var request = fish.ToCreateRequest();
        var validation = new Catchlogr.Application.Validators.CreateCatchRequestValidator().Validate(request);
        if (!validation.IsValid)
            throw new TripValidationException(validation.Errors[0].ErrorMessage);
    }

    private async Task UpdateExistingCatchAsync(CancellationToken ct)
    {
        var localCatch = await _catchRepo.GetByIdAsync(_catchLocalId, ct);
        if (localCatch is null)
            return;

        var caughtAtUtc = CatchInstant(localCatch.CaughtAt);
        CatchParent.Require(await _tripRepo.GetByIdAsync(_tripLocalId, ct), caughtAtUtc);
        localCatch.FishingTripLocalId = _tripLocalId;
        Picker.Apply(localCatch, Species);
        localCatch.Length = Length;
        localCatch.Weight = Weight;
        // An upload may have completed while this form was open.
        if (_photoChanged)
        {
            localCatch.IsPhotoRemovalPending = !IsPhotoUploadPending;
            localCatch.LocalPhotoPath = LocalPhotoPath;
            localCatch.PhotoUrl = null;
            localCatch.IsPhotoUploadPending = IsPhotoUploadPending;
        }
        localCatch.Note = Note;
        localCatch.CaughtAt = caughtAtUtc;
        localCatch.Depth = Depth;
        localCatch.Latitude = Latitude;
        localCatch.Longitude = Longitude;
        localCatch.BaitName = BaitName;
        localCatch.BaitType = BaitType;
        localCatch.BaitColor = BaitColor;
        localCatch.BaitWeightGrams = BaitWeightGrams;
        localCatch.BaitLengthMm = BaitLengthMm;

        await _catchRepo.UpdateAsync(localCatch, ct);
    }

    private void DiscardAccount()
    {
        _loadVersion++;
        _tripLocalId = 0;
        ResetForm();
        CanSave = false;
    }

    private void ResetForm()
    {
        _catchLocalId = 0;
        CanSave = true;
        IsBusy = false;
        Picker.Load(null);
        Species = string.Empty;
        Length = null;
        Weight = null;
        LocalPhotoPath = null;
        PhotoUrl = null;
        IsPhotoUploadPending = false;
        PhotoUrlPendingDeletion = null;
        _photoChanged = false;
        _originalLocalPhotoPath = null;
        _localPhotoPathPendingDeletion = null;
        Note = null;
        CaughtDate = DateTime.Today;
        CaughtTimeOfDay = DateTime.Now.TimeOfDay;
        Depth = null;
        Latitude = null;
        Longitude = null;
        BaitName = null;
        BaitType = null;
        BaitColor = null;
        BaitWeightGrams = null;
        BaitLengthMm = null;
        Title = "New Catch";
        OnPropertyChanged(nameof(IsEditMode));
    }

    private static int GetQueryInt(IDictionary<string, object> query, string key)
    {
        if (!query.TryGetValue(key, out var value))
            return 0;

        return value switch
        {
            int number => number,
            string text when int.TryParse(text, out var parsed) => parsed,
            _ => 0
        };
    }

    private DateTime CatchInstant(DateTime? current = null)
    {
        var local = CaughtDate.Date + CaughtTimeOfDay;
        // The native picker exposes minutes. Avoid reconstructing a DST fold or losing ticks.
        if (current is DateTime original && local.Ticks / TimeSpan.TicksPerMinute ==
            _loadedLocal.Ticks / TimeSpan.TicksPerMinute)
            return DateTime.SpecifyKind(original, DateTimeKind.Utc);
        return DateTime.SpecifyKind(local, DateTimeKind.Local).ToUniversalTime();
    }
}
