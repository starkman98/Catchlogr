using Catchlogr.Sync.Abstractions;
using Catchlogr.Sync.Entities;

namespace Catchlogr.Mobile.Core.Data;

/// <summary>Starts an outing and saves its first detail in a single local commit.</summary>
public interface ICatchTripRepository : IFishingTripLocalRepository
{
    /// <summary>Rejects a competing open trip and rolls back both rows on failure.</summary>
    Task StartWithCatchAsync(CatchLocalEntity fish, CancellationToken ct = default);
}
