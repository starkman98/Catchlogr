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
    private readonly AccountBinding _account;
    private readonly IAppInteraction _interaction;
    private readonly IAppNavigator _navigator;

    private readonly ICatchLocalRepository _catchRepo;
    private readonly ICatchTripRepository _tripRepo;
    private readonly IPhotoCaptureService _photoCaptureService;

    private readonly CatchEditorData _data;
    private object? _scope;
    private Guid _createId = Guid.NewGuid();
    private Guid _tally;
    private Guid _source;
    private CatchLocalEntity? _selected;
    private string? _timing;

    /// <summary>Show the inherited timing and offer an explicit refinement.</summary>
    [ObservableProperty] public partial string? InheritedTiming { get; private set; }

    /// <summary>Whether this detail has uncertain timing to refine.</summary>
    [ObservableProperty] public partial bool CanRefine { get; private set; }

    /// <summary>Use the exact date and time pickers only by choice for uncertain fish.</summary>
    [ObservableProperty] public partial bool ExactTime { get; set; } = true;

    /// <summary>Conversions keep their source identity until a subsequent edit.</summary>
    [ObservableProperty] public partial bool CanChooseSpecies { get; private set; } = true;

    private bool _firstCatch;
    private bool _finished;
    private int _tripLocalId;
    private int _catchLocalId;
    internal TimeZoneInfo DeviceZone { get; init; } = TimeZoneInfo.Local;
    private CancellationTokenSource? _activeLoad;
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
        _account = new(data.Session);
        _data = data;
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
        if (!_account.IsCurrent)
        {
            DiscardAccount();
            return;
        }
        _ = _account.RunAsync(() => OpenDraftAsync(query));
    }

    private Task OpenDraftAsync(IDictionary<string, object> query)
    {
        // An in-flight save or removal owns its path until it completes.
        var scope = _scope;
        var abandoned = !IsBusy && !_finished && _photoChanged ? LocalPhotoPath : null;
        var load = ReadDraftAsync(query);
        return abandoned is null ? load : Task.WhenAll(load, DiscardCapturesAsync(scope, [abandoned]));
    }

    private Task ReadDraftAsync(IDictionary<string, object> query)
    {
        SupersedeLoad();
        _scope = _data.Choices.Scope;
        _finished = false;
        _createId = Guid.NewGuid();
        _ = Picker.RefreshCommand.ExecuteAsync(null);
        _tripLocalId = GetQueryInt(query, "tripLocalId");
        var id = GetQueryInt(query, "catchLocalId");
        var counted = query.ContainsKey("source") || query.ContainsKey("tally");
        _firstCatch = !counted && GetQueryInt(query, "firstCatch") == 1 && _tripLocalId == 0 && id == 0;
        ResetForm();
        if (counted)
        {
            _source = QueryGuid(query, "source");
            _tally = QueryGuid(query, "tally");
            return LoadCatchAsync(0, _loadVersion);
        }
        _catchLocalId = id;
        if (id > 0) return LoadCatchAsync(id, _loadVersion);
        OnPropertyChanged(nameof(IsEditMode));
        return Task.CompletedTask;
    }

    /// <summary>Validates and saves the catch locally, then navigates back.</summary>
    [RelayCommand(CanExecute = nameof(CanSave))]
    private Task SaveAsync(CancellationToken ct) =>
        CanSave ? RunDraftActionAsync(() => SaveFormAsync(ct)) : Task.CompletedTask;

    private async Task RunDraftActionAsync(Func<Task> action)
    {
        if (IsBusy || _finished) return;
        var version = _loadVersion;
        IsBusy = true;
        try
        {
            await _account.RunAsync(action);
        }
        finally
        {
            if (version == _loadVersion) IsBusy = false;
        }
    }

    private async Task SaveFormAsync(CancellationToken ct)
    {
        var version = _loadVersion;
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
            if (!IsCurrent(version)) return;
            _finished = true;
        }
        catch (TripValidationException ex)
        {
            if (!IsCurrent(version)) return;
            await _interaction.DisplayAlertAsync("Validation", ex.Message, "OK");
            return;
        }
        catch (IOException)
        {
            if (!IsCurrent(version)) return;
            await _interaction.DisplayAlertAsync("Save failed", "Couldn’t save the catch on this device. Try again.", "OK");
            return;
        }

        await FinishSaveAsync(version);
    }

    private async Task FinishSaveAsync(int version)
    {
        await _photoCaptureService.DeleteAsync(_localPhotoPathPendingDeletion);
        if (!IsCurrent(version)) return;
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
    private Task CancelAsync() => RunDraftActionAsync(DiscardDraftAsync);

    private async Task DiscardDraftAsync()
    {
        var version = _loadVersion;
        if (!IsCurrent(version)) return;
        if (!string.Equals(LocalPhotoPath, _originalLocalPhotoPath, StringComparison.Ordinal))
            await _photoCaptureService.DeleteAsync(LocalPhotoPath);

        if (!IsCurrent(version)) return;
        _finished = true;
        await _navigator.GoToAsync("..");
    }

    /// <summary>Opens the device camera and stores the captured photo privately.</summary>
    [RelayCommand]
    private Task CapturePhotoAsync() => RunDraftActionAsync(CaptureForDraftAsync);

    private async Task CaptureForDraftAsync()
    {
        var version = _loadVersion;
        if (!IsCurrent(version)) return;
        try
        {
            await ReplacePhotoAsync();
        }
        catch (Exception) when (!IsCurrent(version)) { }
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

    private async Task ReplacePhotoAsync()
    {
        var version = _loadVersion;
        var scope = _scope;
        var previous = _photoChanged ? LocalPhotoPath : null;
        var path = await _photoCaptureService.CaptureAsync();
        if (!IsCurrent(version))
        {
            await DiscardCapturesAsync(scope, [previous, path]);
            return;
        }
        if (path is null) return;
        await RetirePhotoAsync();
        if (IsCurrent(version))
            SetPhoto(path);
        else
            await DiscardCapturesAsync(scope, [path]);
    }

    private async Task DiscardCapturesAsync(object? scope, IEnumerable<string?> paths)
    {
        foreach (var path in paths.OfType<string>())
        {
            if (!_account.IsCurrent || scope != _data.Choices.Scope) return;
            await _photoCaptureService.DeleteAsync(path);
        }
    }

    /// <summary>Removes the selected photo from this catch.</summary>
    [RelayCommand]
    private Task RemovePhotoAsync() => RunDraftActionAsync(RemoveDraftPhotoAsync);

    private async Task RemoveDraftPhotoAsync()
    {
        var version = _loadVersion;
        if (!IsCurrent(version)) return;
        await RetirePhotoAsync();
        if (!IsCurrent(version)) return;

        SetPhoto(null);
    }

    private void SetPhoto(string? path)
    {
        if (!string.IsNullOrWhiteSpace(PhotoUrl))
            PhotoUrlPendingDeletion ??= PhotoUrl;

        _photoChanged = true;
        LocalPhotoPath = path;
        if (path is null) PhotoUrl = null;
        IsPhotoUploadPending = path is not null;
    }

    private async Task RetirePhotoAsync()
    {
        if (!string.IsNullOrWhiteSpace(LocalPhotoPath))
        {
            if (string.Equals(LocalPhotoPath, _originalLocalPhotoPath, StringComparison.Ordinal))
                _localPhotoPathPendingDeletion = LocalPhotoPath;
            else
                await _photoCaptureService.DeleteAsync(LocalPhotoPath);
        }
    }

    private void SupersedeLoad()
    {
        _loadVersion++;
        var previous = _activeLoad;
        _activeLoad = null;
        previous?.Cancel();
    }

    private async Task LoadCatchAsync(int id, int version)
    {
        using var load = new CancellationTokenSource();
        _activeLoad = load;
        CanSave = false;
        IsBusy = true;
        try
        {
            var row = await ReadCatchAsync(id, load.Token);
            if (!IsCurrent(version)) return;
            if (row is not null)
            {
                if (id == 0) _selected = row;
                PopulateForm(row);
                CanSave = true;
            }
        }
        finally
        {
            if (version == _loadVersion)
            {
                _activeLoad = null;
                IsBusy = false;
            }
        }

        if (!CanSave)
            await _interaction.DisplayAlertAsync("Catch unavailable",
                "This catch could not be loaded. Cancel and reopen it to try again.", "OK");
        OnPropertyChanged(nameof(IsEditMode));
    }

    private async Task<CatchLocalEntity?> ReadCatchAsync(int id, CancellationToken ct)
    {
        try
        {
            if (id == 0) return await _data.Counted!.SourceAsync(_tripLocalId, _tally, _source, ct);
            return await _catchRepo.GetByIdAsync(id, ct);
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

        LoadTiming(localCatch);
        Title = IsEditMode ? "Edit Catch" : "Detail a counted fish";
    }

    private void LoadTiming(CatchLocalEntity localCatch)
    {
        CanChooseSpecies = _selected is null;
        _timing = localCatch.TimingJson;
        CanRefine = _timing is not null;
        ExactTime = !CanRefine;
        InheritedTiming = CanRefine ? localCatch.TimingLabel : null;
        _loadedLocal = TimeZoneInfo.ConvertTimeFromUtc(localCatch.CaughtAt ?? DateTime.UtcNow, DeviceZone);
        CaughtDate = _loadedLocal.Date;
        CaughtTimeOfDay = _loadedLocal.TimeOfDay;
    }

    private async Task AddNewCatchAsync(CancellationToken ct)
    {
        var version = _loadVersion;
        DateTime? caughtAtUtc = ExactTime ? CatchInstant(_selected?.CaughtAt) : null;
        var parent = _firstCatch ? null : CatchParent.Require(await _tripRepo.GetByIdAsync(_tripLocalId, ct), caughtAtUtc);
        RequireCurrent(version);
        var localCatch = new CatchLocalEntity
        {
            ClientCreateId = _createId,
            TimingJson = ExactTime ? null : _timing,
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

        if (_selected is { } source)
        {
            localCatch.Species = source.Species;
            localCatch.SpeciesId = source.SpeciesId;
            localCatch.CustomSpeciesId = source.CustomSpeciesId;
            localCatch.DetailOf = source.DetailOf;
            await _data.Counted!.AttachAsync(_scope, localCatch, ct);
            return;
        }
        Picker.Apply(localCatch, Species);
        await SaveIndependentAsync(localCatch, parent, ct);
    }

    private async Task SaveIndependentAsync(CatchLocalEntity localCatch, FishingTripLocalEntity? parent, CancellationToken ct)
    {
        if (_firstCatch)
        {
            ValidateFirstCatch(localCatch);
            await _tripRepo.StartWithCatchAsync(localCatch, ct);
        }
        else if (parent?.IsActive == true && _data.Counted is { } editor)
            await editor.SaveAsync(_scope, parent.Id, token => _catchRepo.AddAsync(localCatch, token), ct);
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

    private bool IsCurrent(int version) =>
        _account.IsCurrent && version == _loadVersion && _scope == _data.Choices.Scope;

    private void RequireCurrent(int version)
    {
        if (!IsCurrent(version))
            throw new TripValidationException("Reopen the trip.");
    }

    private async Task UpdateExistingCatchAsync(CancellationToken ct)
    {
        var version = _loadVersion;
        var localCatch = await _catchRepo.GetByIdAsync(_catchLocalId, ct);
        RequireCurrent(version);
        if (localCatch is null)
            return;

        if (localCatch.TimingJson != _timing)
            throw new TripValidationException("The timing changed. Reopen this catch.");
        DateTime? caughtAtUtc = ExactTime ? CatchInstant(localCatch.CaughtAt) : null;
        localCatch.TimingJson = ExactTime ? null : _timing;
        CatchParent.Require(await _tripRepo.GetByIdAsync(_tripLocalId, ct), caughtAtUtc);
        RequireCurrent(version);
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
        SupersedeLoad();
        _tripLocalId = 0;
        ResetForm();
        OnPropertyChanged(nameof(IsEditMode));
        CanSave = false;
    }

    private void ResetForm()
    {
        _catchLocalId = 0;
        _selected = null;
        _timing = InheritedTiming = null;
        CanChooseSpecies = ExactTime = true;
        CanRefine = false;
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
        Title = _firstCatch ? "First catch of a new trip" : "New Catch";
    }

    private static Guid QueryGuid(IDictionary<string, object> query, string key) =>
        query.TryGetValue(key, out var value) && Guid.TryParse(value?.ToString(), out var id) ? id : Guid.Empty;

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
        return LocalCatchTime.ToUtc(local, DeviceZone);
    }
}
