using Catchlogr.Contracts.FishingTripDTOs;
using Catchlogr.Sync.Entities;

namespace Catchlogr.Mobile.Core.Data;

internal static class CatchParent
{
    internal static FishingTripLocalEntity Require(FishingTripLocalEntity? parent, DateTime caughtAt)
    {
        if (parent is not { IsDeleted: false })
            throw new TripValidationException("This trip is no longer available.");
        if (!new TripTimeBounds(parent.StartTime, parent.EndTime).Contains(caughtAt))
            throw new TripValidationException("Choose a catch time within this trip.");
        return parent;
    }
}
