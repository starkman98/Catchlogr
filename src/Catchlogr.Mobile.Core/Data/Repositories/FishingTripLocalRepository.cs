using Catchlogr.Application.Services;
using Catchlogr.Sync.Abstractions;
using Catchlogr.Sync.Entities;
using SQLite;

namespace Catchlogr.Mobile.Core.Data.Repositories;

/// <summary>
/// sqlite-net-pcl implementation of the local fishing trip repository.
/// </summary>
public class FishingTripLocalRepository : ICatchTripRepository
{
    private readonly TimeProvider _clock;
    private readonly ILocalDatabase _localDatabase;

    /// <summary>
    /// Initializes a new instance of <see cref="FishingTripLocalRepository"/>.
    /// Receives the connection from the singleton <see cref="ILocalDatabase"/>.
    /// </summary>
    public FishingTripLocalRepository(ILocalDatabase localDatabase, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _localDatabase = localDatabase;
    }

    /// <inheritdoc/>
    public async Task<FishingTripLocalEntity?> GetByCreateIdAsync(Guid key, CancellationToken ct)
        => Remember(await _localDatabase.Connection.Table<FishingTripLocalEntity>()
            .Where(x => x.ClientCreateId == key)
            .FirstOrDefaultAsync());

    /// <inheritdoc/>
    public async Task<List<FishingTripLocalEntity>> GetAllAsync(CancellationToken ct = default)
    {
        var connection = _localDatabase.Connection;
        var rows = await connection.Table<FishingTripLocalEntity>()
            .Where(x => !x.IsDeleted).OrderByDescending(x => x.StartTime).ToListAsync();
        var counts = await connection.QueryAsync<TripTotal>(
            "SELECT FishingTripLocalId AS Id, COUNT(*) AS Total FROM CatchLocalEntity WHERE IsDeleted = 0 GROUP BY FishingTripLocalId");
        var byTrip = counts.ToDictionary(x => x.Id, x => x.Total);
        var tallies = await connection.Table<TallyLocalEntity>().Where(t => !t.IsDeleted).ToListAsync();
        foreach (var tally in tallies)
            byTrip[tally.TripId] = byTrip.GetValueOrDefault(tally.TripId) + QuickFish.Count(tally.TapHistory);
        foreach (var row in rows)
        {
            Remember(row);
            row.CatchCount = byTrip.GetValueOrDefault(row.Id);
        }
        return rows;
    }

    /// <inheritdoc/>
    public async Task<bool> ContainsAsync(int id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return await _localDatabase.Connection.FindAsync<FishingTripLocalEntity>(id) is not null;
    }

    /// <inheritdoc/>
    public async Task<FishingTripLocalEntity?> GetByIdAsync(int id, CancellationToken ct = default)
    {
        return Remember(await _localDatabase.Connection.Table<FishingTripLocalEntity>()
            .Where(x => x.Id == id && !x.IsDeleted)
            .FirstOrDefaultAsync());
    }

    private static FishingTripLocalEntity? Remember(FishingTripLocalEntity? row)
    {
        if (row is not null)
            row.OriginalTiming = row.Timing;
        return row;
    }

    /// <inheritdoc/>
    public async Task<FishingTripLocalEntity?> GetByServerIdAsync(Guid serverId, CancellationToken ct = default)
    {
        var serverIdAsString = serverId.ToString();
        return Remember(await _localDatabase.Connection.Table<FishingTripLocalEntity>()
            .Where(x => x.ServerId == serverIdAsString)
            .FirstOrDefaultAsync());
    }

    /// <inheritdoc/>
    public async Task<List<FishingTripLocalEntity>> GetDirtyAsync(CancellationToken ct = default)
    {
        var rows = await _localDatabase.Connection.Table<FishingTripLocalEntity>()
            .Where(x => x.IsDirty)
            .ToListAsync();
        foreach (var row in rows)
            Remember(row);
        return rows;
    }

    /// <inheritdoc/>
    public async Task<int> AddAsync(FishingTripLocalEntity trip, CancellationToken ct = default)
    {
        await _localDatabase.WriteAsync(db => Insert(db, trip), ct);
        Remember(trip);
        return trip.Id;
    }

    /// <inheritdoc/>
    public async Task StartWithCatchAsync(CatchLocalEntity fish, CancellationToken ct = default)
    {
        try
        {
            await _localDatabase.WriteAsync(db => InsertPair(db, fish, ct), ct);
        }
        catch (SQLiteException ex)
        {
            throw new IOException("Unable to save the trip and catch.", ex);
        }
    }

    private void InsertPair(SQLiteConnection db, CatchLocalEntity fish, CancellationToken ct)
    {
        var instant = fish.CaughtAt ?? throw new TripValidationException("Choose a start time.");
        var trip = new FishingTripLocalEntity
        {
            Name = $"Fishing trip {instant.ToLocalTime():g}",
            StartTime = instant,
            CreatedAt = _clock.GetUtcNow().UtcDateTime
        };
        Insert(db, trip);
        fish.FishingTripLocalId = trip.Id;
        CatchLocalRepository.Insert(db, fish);
        ct.ThrowIfCancellationRequested();
    }

    private void Insert(SQLiteConnection db, FishingTripLocalEntity trip)
    {
        trip.ClientCreateId = Guid.NewGuid();
        trip.LocalRevision = 1;
        trip.IsDirty = true;
        trip.LastModifiedUtc = DateTime.UtcNow;
        trip.IsActive ??= !trip.EndTime.HasValue;
        TripRules.Validate(db, trip, _clock.GetUtcNow().UtcDateTime);
        db.Insert(trip);
    }

    /// <inheritdoc/>
    public async Task UpdateAsync(FishingTripLocalEntity trip, CancellationToken ct = default)
    {
        await _localDatabase.WriteAsync(db =>
        {
            TripRules.Validate(db, trip, _clock.GetUtcNow().UtcDateTime);
            LocalWrites.Edit(db, trip);
        }, ct);
        Remember(trip);
    }

    /// <inheritdoc/>
    public Task DeleteAsync(int id, CancellationToken ct = default)
        => _localDatabase.WriteAsync(db => LocalWrites.Delete<FishingTripLocalEntity>(db, id), ct);

    /// <inheritdoc/>
    public Task PermanentlyDeleteAsync(int id, CancellationToken ct = default)
        => _localDatabase.ApplyTripSyncAsync(db =>
        {
            db.Execute("DELETE FROM CatchLocalEntity WHERE FishingTripLocalId = ?", id);
            db.Execute("DELETE FROM TallyLocalEntity WHERE TripId = ?", id);
            db.Delete<FishingTripLocalEntity>(id);
        }, ct);

    /// <inheritdoc/>
    public Task SaveFromServerAsync(FishingTripLocalEntity trip, CancellationToken ct = default)
        => _localDatabase.ApplyTripSyncAsync(db => LocalWrites.Apply(db, trip), ct);
}
