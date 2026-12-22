using Catchlogr.Mobile.Core.Data;
using Catchlogr.Sync.Abstractions;
using Catchlogr.Sync.Entities;
using Catchlogr.Sync.Services;
using System.Net;

namespace Catchlogr.Mobile.Core.Services;

/// <summary>Serializes pending saves, page refreshes and logout preparation.</summary>
internal sealed class AccountSyncOrchestrator(
    AccountSession session, SyncOrchestrator sync,
    IFishingTripLocalRepository trips, ICatchLocalRepository catches, ICustomSpeciesStore choices) : ISyncOrchestrator
{
    /// <inheritdoc/>
    public Task SyncAsync(CancellationToken ct = default)
        => session.RunAsync(token =>
        {
            var owner = session.Active!;
            owner.Saves.AllowRetry();
            return RunAsync(owner, false, token);
        }, ct);

    /// <inheritdoc/>
    public Task RefreshAsync(CancellationToken ct = default)
        => session.RunAsync(token => RunAsync(session.Active!, false, token), ct);

    internal Task RetryAsync(AccountActivation owner, CancellationToken ct)
        => session.RunAsync(token => RunAsync(owner, true, token), ct);

    private async Task<bool> RunAsync(AccountActivation owner, bool automatic, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (owner != session.Active) throw new OperationCanceledException();
        var saves = owner.Saves;
        if (saves.NeedsLogin) return false;

        try
        {
            if (!automatic || await HasWorkAsync(saves, ct))
                await sync.SyncAsync(ct);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            saves.NeedsLogin = true;
            session.NotifyChecked(owner, false, saves.RecordOutcome([], false));
            ct.ThrowIfCancellationRequested();
            return false;
        }

        ct.ThrowIfCancellationRequested();
        var parents = await trips.GetDirtyAsync(ct);
        var children = await catches.GetDirtyAsync(ct);
        var rows = parents.Cast<ILocalSyncRow>().Concat(children);
        var retry = rows.Any(row => saves.CanUpload(row, parents)) || await HasPendingChoicesAsync(saves, ct);
        session.NotifyChecked(owner, retry, saves.RecordOutcome(rows, retry));
        return retry;
    }

    private async Task<bool> HasPendingChoicesAsync(PendingSaves saves, CancellationToken ct)
    {
        var pending = await choices.PendingAsync(ct);
        saves.RejectedChoices.IntersectWith(pending.Select(c => c.Id));
        return pending.Any(c => !saves.RejectedChoices.Contains(c.Id));
    }

    private async Task<bool> HasWorkAsync(PendingSaves saves, CancellationToken ct)
    {
        var parents = await trips.GetDirtyAsync(ct);
        return await HasPendingChoicesAsync(saves, ct) || parents.Any(row => !saves.IsRejected(row)) ||
               (await catches.GetDirtyAsync(ct)).Any(row => saves.CanUpload(row, parents));
    }
}
