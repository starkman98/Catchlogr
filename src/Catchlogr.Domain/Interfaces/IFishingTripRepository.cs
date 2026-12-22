using Catchlogr.Domain.Entities;
using Catchlogr.Domain.ValueObjects;

namespace Catchlogr.Domain.Interfaces;

/// <summary>
/// Repository interface for fishing trip data access.
/// Defined in Domain — implemented in Infrastructure (Dependency Inversion).
/// </summary>
public interface IFishingTripRepository
{
    /// <summary>Returns the distinct activity flags of other trips without known ends for this owner.</summary>
    Task<bool?[]> GetOtherActivityFlagsAsync(Guid userId, Guid exceptId, CancellationToken ct);

    /// <summary>Checks whether changed trip bounds would exclude existing fish.</summary>
    Task<bool> ExcludesCatchesAsync(FishingTrip trip, CancellationToken ct);

    /// <summary>Returns all trips ordered by StartTime descending.</summary>
    Task<List<FishingTrip>> GetAllAsync(Guid userId, CancellationToken ct = default);

    /// <summary>Returns a single trip by GUID, or null if not found.</summary>
    Task<FishingTrip?> GetByIdAsync(Guid id, Guid userId, CancellationToken ct = default);

    /// <summary>
    /// Returns all trips modified after the given UTC timestamp, ordered by LastModified ascending.
    /// Used by the mobile sync service to download only incremental changes.
    /// </summary>
    Task<List<FishingTrip>> GetModifiedSinceAsync(Guid userId, DateTime since, CancellationToken ct = default);

    /// <summary>Finds a previous create in the authenticated account.</summary>
    Task<FishingTrip?> FindCreateAsync(CreateIdentity identity, CancellationToken ct);

    /// <summary>Inserts a create or returns the winner of a concurrent insert.</summary>
    Task<FishingTrip> AddAsync(FishingTrip entity, CancellationToken ct = default);

    /// <summary>Saves changes to an existing trip.</summary>
    Task UpdateAsync(FishingTrip trip, CancellationToken ct = default);

    /// <summary>Deletes a trip by GUID. No-op if not found.</summary>
    Task DeleteAsync(Guid id, Guid userId, CancellationToken ct = default);
}
