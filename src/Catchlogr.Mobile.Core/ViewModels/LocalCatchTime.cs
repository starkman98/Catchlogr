using Catchlogr.Mobile.Core.Data;

namespace Catchlogr.Mobile.Core.ViewModels;

/// <summary>Interpret picker fields as a wall time only when they identify a single instant.</summary>
internal static class LocalCatchTime
{
    internal static DateTime ToUtc(DateTime value, TimeZoneInfo zone)
    {
        var local = DateTime.SpecifyKind(value, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(local) || zone.IsAmbiguousTime(local))
            throw new TripValidationException("Choose an unambiguous local time outside the clock change.");
        return TimeZoneInfo.ConvertTimeToUtc(local, zone);
    }
}
