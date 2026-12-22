namespace Catchlogr.Sync.Abstractions;

/// <summary>
/// Orchestrates the two-way sync between the local SQLite database and the remote API.
/// </summary>
public interface ICatchSyncService
{
    /// <summary>
    /// Uploads dirty catches, then commits downloaded catches and their cursor together.
    /// </summary>
    Task SyncAsync(CancellationToken ct = default);
}
