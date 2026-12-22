using Catchlogr.Mobile.Core.Data;
using Catchlogr.Sync.Abstractions;

namespace Catchlogr.Mobile.Core.ViewModels;

/// <summary>Account-scoped data sources for the offline catch editor.</summary>
public sealed record CatchEditorData(
    ICatchLocalRepository Catches,
    ICatchTripRepository Trips,
    ICustomSpeciesStore Choices,
    ISpeciesPreferences? Preferences = null)
{
    internal AccountSession? Session { get; init; }

    /// <summary>Optional in portable editor fixtures.</summary>
    public CountedFishEditor? Counted { get; init; }
}
