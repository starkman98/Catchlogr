using Catchlogr.Domain.Entities;
using Catchlogr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Catchlogr.Api.IntegrationTests;

/// <summary>Commit a competing create between the lookup and the PostgreSQL insert.</summary>
internal sealed class ConcurrentSpeciesInsert(DbContextOptions<CatchlogrDbContext> options, CustomSpecies winner)
    : SaveChangesInterceptor
{
    /// <inheritdoc/>
    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
        InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        await using var other = new CatchlogrDbContext(options);
        other.CustomSpecies.Add(winner);
        await other.SaveChangesAsync(cancellationToken);
        return result;
    }
}
