using Catchlogr.Application.Services;
using Catchlogr.Contracts.CatchDTOs;
using Catchlogr.Sync.Abstractions;
using Catchlogr.Sync.Entities;
using SQLite;

namespace Catchlogr.Mobile.Core.Data.Repositories;

/// <summary>Change only membership rows. Detailed fish and photos have independent lifetimes.</summary>
public sealed class TallyStore(ILocalDatabase database) : ITallyStore
{
    /// <inheritdoc/>
    public Task<List<TallyLocalEntity>> ListAsync(int trip, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return database.Connection.Table<TallyLocalEntity>().Where(t => t.TripId == trip && !t.IsDeleted).ToListAsync();
    }

    /// <inheritdoc/>
    public Task<List<TallyLocalEntity>> PendingAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return database.Connection.Table<TallyLocalEntity>().Where(t => t.IsDirty).ToListAsync();
    }

    /// <inheritdoc/>
    public Task SetAsync(object scope, TallyKey key, bool present, CancellationToken ct) =>
        database.WriteAsync(db =>
        {
            if (scope != database.Connection || db.Find<FishingTripLocalEntity>(key.TripId) is not { IsActive: true, IsDeleted: false })
                throw new TripValidationException("Reopen the active trip.");
            RequireSpecies(db, key);
            var row = Find(db, key);
            if (row is null && present)
                row = new() { TripId = key.TripId, SpeciesId = key.SpeciesId, CustomSpeciesId = key.CustomSpeciesId,
                    ClientCreateId = Guid.NewGuid(), IsDeleted = true };
            if (row is null || row.IsDeleted != present) return;
            SaveEdit(db, row, present);
        }, ct);

    private static void SaveEdit(SQLiteConnection db, TallyLocalEntity row, bool present)
    {
        row.IsDeleted = !present;
        row.LocalRevision = checked((row.LocalRevision ?? 0) + 1);
        row.LastModifiedUtc = DateTime.UtcNow;
        row.IsDirty = true;
        Persist(db, row);
    }

    private static void RequireSpecies(SQLiteConnection db, TallyKey key)
    {
        var valid = key switch
        {
            (_, null, Guid id) => db.Find<CustomSpeciesLocalEntity>(id) is not null,
            (_, string species, null) => FishCatalogue.Find(species) is not null,
            _ => false
        };
        if (!valid) throw new TripValidationException("Select a catalogue or private species.");
    }

    private static TallyLocalEntity? Find(SQLiteConnection db, TallyKey key) =>
        db.FindWithQuery<TallyLocalEntity>(
            "SELECT * FROM TallyLocalEntity WHERE TripId = ? AND SpeciesId IS ? AND CustomSpeciesId IS ?",
            key.TripId, key.SpeciesId, key.CustomSpeciesId);

    /// <inheritdoc/>
    public async Task MergeAsync(IEnumerable<TallyDto> rows, CancellationToken ct)
    {
        var missing = false;
        await database.Connection.RunInTransactionAsync(db =>
        {
            foreach (var remote in rows)
            {
                ct.ThrowIfCancellationRequested();
                var parent = remote.TripId.ToString();
                var trip = db.Find<FishingTripLocalEntity>(p => p.ServerId == parent);
                if (trip is null) missing = true;
                else if (!trip.IsDeleted) Apply(db, trip.Id, remote);
            }
            if (missing)
                db.Execute("DELETE FROM SyncMetadataEntity WHERE EntityType = ?", Sync.SyncEntityType.FishingTrip);
        });
        if (missing) throw new InvalidDataException("Missing tally parent.");
    }

    private static void Apply(SQLiteConnection db, int trip, TallyDto remote)
    {
        var key = new TallyKey(trip, remote.SpeciesId, remote.CustomSpeciesId);
        RequireSpecies(db, key);
        var row = Find(db, key);
        if (row is null)
        {
            row = new() { TripId = trip, SpeciesId = remote.SpeciesId, CustomSpeciesId = remote.CustomSpeciesId,
                ClientCreateId = remote.Id };
        }
        else if (row.ClientCreateId != remote.Id)
        {
            AdoptIdentity(db, row, remote);
            return;
        }
        else if (row.LocalRevision > remote.Revision) return;
        else if (row.IsDirty && row.ToRequest(remote.TripId) != remote)
            return;

        Accept(db, row, remote);
    }

    // A previous download may have delivered the trip without its memberships.
    private static void AdoptIdentity(SQLiteConnection db, TallyLocalEntity row, TallyDto remote)
    {
        if (row.ServerId is not null) throw new InvalidDataException("Tally identity changed.");
        row.ClientCreateId = remote.Id;
        if (row.IsDeleted == remote.Removed)
            Accept(db, row, remote);
        else
        {
            row.ServerId = remote.Id.ToString();
            row.LocalRevision = checked(Math.Max(row.LocalRevision!.Value, remote.Revision) + 1);
            db.Update(row);
        }
    }

    private static void Accept(SQLiteConnection db, TallyLocalEntity row, TallyDto remote)
    {
        row.IsDeleted = remote.Removed;
        row.LocalRevision = remote.Revision;
        row.ServerId = remote.Id.ToString();
        row.IsDirty = false;
        Persist(db, row);
    }

    private static void Persist(SQLiteConnection db, TallyLocalEntity row)
    {
        if (row.Id == 0) db.Insert(row);
        else db.Update(row);
    }
}
