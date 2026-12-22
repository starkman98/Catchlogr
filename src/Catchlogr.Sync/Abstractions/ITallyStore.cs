using Catchlogr.Contracts.CatchDTOs;
using Catchlogr.Sync.Entities;

namespace Catchlogr.Sync.Abstractions;

/// <summary>Membership changes in the active account.</summary>
public interface ITallyStore
{
    /// <summary>Read visible memberships for one local trip.</summary>
    Task<List<TallyLocalEntity>> ListAsync(int trip, CancellationToken ct);

    /// <summary>Change membership only in the originating activation.</summary>
    Task SetAsync(object scope, TallyKey key, bool present, CancellationToken ct);

    /// <summary>Record one tap. A null instant requests undo at the head of the queue.</summary>
    Task TapAsync(object scope, TallyKey key, PendingTap command, CancellationToken ct);

    /// <summary>Consume one selected unit and insert its detail in the same transaction.</summary>
    Task AttachAsync(object scope, TallyKey key, CatchLocalEntity fish, CancellationToken ct);

    /// <summary>Read pending revisions including removals.</summary>
    Task<List<TallyLocalEntity>> PendingAsync(CancellationToken ct);

    /// <summary>Apply a snapshot or acknowledgement without losing newer edits.</summary>
    Task MergeAsync(IEnumerable<TallyDto> rows, CancellationToken ct);
}
