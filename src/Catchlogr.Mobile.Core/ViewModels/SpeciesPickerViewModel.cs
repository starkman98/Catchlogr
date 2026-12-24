using Catchlogr.Application.Services;
using Catchlogr.Contracts.CatchDTOs;
using Catchlogr.Mobile.Core.Data;
using Catchlogr.Mobile.Core.Services;
using Catchlogr.Sync.Abstractions;
using Catchlogr.Sync.Entities;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.Logging;

namespace Catchlogr.Mobile.Core.ViewModels;

/// <summary>Keep search separate from saved text and commit only an explicit selection.</summary>
public sealed partial class SpeciesPickerViewModel : ObservableObject
{
    private readonly ILogger<SpeciesPickerViewModel>? _logger;
    private readonly ICustomSpeciesStore? _store;
    private readonly IAppInteraction? _ui;
    private readonly ISpeciesPreferences? _preferences;
    private readonly Dictionary<string, SpeciesPreference> _history = new();
    private readonly SemaphoreSlim _writes = new(1, 1);
    private SpeciesResult[] _matches = [];
    private const int PageSize = 8;
    private int _limit = PageSize;
    private object? _editingScope;

    /// <summary>Observe account closure without keeping discarded pages alive.</summary>
    public SpeciesPickerViewModel(ICustomSpeciesStore? store = null, IAppInteraction? ui = null,
        ISpeciesPreferences? preferences = null, ILogger<SpeciesPickerViewModel>? logger = null)
    {
        _logger = logger;
        _store = store;
        _ui = ui;
        _preferences = preferences;
        WeakReferenceMessenger.Default.Register<SpeciesPickerViewModel, AccountClosed>(this,
            static (picker, closed) => picker.AccountClosed(closed.Scope));
    }

    internal event Action? Invalidated;

    private void LogFailure(string operation, Exception error) =>
        _logger?.LogWarning("Species picker {Operation} failed ({ErrorType}).", operation, error.GetType().Name);

    private void AccountClosed(object scope)
    {
        if (_editingScope != scope) return;
        if (_ui is null) ClearAccount(scope);
        else _ui.BeginInvokeOnMainThread(() => ClearAccount(scope));
    }

    private void ClearAccount(object scope)
    {
        if (_editingScope != scope) return;
        _version++;
        _editingScope = null;
        _reading = false;
        ResetChoices();
        Load(null);
        UpdateResults();
        Invalidated?.Invoke();
    }

    private void ResetChoices()
    {
        _privateReady = false;
        _choices = [];
        _history.Clear();
        CanFavourite = false;
        ReadError = null;
        PrivateError = null;
    }

    private CatalogueFish? _chosen;
    private PrivateChoice? _private;
    private Guid? _loadedCustom;
    private List<PrivateChoice> _choices = [];
    private bool _privateReady;
    private bool _reading;
    private int _version;
    private int _searchVersion;
    private bool Current => _editingScope is not null && _editingScope == _store?.Scope;
    private bool LoadedIdentity => _loadedId is not null || _loadedCustom is not null;
    private bool IsCurrent(int version) => version == _version && Current;

    /// <summary>Hide favourite controls until the saved state is known.</summary>
    [ObservableProperty]
    public partial bool CanFavourite { get; private set; }

    /// <summary>Keep read failures visible while the user continues searching.</summary>
    [ObservableProperty]
    public partial string? ReadError { get; private set; }

    /// <summary>Offer the next page without discarding earlier matches.</summary>
    [ObservableProperty]
    public partial bool HasMore { get; private set; }

    /// <summary>Show creation only while searching in an active account.</summary>
    [ObservableProperty]
    public partial bool ShowCreate { get; private set; }

    /// <summary>Report validation and write failures without losing the search.</summary>
    [ObservableProperty]
    public partial string? PrivateError { get; private set; }

