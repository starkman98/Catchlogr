namespace Catchlogr.Sync.Abstractions;

/// <summary>
/// Orchestrates the two-way sync between the local SQLite database and the remote API.
/// </summary>
public interface ICatchSyncService
{
    /// <summary>Outcome of the last catch refresh, including dependency resolution.</summary>
    CatchRefreshResult LastRefresh { get; }

    /// <summary>
    /// Uploads dirty catches, then commits downloaded catches and their cursor together.
    /// </summary>
    Task SyncAsync(CancellationToken ct = default);
}
