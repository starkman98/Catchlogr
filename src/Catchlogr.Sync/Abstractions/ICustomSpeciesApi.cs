using Catchlogr.Contracts.CatchDTOs;

namespace Catchlogr.Sync.Abstractions;

/// <summary>Authenticated private choice transport.</summary>
public interface ICustomSpeciesApi
{
    /// <summary>Fetch the account's complete list.</summary>
    Task<List<CustomSpeciesDto>> ListAsync(CancellationToken ct);

    /// <summary>Replay an immutable create by its original GUID.</summary>
    Task<CustomSpeciesDto> CreateAsync(CustomSpeciesDto choice, CancellationToken ct);
}
