using Catchlogr.Domain.Entities;
using Catchlogr.Domain.ValueObjects;

namespace Catchlogr.Domain.Interfaces;

public interface ICatchRepository
{
    /// <summary>Returns all catches belonging to the specified user.</summary>
    Task<List<Catch>> GetAllAsync(Guid userId, CancellationToken ct = default);

    /// <summary>Returns a catch when it belongs to the specified user. by GUID, or null if not found.</summary>
    Task<Catch?> GetByIdAsync(Guid id, Guid userId, CancellationToken ct = default);

    /// <summary>Returns catches for a trip belonging to the specified user.</summary>
    Task<List<Catch>> GetByTripIdAsync(Guid tripId, Guid userId, CancellationToken ct = default);

    /// <summary>
    /// Returns all Catches that belong to the specified user modified after the given UTC timestamp, ordered by LastModified ascending.
    /// Used by the mobile sync service to download only incremental changes.
    /// </summary>
    Task<List<Catch>> GetModifiedSinceAsync(Guid userId, DateTime since, CancellationToken ct = default);

    /// <summary>Finds a previous create in the authenticated account.</summary>
    Task<Catch?> FindCreateAsync(CreateIdentity identity, CancellationToken ct);

    /// <summary>Inserts a create or returns the winner of a concurrent insert.</summary>
    Task<Catch> AddAsync(Catch entity, CancellationToken ct = default);

    /// <summary>Saves changes to an existing Catch.</summary>
    Task UpdateAsync(Catch catchToUpdate, CancellationToken ct = default);

    /// <summary>Deletes a catch when it belongs to the specified user.</summary>
    Task DeleteAsync(Guid id, Guid userId, CancellationToken ct = default);
}
