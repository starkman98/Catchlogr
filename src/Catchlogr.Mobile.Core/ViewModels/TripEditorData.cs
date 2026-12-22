using Catchlogr.Mobile.Core.Data;
using Catchlogr.Sync.Abstractions;

namespace Catchlogr.Mobile.Core.ViewModels;

/// <summary>Local trips and the owning session for a transient trip editor.</summary>
public sealed record TripEditorData(IFishingTripLocalRepository Trips, AccountSession? Session = null);
