using Catchlogr.Domain.Entities;
using Catchlogr.Domain.Interfaces;
using Catchlogr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Catchlogr.Infrastructure.Repositories;

/// <summary>Resolve concurrent creates against the immutable primary key.</summary>
public sealed class CustomSpeciesRepository(CatchlogrDbContext db) : ICustomSpeciesRepository
{
    /// <inheritdoc/>
    public Task<List<CustomSpecies>> ListAsync(Guid owner, CancellationToken ct) =>
        db.CustomSpecies.Where(s => s.UserId == owner).ToListAsync(ct);

    /// <inheritdoc/>
    public Task<CustomSpecies?> FindAsync(Guid owner, Guid id, CancellationToken ct) =>
        db.CustomSpecies.SingleOrDefaultAsync(s => s.UserId == owner && s.Id == id, ct);

    /// <inheritdoc/>
    public async Task<CustomSpecies?> AddAsync(CustomSpecies entry, CancellationToken ct)
    {
        // The global key may already belong to another account. Only project existence.
        if (await db.CustomSpecies.AnyAsync(s => s.Id == entry.Id, ct))
            return await FindAsync(entry.UserId, entry.Id, ct);

        db.CustomSpecies.Add(entry);
        try
        {
            await db.SaveChangesAsync(ct);
            return entry;
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException
            { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation, ConstraintName: "PK_CustomSpecies" })
        {
            // A concurrent foreign winner is inaccessible, just like a pre-existing one.
            db.Entry(entry).State = EntityState.Detached;
            return await FindAsync(entry.UserId, entry.Id, ct);
        }
    }
}
