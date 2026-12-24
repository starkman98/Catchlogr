using Catchlogr.Domain.Entities;

namespace Catchlogr.Domain.Interfaces;

/// <summary>Owner-scoped access to immutable private names.</summary>
public interface ICustomSpeciesRepository
{
    /// <summary>List one account's choices.</summary>
    Task<List<CustomSpecies>> ListAsync(Guid owner, CancellationToken ct);

    /// <summary>Find one choice owned by this account.</summary>
    Task<CustomSpecies?> FindAsync(Guid owner, Guid id, CancellationToken ct);

    /// <summary>Insert or return the owning account's original entry on replay.</summary>
    Task<CustomSpecies?> AddAsync(CustomSpecies entry, CancellationToken ct);
}
