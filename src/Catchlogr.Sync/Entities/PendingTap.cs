using Catchlogr.Contracts.CatchDTOs;

namespace Catchlogr.Sync.Entities;

/// <summary>A stable command captured at input. No instant or batch means undo at execution time.</summary>
public readonly record struct PendingTap(Guid Id, DateTime? CaughtAt, QuickBatch? Batch = null)
{
    /// <summary>Only a correction depends on a previous addition.</summary>
    public bool IsAddition => CaughtAt.HasValue || Batch is not null;
}
