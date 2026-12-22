using Catchlogr.Sync.Abstractions;
using Catchlogr.Sync.Entities;
using SQLite;

namespace Catchlogr.Mobile.Core.Data.Repositories;

/// <summary>
/// sqlite-net-pcl implementation of the local fishing trip repository.
/// </summary>
public class FishingTripLocalRepository : IFishingTripLocalRepository
{
    private readonly ILocalDatabase _localDatabase;

    /// <summary>
    /// Initializes a new instance of <see cref="FishingTripLocalRepository"/>.
    /// Receives the connection from the singleton <see cref="ILocalDatabase"/>.
    /// </summary>
    public FishingTripLocalRepository(ILocalDatabase localDatabase)
    {
        _localDatabase = localDatabase;
    }

    /// <inheritdoc/>
    public async Task<FishingTripLocalEntity?> GetByCreateIdAsync(Guid key, CancellationToken ct)
        => await _localDatabase.Connection.Table<FishingTripLocalEntity>()
            .Where(x => x.ClientCreateId == key)
            .FirstOrDefaultAsync();

    /// <inheritdoc/>
    public Task<List<FishingTripLocalEntity>> GetAllAsync(CancellationToken ct = default)
        => _localDatabase.Connection.Table<FishingTripLocalEntity>()
              .Where(x => !x.IsDeleted)
              .ToListAsync();

    /// <inheritdoc/>
    public async Task<bool> ContainsAsync(int id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return await _localDatabase.Connection.FindAsync<FishingTripLocalEntity>(id) is not null;
    }

    /// <inheritdoc/>
    public async Task<FishingTripLocalEntity?> GetByIdAsync(int id, CancellationToken ct = default)
        => await _localDatabase.Connection.Table<FishingTripLocalEntity>()
              .Where(x => x.Id == id && !x.IsDeleted)
              .FirstOrDefaultAsync();

    /// <inheritdoc/>
    public async Task<FishingTripLocalEntity?> GetByServerIdAsync(Guid serverId, CancellationToken ct = default)
    {
        var serverIdAsString = serverId.ToString();
        return await _localDatabase.Connection.Table<FishingTripLocalEntity>()
            .Where(x => x.ServerId == serverIdAsString)
            .FirstOrDefaultAsync();
    }

    /// <inheritdoc/>
    public Task<List<FishingTripLocalEntity>> GetDirtyAsync(CancellationToken ct = default)
        => _localDatabase.Connection.Table<FishingTripLocalEntity>()
              .Where(x => x.IsDirty)
              .ToListAsync();

    /// <inheritdoc/>
    public async Task<int> AddAsync(FishingTripLocalEntity trip, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        trip.ClientCreateId = Guid.NewGuid();
        trip.LocalRevision = 1;
        trip.IsDirty = true;
        trip.LastModifiedUtc = DateTime.UtcNow;
        await _localDatabase.WriteAsync(db => db.Insert(trip), ct);
        return trip.Id;
    }

    /// <inheritdoc/>
    public Task UpdateAsync(FishingTripLocalEntity trip, CancellationToken ct = default)
        => _localDatabase.WriteAsync(db => LocalWrites.Edit(db, trip), ct);

    /// <inheritdoc/>
    public Task DeleteAsync(int id, CancellationToken ct = default)
        => _localDatabase.WriteAsync(db => LocalWrites.Delete<FishingTripLocalEntity>(db, id), ct);

    /// <inheritdoc/>
    public Task PermanentlyDeleteAsync(int id, CancellationToken ct = default)
        => _localDatabase.Connection.RunInTransactionAsync(db =>
        {
            db.Execute("DELETE FROM CatchLocalEntity WHERE FishingTripLocalId = ?", id);
            db.Delete<FishingTripLocalEntity>(id);
        });

    /// <inheritdoc/>
    public Task SaveFromServerAsync(FishingTripLocalEntity trip, CancellationToken ct = default)
        => _localDatabase.Connection.RunInTransactionAsync(db => LocalWrites.Apply(db, trip));
}
