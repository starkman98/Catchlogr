using Catchlogr.Sync.Entities;

namespace Catchlogr.Sync.Abstractions;

/// <summary>
/// Repository for reading and writing sync timestamps.
/// Used by the sync service to track what has already been downloaded from the server.
/// </summary>
public interface ISyncMetadataRepository
{
    /// <summary>
    /// Returns the last sync timestamp for the given entity type.
    /// Returns null if this entity type has never been synced.
    /// </summary>
    Task<DateTime?> GetLastSyncAsync(string entityType, CancellationToken ct = default);

    /// <summary>Commit guarded trip writes together with the server cursor.</summary>
    Task CommitTripsAsync(IReadOnlyList<FishingTripLocalEntity> rows, DateTime cursor, CancellationToken ct);

    /// <summary>Commit guarded catch writes and their cursor only with live local parents.</summary>
    Task CommitCatchesAsync(IReadOnlyList<CatchLocalEntity> rows, DateTime cursor, CancellationToken ct);

    /// <summary>Request a full trip replay when a catch references a missing older trip.</summary>
    Task ReplayTripsAsync(CancellationToken ct);
}
