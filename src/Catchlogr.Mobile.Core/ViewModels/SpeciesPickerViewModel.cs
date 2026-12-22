using Catchlogr.Application.Services;
using Catchlogr.Sync.Entities;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Catchlogr.Mobile.Core.ViewModels;

/// <summary>Keep search separate from saved text and commit only an explicit selection.</summary>
public sealed partial class SpeciesPickerViewModel : ObservableObject
{
    private CatalogueFish? _chosen;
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
    public string? SpeciesId => _chosen?.Id ?? _loadedId;

    /// <summary>Unidentified records support the existing free-text field.</summary>
    public bool IsUnidentified => SpeciesId is null;

    /// <summary>Current identification or the saved label for an unavailable identity.</summary>
    public string? Selection => SpeciesId is string id
        ? FishCatalogue.Find(id)?.Description ?? $"{_loadedText} · {id}"
        : null;

    /// <summary>Historical text stays visible after classification.</summary>
    [ObservableProperty]
    public partial string? Original { get; private set; }

    partial void OnQueryChanged(string value)
    {
        var matches = FishCatalogue.Search(value);
        Results = matches.Take(8).ToArray();
        Hint = matches.Count switch
        {
            0 when !string.IsNullOrWhiteSpace(value) => "No match. Try another name or clear the search.",
            > 8 => $"Showing 8 of {matches.Count}. Type more to narrow the list.",
            _ => null
        };
    }

    internal void Load(CatchLocalEntity? fish)
    {
        _chosen = null;
        _loadedId = fish?.SpeciesId;
        _loadedText = fish?.Species ?? string.Empty;
        Original = _loadedOriginal = fish?.OriginalSpecies;
        ResetSearch();
    }

    [RelayCommand]
    private void Select(CatalogueFish fish)
    {
        if (_loadedId is null && _loadedText.Length > 0)
            Original ??= _loadedText;
        _chosen = fish;
        ResetSearch();
    }

    /// <summary>Show undo only for a selection made during this edit.</summary>
    public bool CanUndo => _chosen is not null;

    [RelayCommand]
    private void Undo()
    {
        _chosen = null;
        Original = _loadedOriginal;
        ResetSearch();
    }

    private void ResetSearch()
    {
        Query = string.Empty;
        OnPropertyChanged(nameof(SpeciesId));
        OnPropertyChanged(nameof(IsUnidentified));
        OnPropertyChanged(nameof(Selection));
        OnPropertyChanged(nameof(CanUndo));
    }

    internal void Apply(CatchLocalEntity fish, string text)
    {
        if (_chosen is not null)
        {
            fish.OriginalSpecies ??= Original;
            fish.SpeciesId = _chosen.Id;
            fish.Species = _chosen.Name;
        }
        else if (fish.SpeciesId is null && text != _loadedText)
            fish.Species = text.Trim();
    }
}
