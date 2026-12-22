namespace Catchlogr.Contracts.FishingTripDTOs;

/// <summary>Inclusive catch bounds covering every tick in the first and last PostgreSQL microseconds.</summary>
public readonly record struct TripTimeBounds(DateTime StartTime, DateTime? EndTime)
{
    /// <summary>First permitted tick, for queries over full-precision local history.</summary>
    public DateTime First => Truncate(StartTime);

    /// <summary>Last permitted tick, or null when the trip has no known end.</summary>
    public DateTime? Last => EndTime is DateTime end
        ? Truncate(end).AddTicks(TimeSpan.TicksPerMicrosecond - 1) : null;

    /// <summary>Checks an instant without modifying the submitted timestamp.</summary>
    public bool Contains(DateTime value) => value >= First && value <= (Last ?? DateTime.MaxValue);

    /// <summary>Returns the instant as represented by PostgreSQL.</summary>
    public static DateTime Truncate(DateTime value) => value.AddTicks(-(value.Ticks % TimeSpan.TicksPerMicrosecond));
}
