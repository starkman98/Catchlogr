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
        Task<CustomSpecies?> Winner() => db.CustomSpecies.SingleOrDefaultAsync(s => s.Id == entry.Id, ct);
        var saved = await Winner() ?? await db.InsertOrRecoverAsync(entry, "PK_CustomSpecies", Winner, ct);
        return saved.UserId == entry.UserId ? saved : null;
    }
}
