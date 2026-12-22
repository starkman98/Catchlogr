namespace Catchlogr.Sync.Abstractions;

/// <summary>
/// Coordinates sync services that must run in a specific order.
/// </summary>
public interface ISyncOrchestrator
{
    /// <summary>
    /// Runs a complete application sync.
    /// </summary>
    Task SyncAsync(CancellationToken ct = default);

    /// <summary>Refreshes on page appearance without requesting another attempt at rejected edits.</summary>
    Task RefreshAsync(CancellationToken ct = default) => SyncAsync(ct);
}
