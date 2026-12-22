using Catchlogr.Sync.Entities;
using Catchlogr.Sync.Abstractions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Globalization;

namespace Catchlogr.Mobile.Core.ViewModels;

/// <summary>Filter one account's local dashboard snapshot without changing active trip discovery.</summary>
public sealed partial class TripHistory : ObservableObject
{
    private IReadOnlyList<FishingTripLocalEntity> _rows = [];

    /// <summary>Create one dashboard's local query and picker state.</summary>
    public TripHistory(IFishingTripLocalRepository trips, SpeciesPickerViewModel picker)
    {
        _trips = trips;
        Picker = picker;
        Picker.ExistingOnly = true;
        Picker.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName != nameof(Picker.Selection)) return;
            Choosing = false;
            Filter();
        };
    }

    private readonly IFishingTripLocalRepository _trips;

    internal Task<List<FishingTripLocalEntity>> ReadAsync(CancellationToken ct) => _trips.GetAllAsync(ct);

    internal Task DeleteAsync(int id, CancellationToken ct) => _trips.DeleteAsync(id, ct);

    /// <summary>Ranked local species, including private choices.</summary>
    public SpeciesPickerViewModel Picker { get; }

    /// <summary>Whether the scrollable filter panel is open.</summary>
    [ObservableProperty] public partial bool Editing { get; private set; }

    /// <summary>Expand the shared fish picker on demand.</summary>
    [ObservableProperty] public partial bool Choosing { get; private set; }

    /// <summary>Part of the named water or destination.</summary>
    [ObservableProperty] public partial string Water { get; set; } = "";

    /// <summary>Local calendar day or first date in a range.</summary>
    [ObservableProperty] public partial string From { get; set; } = "";

    /// <summary>Optional last local calendar day, inclusive.</summary>
    [ObservableProperty] public partial string Through { get; set; } = "";

    /// <summary>Matching trips, newest first, with whole-trip counts.</summary>
    [ObservableProperty] public partial IReadOnlyList<FishingTripLocalEntity> Results { get; private set; } = [];

    /// <summary>Visible result count or actionable date guidance.</summary>
    [ObservableProperty] public partial string Summary { get; private set; } = "";

    /// <summary>Explain the difference between empty storage and a filter with no matches.</summary>
    [ObservableProperty] public partial string EmptyMessage { get; private set; } = "";

    partial void OnWaterChanged(string value) => Filter();
    partial void OnFromChanged(string value) => Filter();
    partial void OnThroughChanged(string value) => Filter();

    [RelayCommand]
    private void Toggle()
    {
        Choosing = false;
        Editing = !Editing;
    }

    [RelayCommand]
    private void Choose() => Choosing = !Choosing;

    [RelayCommand]
    internal void Reset()
    {
        Water = From = Through = "";
        Picker.Load(null);
    }

    internal void Clear()
    {
        Editing = false;
        Display([]);
        Reset();
    }

    internal void Display(IReadOnlyList<FishingTripLocalEntity> trips)
    {
        _rows = trips;
        Filter();
    }

    private void Filter()
    {
        EmptyMessage = _rows.Count == 0 ? "No fishing trips yet.\nPull down to sync." : "No matching trips. Try resetting filters.";
        if (!Dates(out var first, out var last))
        {
            Results = [];
            Summary = "Enter YYYY-MM-DD and keep the last date on or after the first.";
            return;
        }

        var water = Water.Trim();
        Results = _rows.Where(t => Matches(t, water, first, last)).ToArray();
        Summary = $"Trips shown · {Results.Count} of {_rows.Count}";
    }

    private bool Matches(FishingTripLocalEntity trip, string water, DateOnly first, DateOnly last)
    {
        var day = DateOnly.FromDateTime(trip.LocalStart);
        if (day < first || day > last) return false;
        if (water.Length > 0 && trip.LocationName?.Contains(water, StringComparison.OrdinalIgnoreCase) != true) return false;
        return Picker.IsUnidentified || trip.CaughtSpecies.Contains(new(trip.Id, Picker.SpeciesId, Picker.CustomSpeciesId));
    }

    private bool Dates(out DateOnly first, out DateOnly last)
    {
        first = DateOnly.MinValue;
        last = DateOnly.MaxValue;
        if (string.IsNullOrWhiteSpace(From)) return string.IsNullOrWhiteSpace(Through);
        if (!Parse(From, out first)) return false;
        last = first;
        return string.IsNullOrWhiteSpace(Through) || (Parse(Through, out last) && last >= first);
    }

    private static bool Parse(string value, out DateOnly day) =>
        DateOnly.TryParseExact(value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day);
}
