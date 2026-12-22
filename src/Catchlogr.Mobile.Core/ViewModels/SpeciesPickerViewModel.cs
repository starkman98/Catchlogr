using Catchlogr.Application.Services;
using Catchlogr.Contracts.CatchDTOs;
using Catchlogr.Mobile.Core.Data;
using Catchlogr.Mobile.Core.Services;
using Catchlogr.Sync.Abstractions;
using Catchlogr.Sync.Entities;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;

namespace Catchlogr.Mobile.Core.ViewModels;

/// <summary>Keep search separate from saved text and commit only an explicit selection.</summary>
public sealed partial class SpeciesPickerViewModel : ObservableObject
{
    private readonly ICustomSpeciesStore? _store;
    private readonly IAppInteraction? _ui;
    private object? _editingScope;

    /// <summary>Observe account closure without keeping discarded pages alive.</summary>
    public SpeciesPickerViewModel(ICustomSpeciesStore? store = null, IAppInteraction? ui = null)
    {
        _store = store;
        _ui = ui;
        WeakReferenceMessenger.Default.Register<SpeciesPickerViewModel, AccountClosed>(this,
            static (picker, closed) => picker.AccountClosed(closed.Scope));
    }

    internal event Action? Invalidated;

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
        _editingScope = _scope = null;
        _choices = [];
        PrivateError = null;
        Load(null);
        Invalidated?.Invoke();
    }

    private CatalogueFish? _chosen;
    private PrivateChoice? _private;
    private Guid? _loadedCustom;
    private List<PrivateChoice> _choices = [];
    private object? _scope;
    private int _version;
    private int _searchVersion;
    private bool Current => _scope is not null && _scope == _store?.Scope;
    private bool LoadedIdentity => _loadedId is not null || _loadedCustom is not null;
    private bool IsCurrent(int version) => version == _version && Current;

    /// <summary>Account choices matching the search, including names identical to accepted taxa.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<PrivateChoice> PrivateResults { get; private set; } = [];

    /// <summary>Show creation only while searching in an active account.</summary>
    [ObservableProperty]
    public partial bool ShowCreate { get; private set; }

    /// <summary>Indicate a failed private read or write without losing the search.</summary>
    [ObservableProperty]
    public partial string? PrivateError { get; private set; }

    [RelayCommand]
    private async Task RefreshAsync(CancellationToken ct)
    {
        var version = ++_version;
        var scope = _editingScope = _store?.Scope;
        _scope = null;
        _choices = [];
        PrivateError = null;
        SearchPrivate(Query);
        if (scope is null) return;
        try
        {
            var rows = await _store!.ListAsync(ct);
            if (version != _version || scope != _store.Scope) return;
            _scope = scope;
            _choices = rows.ConvertAll(row => new PrivateChoice(row));
            OnQueryChanged(Query);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            if (version == _version) PrivateError = "Could not read private species. Reopen this catch to retry.";
        }
    }

    private void SearchPrivate(string value)
    {
        var term = value.Trim().Normalize();
        ShowCreate = term.Length > 0 && Current;
        PrivateResults = ShowCreate
            ? _choices.Where(c => c.Entry.Name.Normalize().Contains(term, StringComparison.OrdinalIgnoreCase))
                .OrderBy(c => c.Entry.Name).ThenBy(c => c.Entry.Id).ToArray()
            : [];
    }

    [RelayCommand]
    private async Task CreatePrivateAsync(CancellationToken ct)
    {
        if (!Current) return;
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
            if (search == _searchVersion) SelectPrivate(choice);
            else SearchPrivate(Query);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            if (version == _version) PrivateError = "Could not save this private species. Try again.";
        }
    }

    [RelayCommand]
    private void SelectPrivate(PrivateChoice choice)
    {
        if (_scope != _store?.Scope || !_choices.Contains(choice)) return;
        _private = choice;
        _chosen = null;
        CommitChoice();
    }

    private string? _loadedOriginal;
    private string? _loadedId;
    private string _loadedText = string.Empty;

    /// <summary>Text to look up in the offline index.</summary>
    [ObservableProperty]
    public partial string Query { get; set; } = string.Empty;

    /// <summary>Ranked candidates including scientific names for disambiguation.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<CatalogueFish> Results { get; private set; } = [];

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
        SearchPrivate(value);
        var matches = FishCatalogue.Search(value);
        Results = matches.Take(8).ToArray();
        Hint = matches.Count switch
        {
            0 when PrivateResults.Count == 0 && !string.IsNullOrWhiteSpace(value) => "No match. Try another name or clear the search.",
            > 8 => $"Showing 8 of {matches.Count}. Type more to narrow the list.",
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
    private void Select(CatalogueFish fish)
    {
        _chosen = fish;
        _private = null;
        CommitChoice();
    }

    private void CommitChoice()
    {
        if (!LoadedIdentity && _loadedText.Length > 0)
            Original ??= _loadedText;
        ResetSearch();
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
