using Catchlogr.Domain.Entities;

namespace Catchlogr.Domain.Interfaces;

/// <summary>Trip-owned tally storage, including removals for replay protection.</summary>
public interface ITallyRepository
{
    /// <summary>Read the owner's complete membership snapshot.</summary>
    Task<List<SpeciesTally>> ListAsync(Guid owner, CancellationToken ct);

    /// <summary>Find a membership by identity within the owned trip.</summary>
    Task<SpeciesTally?> FindAsync(Guid owner, SpeciesTally key, CancellationToken ct);

    /// <summary>Insert or advance the observed revision atomically.</summary>
    Task SaveAsync(SpeciesTally change, SpeciesTally? previous, CancellationToken ct,
        IReadOnlyList<Catch>? details = null);
}
