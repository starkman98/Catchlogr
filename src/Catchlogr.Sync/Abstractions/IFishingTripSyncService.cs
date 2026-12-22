namespace Catchlogr.Sync.Abstractions;

/// <summary>
/// Orchestrates the two-way sync between the local SQLite database and the remote API.
/// </summary>
public interface IFishingTripSyncService
{
    /// <summary>
    /// Uploads dirty trips, then commits downloaded trips and their cursor together.
    /// </summary>
    Task SyncAsync(CancellationToken ct = default);
}