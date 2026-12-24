using Catchlogr.Sync;
using Catchlogr.Sync.Abstractions;
using Catchlogr.Sync.Entities;
using SQLite;

namespace Catchlogr.Mobile.Core.Data.Repositories;

/// <summary>
/// sqlite-net-pcl implementation of <see cref="ISyncMetadataRepository"/>.
/// Performs an upsert: inserts a new row on first sync, updates it on subsequent syncs.
/// </summary>
public class SyncMetadataRepository : ISyncMetadataRepository
{
    private readonly ILocalDatabase _localDatabase;

    /// <summary>
    /// Initializes a new instance of <see cref="SyncMetadataRepository"/>.
    /// </summary>
    public SyncMetadataRepository(ILocalDatabase localDatabase)
    {
        _localDatabase = localDatabase;
    }

    /// <inheritdoc/>
    public async Task<DateTime?> GetLastSyncAsync(string entityType, CancellationToken ct = default)
    {
        var record = await _localDatabase.Connection.Table<SyncMetadataEntity>()
            .Where(x => x.EntityType == entityType)
            .FirstOrDefaultAsync();

        return record?.LastSyncUtc;
    }

    /// <inheritdoc/>
    public Task CommitTripsAsync(IReadOnlyList<FishingTripLocalEntity> rows, DateTime cursor, CancellationToken ct)
        => CommitAsync(SyncEntityType.FishingTrip, rows.OrderBy(t => t.IsActive == true).ToArray(), cursor, ct);

    /// <inheritdoc/>
    public Task CommitCatchesAsync(IReadOnlyList<CatchLocalEntity> rows, DateTime cursor, CancellationToken ct)
        => CommitAsync(SyncEntityType.Catch, rows, cursor, ct);

    /// <inheritdoc/>
    public Task ReplayTripsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return _localDatabase.Connection.ExecuteAsync(
            "DELETE FROM SyncMetadataEntity WHERE EntityType = ?", SyncEntityType.FishingTrip);
    }

    private Task CommitAsync<T>(string stream, IReadOnlyList<T> rows, DateTime cursor, CancellationToken ct)
        where T : class, ILocalSyncRow, new()
    {
        void Apply(SQLiteConnection db)
        {
            foreach (var row in rows)
            {
                ct.ThrowIfCancellationRequested();
                if (row is CatchLocalEntity fish)
                    RequireParent(db, fish);
                ApplyDownload(db, row);
            }

            var metadata = db.FindWithQuery<SyncMetadataEntity>(
                "SELECT * FROM SyncMetadataEntity WHERE EntityType = ?", stream);
            if (metadata is null)
                db.Insert(new SyncMetadataEntity { EntityType = stream, LastSyncUtc = cursor });
            else
            {
                metadata.LastSyncUtc = cursor;
                db.Update(metadata);
            }
            ct.ThrowIfCancellationRequested();
        }

        return stream == SyncEntityType.FishingTrip
            ? _localDatabase.ApplyTripSyncAsync(Apply, ct)
            : _localDatabase.Connection.RunInTransactionAsync(Apply);
    }

    private static void RequireParent(SQLiteConnection db, CatchLocalEntity fish)
    {
        var parent = db.Find<FishingTripLocalEntity>(fish.FishingTripLocalId);
        if (parent is not { IsDeleted: false } || parent.ServerId != fish.FishingTripServerId)
            throw new InvalidOperationException("Catch parent changed during download.");
    }

    private static void ApplyDownload<T>(SQLiteConnection db, T row) where T : class, ILocalSyncRow, new()
    {
        if (LocalWrites.Apply(db, row))
            return;

        // A racing local edit or deletion wins, including a newly linked create.
        var current = db.Find<T>(row.Id);
        if (current is not { IsDirty: true } || current.ServerId != row.ServerId)
            throw new InvalidOperationException("Downloaded row could not be reconciled.");

        // A local edit can win the revision check while still pointing at the missing trip.
        if (current is CatchLocalEntity retained)
            RequireParent(db, retained);
    }
}
