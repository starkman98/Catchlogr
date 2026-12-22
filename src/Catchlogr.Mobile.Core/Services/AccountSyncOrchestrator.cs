using Catchlogr.Mobile.Core.Data;
using Catchlogr.Sync.Abstractions;
using Catchlogr.Sync.Services;

namespace Catchlogr.Mobile.Core.Services;

/// <summary>Serializes full runs from every page and logout preparation.</summary>
internal sealed class AccountSyncOrchestrator(AccountSession session, SyncOrchestrator sync) : ISyncOrchestrator
{
    /// <inheritdoc/>
    public Task SyncAsync(CancellationToken ct = default)
        => session.RunAsync(async token =>
        {
            await sync.SyncAsync(token);
            return true;
        }, ct);
}
