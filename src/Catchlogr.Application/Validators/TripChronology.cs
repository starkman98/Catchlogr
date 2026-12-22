using Catchlogr.Contracts.FishingTripDTOs;

namespace Catchlogr.Application.Validators;

/// <summary>Time rules shared by local writes and the authenticated API.</summary>
public static class TripChronology
{
    /// <summary>Check an active reminder separately from the actual catch window.</summary>
    public static string? TimeError(TripTimeBounds bounds, bool? active, DateTime? plan, DateTime utcNow)
        => bounds.EndTime is null && active != false
            ? PlanError(bounds.StartTime, plan)
            : EndError(bounds.StartTime, bounds.EndTime, active, utcNow);

    private static string? PlanError(DateTime start, DateTime? plan)
        => plan?.Ticks / TimeSpan.TicksPerMicrosecond <= start.Ticks / TimeSpan.TicksPerMicrosecond
            ? "Planned end must be after the start." : null;

    /// <summary>Allow two minutes of device/server clock skew on an actual end.</summary>
    public static string? EndError(DateTime start, DateTime? end, bool? active, DateTime utcNow)
    {
        if (end is not DateTime actual)
            return null;
        if (active == true)
            return "An active trip cannot have an end time.";
        if (actual.Ticks / TimeSpan.TicksPerMicrosecond <= start.Ticks / TimeSpan.TicksPerMicrosecond)
            return "EndTime must be after StartTime.";
        return actual - utcNow > TimeSpan.FromMinutes(2) ? "An actual end cannot be in the future." : null;
    }
}