    [RelayCommand]
    internal async Task RefreshAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var version = ++_version;
        var scope = _editingScope = _store?.Scope;
        _reading = scope is not null;
        ResetChoices();
        UpdateResults();
        if (scope is null) return;
        try
        {
            await LoadChoicesAsync(version, ct);
            if (IsCurrent(version)) await LoadPreferencesAsync(scope, version, ct);
        }
        finally
        {
            if (version == _version)
            {
                _reading = false;
                UpdateResults();
            }
        }
    }

    private async Task LoadChoicesAsync(int version, CancellationToken ct)
    {
        try
        {
            var rows = await _store!.ListAsync(ct);
            ct.ThrowIfCancellationRequested();
            if (!IsCurrent(version)) return;
            _choices = rows.ConvertAll(row => new PrivateChoice(row));
            _privateReady = true;
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            LogFailure("read private choices", error);
            if (IsCurrent(version)) ReadError = "Could not read private species. Reopen this catch to retry.";
        }
    }

    private async Task LoadPreferencesAsync(object scope, int version, CancellationToken ct)
    {
        if (_preferences is null) return;
        try
        {
            var entries = await _preferences.ReadAsync(scope, ct);
            ct.ThrowIfCancellationRequested();
            if (!IsCurrent(version)) return;
            // A private choice can be created and recorded before this snapshot arrives.
            foreach (var entry in entries) _history.TryAdd(entry.Key, entry);
            CanFavourite = true;
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            LogFailure("read preferences", error);
            if (IsCurrent(version)) ReadError = "Could not read all picker data. Reopen this catch to retry.";
        }
    }

    [RelayCommand]
    private async Task CreatePrivateAsync(CancellationToken ct)
    {
        if (!_privateReady || !Current) return;
        if (PrivateSpeciesName.Normalize(Query) is not string name)
        {
            PrivateError = "Enter a name with a letter, up to 100 characters.";
            return;
        }

        var version = _version;
        var search = _searchVersion;
        var choice = new PrivateChoice(new CustomSpeciesDto(Guid.NewGuid(), name));
        try
        {
            await _store!.AddAsync(choice.Entry, ct);
            if (!IsCurrent(version)) return;
            _choices.Add(choice);
            if (search == _searchVersion)
                await ChooseAsync(new SpeciesResult(null, choice, _history), ct);
            else UpdateResults();
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            LogFailure("create private choice", error);
            if (version == _version) PrivateError = "Could not save this private species. Try again.";
        }
    }

    [RelayCommand]
    private async Task ToggleFavouriteAsync(SpeciesResult result, CancellationToken ct)
    {
        if (!CanFavourite || !Results.Contains(result)) return;
        await RememberAsync(result, !result.Favourite, ct);
    }

    private async Task RememberAsync(SpeciesResult result, bool? favourite, CancellationToken ct)
    {
        if (_preferences is null) return;
        var version = _version;
        await _writes.WaitAsync(ct);
        try
        {
            if (!IsCurrent(version)) return;
            var state = await _preferences.UpdateAsync(_editingScope!, result.Key, favourite, ct);
            if (!IsCurrent(version)) return;
            _history[result.Key] = state;
            PrivateError = null;
            UpdateResults();
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            LogFailure(favourite.HasValue ? "update favourite" : "record selection", error);
            if (IsCurrent(version)) PrivateError = "Could not update favourites and recents. Try again.";
        }
        finally { _writes.Release(); }
    }

    private string? _loadedOriginal;
    private string? _loadedId;
    private string _loadedText = string.Empty;

    /// <summary>Text to look up in the offline index.</summary>
    [ObservableProperty]
    public partial string Query { get; set; } = string.Empty;

    /// <summary>Ranked candidates including scientific names for disambiguation.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<SpeciesResult> Results { get; private set; } = [];

    /// <summary>Search guidance for partial or unmatched terms.</summary>
    [ObservableProperty]
    public partial string? Hint { get; private set; }

    /// <summary>The source reference survives label changes and unavailable catalogue entries.</summary>
    public string? SpeciesId => CanUndo ? _chosen?.Id : _loadedId;

    /// <summary>The private identity is mutually exclusive with the source LSID.</summary>
    public Guid? CustomSpeciesId => CanUndo ? _private?.Entry.Id : _loadedCustom;

    /// <summary>Unidentified records support the existing free-text field.</summary>
    public bool IsUnidentified => SpeciesId is null && CustomSpeciesId is null;

    /// <summary>Current identification or the saved label for an unavailable identity.</summary>
    public string? Selection => CustomSpeciesId is Guid custom
        ? (_private ?? new PrivateChoice(new(custom, _loadedText))).Description
        : SpeciesId is string id
        ? FishCatalogue.Find(id)?.Description ?? $"{_loadedText} · {id}"
        : null;

    /// <summary>Historical text stays visible after classification.</summary>
    [ObservableProperty]
    public partial string? Original { get; private set; }

    partial void OnQueryChanged(string value)
    {
        _searchVersion++;
        PrivateError = null;
        _limit = PageSize;
        UpdateResults();
    }

    internal bool ExistingOnly { get; set; }

    private void UpdateResults()
    {
        ShowCreate = !ExistingOnly && _privateReady && Current && !string.IsNullOrWhiteSpace(Query);
        _matches = _reading ? [] : SpeciesResult.Rank(Query, _choices, _history);
        ShowResults();
    }

    [RelayCommand]
    private void More()
    {
        _limit += PageSize;
        ShowResults();
    }

    private void ShowResults()
    {
        Results = _matches.Take(_limit).ToArray();
        HasMore = _matches.Length > _limit;
        Hint = _matches.Length switch
        {
            0 when _reading => "Loading fish…",
            0 => "No match. Try another name or clear the search.",
            _ when HasMore => $"Showing {_limit} of {_matches.Length}. Type more to narrow the list.",
            _ => null
        };
    }

    internal void Load(CatchLocalEntity? fish)
    {
        _chosen = null;
        _private = null;
        _loadedCustom = fish?.CustomSpeciesId;
        _loadedId = fish?.SpeciesId;
        _loadedText = fish?.Species ?? string.Empty;
        Original = _loadedOriginal = fish?.OriginalSpecies;
        ResetSearch();
    }

    [RelayCommand]
    private async Task SelectAsync(SpeciesResult result, CancellationToken ct)
    {
        if (!Results.Contains(result)) return;
        if (_editingScope != _store?.Scope) return;
        await ChooseAsync(result, ct);
    }

    private async Task ChooseAsync(SpeciesResult result, CancellationToken ct)
    {
        _chosen = result.Fish;
        _private = result.Private;
        if (!LoadedIdentity && _loadedText.Length > 0)
            Original ??= _loadedText;
        ResetSearch();
        await RememberAsync(result, favourite: null, ct);
    }

    /// <summary>Show undo only for a selection made during this edit.</summary>
    public bool CanUndo => _chosen is not null || _private is not null;

    [RelayCommand]
    private void Undo()
    {
        _chosen = null;
        _private = null;
        Original = _loadedOriginal;
        ResetSearch();
    }

    private void ResetSearch()
    {
        if (Query.Length == 0 && _limit > PageSize)
        {
            _limit = PageSize;
            ShowResults();
        }
        Query = string.Empty;
        OnPropertyChanged(nameof(CustomSpeciesId));
        OnPropertyChanged(nameof(SpeciesId));
        OnPropertyChanged(nameof(IsUnidentified));
        OnPropertyChanged(nameof(Selection));
        OnPropertyChanged(nameof(CanUndo));
    }

    internal void Apply(CatchLocalEntity fish, string text)
    {
        if (CanUndo)
        {
            fish.OriginalSpecies ??= Original;
            fish.SpeciesId = SpeciesId;
            fish.CustomSpeciesId = CustomSpeciesId;
            fish.Species = _chosen?.Name ?? _private!.Entry.Name;
        }
        else if (IsUnidentified && text != _loadedText)
        {
            if (fish is { SpeciesId: null, CustomSpeciesId: null })
                fish.Species = text.Trim();
        }
    }
}
