using Catchlogr.Mobile.Core.Data;
using Catchlogr.Sync.Abstractions;

namespace Catchlogr.Mobile.Core.ViewModels;

/// <summary>Account-scoped data sources for the offline catch editor.</summary>
public sealed record CatchEditorData(
    ICatchLocalRepository Catches,
    IFishingTripLocalRepository Trips,
    ICustomSpeciesStore Choices,
    ISpeciesPreferences? Preferences = null);
