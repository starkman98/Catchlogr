using Catchlogr.Contracts.CatchDTOs;

namespace Catchlogr.Sync.Abstractions;

/// <summary>Immutable choices in the active backend and account.</summary>
public interface ICustomSpeciesStore
{
    /// <summary>Opaque lifetime token used to discard stale picker results.</summary>
    object? Scope { get; }

    /// <summary>Read all choices including offline creations.</summary>
    Task<List<CustomSpeciesDto>> ListAsync(CancellationToken ct);

    /// <summary>Read unconfirmed creations.</summary>
    Task<List<CustomSpeciesDto>> PendingAsync(CancellationToken ct);

    /// <summary>Persist a choice before exposing it for reuse.</summary>
    Task AddAsync(CustomSpeciesDto choice, CancellationToken ct);

    /// <summary>Merge confirmed choices without replacing a conflicting local name.</summary>
    Task MergeAsync(IEnumerable<CustomSpeciesDto> choices, CancellationToken ct);
}
