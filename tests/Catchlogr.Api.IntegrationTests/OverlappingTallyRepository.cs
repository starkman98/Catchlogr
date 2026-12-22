using Catchlogr.Domain.Entities;
using Catchlogr.Domain.Interfaces;
using Catchlogr.Infrastructure.Repositories;

namespace Catchlogr.Api.IntegrationTests;

/// <summary>Pause after both requests read the same prefix, before either checks the catch keys.</summary>
internal sealed class OverlappingTallyRepository(TallyRepository repository, Func<int, CancellationToken, Task> pause)
    : ITallyRepository
{
    /// <inheritdoc/>
    public Task<List<SpeciesTally>> ListAsync(Guid owner, CancellationToken ct) => repository.ListAsync(owner, ct);

    /// <inheritdoc/>
    public Task<SpeciesTally?> FindAsync(Guid owner, SpeciesTally key, CancellationToken ct) =>
        repository.FindAsync(owner, key, ct);

    /// <inheritdoc/>
    public async Task SaveAsync(SpeciesTally change, SpeciesTally? previous, CancellationToken ct,
        IReadOnlyList<Catch>? details = null)
    {
        if (previous is not null) await pause(details?.Count ?? 0, ct);
        await repository.SaveAsync(change, previous, ct, details);
    }
}
