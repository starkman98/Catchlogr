namespace Catchlogr.Sync.Entities;

/// <summary>Immutable trip state for detecting a concurrent end or reminder change.</summary>
public readonly record struct TripTiming(bool? IsActive, DateTime? EndTime, DateTime? PlannedEndTime);
