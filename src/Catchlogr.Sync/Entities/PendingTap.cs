namespace Catchlogr.Sync.Entities;

/// <summary>A stable command captured at input. A null instant means undo at execution time.</summary>
public readonly record struct PendingTap(Guid Id, DateTime? CaughtAt);
