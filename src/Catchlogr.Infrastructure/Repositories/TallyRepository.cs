using Catchlogr.Application.Exceptions;
using Catchlogr.Domain.Entities;
using Catchlogr.Domain.Interfaces;
using Catchlogr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Catchlogr.Infrastructure.Repositories;

/// <summary>Scope reads through the parent and compare revisions on update.</summary>
public sealed class TallyRepository(CatchlogrDbContext db) : ITallyRepository
{
    private IQueryable<SpeciesTally> Owned(Guid owner) =>
        db.Tallies.Where(t => db.FishingTrips.Any(p => p.Id == t.TripId && p.UserId == owner));

    /// <inheritdoc/>
    public Task<List<SpeciesTally>> ListAsync(Guid owner, CancellationToken ct) =>
        Owned(owner).AsNoTracking().ToListAsync(ct);

    /// <inheritdoc/>
    public Task<SpeciesTally?> FindAsync(Guid owner, SpeciesTally key, CancellationToken ct) =>
        Owned(owner).SingleOrDefaultAsync(t => t.TripId == key.TripId && t.SpeciesId == key.SpeciesId
            && t.CustomSpeciesId == key.CustomSpeciesId, ct);

    /// <inheritdoc/>
    public async Task SaveAsync(SpeciesTally change, SpeciesTally? previous, CancellationToken ct,
        IReadOnlyList<Catch>? details = null)
    {
        if (previous is null)
        {
            if (await db.Tallies.AnyAsync(t => t.Id == change.Id, ct))
                throw new NotFoundException("Tally unavailable.");
            db.Tallies.Add(change);
        }
        else db.Entry(previous).CurrentValues.SetValues(change);

        await StageDetailsAsync(details, ct);

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw Conflict();
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.ForeignKeyViolation })
        {
            throw Conflict();
        }
    }

    private async Task StageDetailsAsync(IReadOnlyList<Catch>? details, CancellationToken ct)
    {
        if (details is not { Count: > 0 }) return;
        var owner = details[0].CreateUserId;
        var keys = details.Select(c => c.ClientCreateId).ToArray();
        if (await db.Catches.AnyAsync(c => c.CreateUserId == owner && keys.Contains(c.ClientCreateId), ct))
            throw Conflict();
        db.Catches.AddRange(details);
    }

    private static ResourceConflictException Conflict() => new("Tally changed during save. Refresh and retry.");
}
