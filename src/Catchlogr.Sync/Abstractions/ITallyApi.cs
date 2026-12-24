using Catchlogr.Contracts.CatchDTOs;

namespace Catchlogr.Sync.Abstractions;

/// <summary>Authenticated membership exchange.</summary>
public interface ITallyApi
{
    /// <summary>Read all memberships including removals.</summary>
    Task<List<TallyDto>> ListAsync(CancellationToken ct);

    /// <summary>Replay one stable membership revision.</summary>
    Task<TallyDto> SaveAsync(TallyDto change, CancellationToken ct);
}
