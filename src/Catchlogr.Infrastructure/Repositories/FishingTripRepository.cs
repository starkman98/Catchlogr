using Catchlogr.Application.Exceptions;
using Catchlogr.Domain.Entities;
using Catchlogr.Domain.ValueObjects;
using Catchlogr.Domain.Interfaces;
using Catchlogr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Catchlogr.Infrastructure.Repositories;

/// <summary>
/// EF Core / PostgreSQL implementation of <see cref="IFishingTripRepository"/>.
/// </summary>
public class FishingTripRepository : IFishingTripRepository
{
    private readonly CatchlogrDbContext _context;

    /// <summary>
    /// Initializes a new instance of <see cref="FishingTripRepository"/>.
    /// </summary>
    public FishingTripRepository(CatchlogrDbContext context)
    {
        _context = context;
    }

    /// <inheritdoc/>
    public Task<FishingTrip?> FindCreateAsync(CreateIdentity identity, CancellationToken ct)
        => _context.FishingTrips.Where(x => x.UserId == identity.UserId)
            .SingleOrDefaultAsync(x => x.ClientCreateId == identity.ClientCreateId, ct);

    /// <inheritdoc/>
    public Task<bool> ExcludesCatchesAsync(FishingTrip trip, CancellationToken ct)
        => _context.Catches.AnyAsync(c => c.TripId == trip.Id &&
            (c.CaughtAt < trip.StartTime || c.CaughtAt > trip.EndTime), ct);

    /// <inheritdoc/>
    public async Task<FishingTrip> AddAsync(FishingTrip entity, CancellationToken ct = default)
    {
        Task<FishingTrip?> Replay() => entity.ClientCreateId is Guid key
            ? FindCreateAsync(new CreateIdentity(entity.UserId, key), ct)
            : Task.FromResult<FishingTrip?>(null);

        if (await HasBlockerAsync(entity, ct))
            return await Replay() ?? ActiveConflict();

        try
        {
            return await _context.InsertOrRecoverAsync(entity, "UX_FishingTrip_Create", Replay, ct);
        }
        catch (DbUpdateException ex) when (ActiveCollision(ex))
        {
            _context.Entry(entity).State = EntityState.Detached;
            return await Replay() ?? ActiveConflict();
        }
    }

    private Task<bool> HasBlockerAsync(FishingTrip trip, CancellationToken ct)
        => trip.IsActive == true
            ? _context.FishingTrips.AnyAsync(t => t.UserId == trip.UserId && t.Id != trip.Id &&
                t.EndTime == null && t.IsActive != false, ct)
            : Task.FromResult(false);

    private static FishingTrip ActiveConflict()
        => throw new CreateConflictException("Resolve the previous trip before starting another.");

    private static bool ActiveCollision(DbUpdateException ex)
        => ex.InnerException is Npgsql.PostgresException { ConstraintName: "UX_FishingTrip_Active" };

    /// <inheritdoc/>
    public Task<List<FishingTrip>> GetAllAsync(Guid userId ,CancellationToken ct = default)
        => _context.FishingTrips
            .Where(t => t.UserId == userId)
            .OrderByDescending(t => t.StartTime)
            .ToListAsync(ct);

    /// <inheritdoc/>
    public Task<FishingTrip?> GetByIdAsync(Guid id, Guid userId, CancellationToken ct = default)
        => _context.FishingTrips
            .FirstOrDefaultAsync(t => t.Id == id && t.UserId == userId, ct);

    /// <inheritdoc/>
    public Task<List<FishingTrip>> GetModifiedSinceAsync(Guid userId, DateTime since, CancellationToken ct = default)
        => _context.FishingTrips
            .Where(t => t.LastModified > since && t.UserId == userId)
            .OrderBy(t => t.LastModified)
            .ToListAsync(ct);

    /// <inheritdoc/>
    public async Task UpdateAsync(FishingTrip trip, CancellationToken ct = default)
    {
        if (await HasBlockerAsync(trip, ct))
            ActiveConflict();
        try
        {
            await _context.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ActiveCollision(ex) || ex is DbUpdateConcurrencyException)
        {
            throw new CreateConflictException("Trip status changed. Refresh and resolve the trip.");
        }
    }

    /// <inheritdoc/>
    public async Task DeleteAsync(Guid id, Guid userId, CancellationToken ct = default)
    {
        var trip = await GetByIdAsync(id, userId, ct);
        if (trip is null)
            return;

        _context.FishingTrips.Remove(trip);
        await _context.SaveChangesAsync(ct);
    }
}