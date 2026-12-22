using Catchlogr.Application.Validators;
using Catchlogr.Sync.Abstractions;
using Catchlogr.Contracts.CatchDTOs;
using Catchlogr.Sync.Entities;
using SQLite;

namespace Catchlogr.Mobile.Core.Data.Repositories;

public class CatchLocalRepository : ICatchLocalRepository
{
    private readonly ILocalDatabase _localDatabase;

    /// <summary>
    /// Initializes a new instance of <see cref="CatchLocalRepository"/>.
    /// Receives the connection from the singleton <see cref="ILocalDatabase"/>.
    /// </summary>
    public CatchLocalRepository(ILocalDatabase localDatabase)
    {
        _localDatabase = localDatabase;
    }

    /// <inheritdoc/>
    public async Task<CatchLocalEntity?> GetByCreateIdAsync(Guid key, CancellationToken ct)
        => await _localDatabase.Connection.Table<CatchLocalEntity>()
            .Where(x => x.ClientCreateId == key)
            .FirstOrDefaultAsync();

    /// <inheritdoc/>
    public Task<List<CatchLocalEntity>> GetAllAsync(CancellationToken ct = default)
        => _localDatabase.Connection.Table<CatchLocalEntity>()
              .Where(x => !x.IsDeleted)
              .ToListAsync();

    /// <inheritdoc/>
    public async Task<CatchLocalEntity?> GetByIdAsync(int id, CancellationToken ct = default)
        => await _localDatabase.Connection.Table<CatchLocalEntity>()
              .Where(x => x.Id == id && !x.IsDeleted)
              .FirstOrDefaultAsync();

    /// <inheritdoc/>
    public async Task<CatchLocalEntity?> GetByServerIdAsync(Guid serverId, CancellationToken ct = default)
    {
        var serverIdAsString = serverId.ToString();
        return await _localDatabase.Connection.Table<CatchLocalEntity>()
            .Where(x => x.ServerId == serverIdAsString)
            .FirstOrDefaultAsync();
    }

    /// <inheritdoc/>
    public Task<List<CatchLocalEntity>> GetByTripIdAsync(int localTripId, CancellationToken ct = default)
        => _localDatabase.Connection.Table<CatchLocalEntity>()
        .Where(x => x.FishingTripLocalId == localTripId && !x.IsDeleted)
        .ToListAsync();

    /// <inheritdoc/>
    public Task<List<CatchLocalEntity>> GetDirtyAsync(CancellationToken ct = default)
        => _localDatabase.Connection.Table<CatchLocalEntity>()
              .Where(x => x.IsDirty)
              .ToListAsync();

    /// <inheritdoc/>
    public async Task<int> AddAsync(CatchLocalEntity localCatch, CancellationToken ct = default)
    {
        await WriteAsync(_localDatabase, db => Insert(db, localCatch), ct);
        return localCatch.Id;
    }

    internal static async Task WriteAsync(ILocalDatabase database, Action<SQLiteConnection> edit, CancellationToken ct)
    {
        try
        {
            await database.WriteAsync(edit, ct);
        }
        catch (SQLiteException ex)
        {
            throw new IOException("Unable to save the catch.", ex);
        }
    }

    internal static void Insert(SQLiteConnection db, CatchLocalEntity localCatch)
    {
        localCatch.ClientCreateId ??= Guid.NewGuid();
        var existing = db.Find<CatchLocalEntity>(c => c.ClientCreateId == localCatch.ClientCreateId);
        if (existing is not null)
        {
            if (existing.FishingTripLocalId != localCatch.FishingTripLocalId || existing.DetailOf != localCatch.DetailOf)
                throw new TripValidationException("This catch was already saved elsewhere.");
            localCatch.Id = existing.Id;
            return;
        }
        localCatch.LocalRevision = 1;
        localCatch.IsDirty = true;
        localCatch.LastModifiedUtc = DateTime.UtcNow;
        ValidateParent(db, localCatch);
        db.Insert(localCatch);
    }

    /// <inheritdoc/>
    public Task UpdateAsync(CatchLocalEntity localCatch, CancellationToken ct = default)
        => WriteAsync(_localDatabase, db =>
        {
            ValidateParent(db, localCatch);
            LocalWrites.Edit(db, localCatch);
        }, ct);

    private static void ValidateParent(SQLiteConnection db, CatchLocalEntity fish)
    {
        if (!CatchTimingRules.Valid(fish.CaughtAt, CatchTiming.Read(fish.TimingJson)))
            throw new TripValidationException("Choose a valid catch time or interval, or mark the time unknown.");
        if (fish.CustomSpeciesId is Guid id)
        {
            if (fish.SpeciesId is not null || db.Find<CustomSpeciesLocalEntity>(id)?.Name != fish.Species)
                throw new TripValidationException("Choose a private species from this account.");
        }
        var parent = db.Find<FishingTripLocalEntity>(fish.FishingTripLocalId);
        fish.FishingTripServerId = CatchParent.Require(parent, fish.CaughtAt).ServerId;
    }

    /// <inheritdoc/>
    public Task DeleteAsync(int id, CancellationToken ct = default)
        => _localDatabase.WriteAsync(db => LocalWrites.Delete<CatchLocalEntity>(db, id), ct);

    /// <inheritdoc/>
    public Task PermanentlyDeleteAsync(int id, CancellationToken ct = default)
        => _localDatabase.Connection.DeleteAsync<CatchLocalEntity>(id);

    /// <inheritdoc/>
    public async Task<bool> SaveFromServerAsync(CatchLocalEntity localCatch, CancellationToken ct = default)
    {
        var applied = false;
        await _localDatabase.Connection.RunInTransactionAsync(db => applied = LocalWrites.Apply(db, localCatch));
        return applied;
    }

    /// <inheritdoc/>
    public async Task<bool> SavePhotoUploadAsync(CatchLocalEntity uploaded, CancellationToken ct)
    {
        var applied = false;
        await _localDatabase.Connection.RunInTransactionAsync(db =>
        {
            var current = db.Find<CatchLocalEntity>(uploaded.Id);
            if (current is null)
                return;

            // Upload replaces the old attachment on the API. A newer removal or
            // replacement must target that new URL, even if the form saw the old one.
            if (current.LocalPhotoPath == uploaded.LocalPhotoPath && current.IsPhotoUploadPending)
            {
                current.PhotoUrl = uploaded.PhotoUrl;
                current.IsPhotoUploadPending = false;
            }
            else
                current.PhotoUrlPendingDeletion = uploaded.PhotoUrl;
            db.Update(current);
            applied = current.LocalRevision == uploaded.LocalRevision;
        });
        return applied;
    }
}
