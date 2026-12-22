using Catchlogr.Mobile.Core.Data;
using Catchlogr.Sync.Abstractions;
using Catchlogr.Sync.Entities;
using Catchlogr.Sync.Services;
using System.Net;

namespace Catchlogr.Mobile.Core.Services;

/// <summary>Serializes pending saves, page refreshes and logout preparation.</summary>
internal sealed class AccountSyncOrchestrator(
    AccountSession session, SyncOrchestrator sync,
    IFishingTripLocalRepository trips, ICatchLocalRepository catches, ICustomSpeciesStore choices,
    ITallyStore? tallies = null) : ISyncOrchestrator
{
    /// <inheritdoc/>
    public Task SyncAsync(CancellationToken ct = default)
        => session.RunAsync(token =>
        {
            var owner = session.Active!;
            owner.Saves.AllowRetry();
            return RunAsync(owner, null, token);
        }, ct);

    /// <inheritdoc/>
    public Task RefreshAsync(CancellationToken ct = default)
        => session.RunAsync(token => RunAsync(session.Active!, null, token), ct);

    internal Task RetryAsync(AccountActivation owner, Func<CancellationToken, Task> reloadVisibleTrip, CancellationToken ct)
        => session.RunAsync(token => RunAsync(owner, reloadVisibleTrip, token), ct);

    private async Task<bool> RunAsync(AccountActivation owner, Func<CancellationToken, Task>? reloadVisibleTrip, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (owner != session.Active) throw new OperationCanceledException();
        var saves = owner.Saves;
        if (saves.NeedsLogin) return false;

        try
        {
            await RefreshIfNeededAsync(saves, reloadVisibleTrip, ct);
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
        var rows = parents.Cast<ILocalSyncRow>().Concat(children).Concat(await PendingTalliesAsync(ct));
        var pendingChoices = saves.HasPendingChoices(await choices.PendingAsync(ct));
        var retry = saves.NeedsRefresh || pendingChoices || rows.Any(row => saves.CanUpload(row, parents));
        session.NotifyChecked(owner, retry, saves.RecordOutcome(rows, retry));
        return retry;
    }

    private async Task RefreshIfNeededAsync(PendingSaves saves, Func<CancellationToken, Task>? reloadVisibleTrip,
        CancellationToken ct)
    {
        if (reloadVisibleTrip is not null && !await HasWorkAsync(saves, ct)) return;
        await sync.SyncAsync(ct);
        if (sync.CatchRefresh == CatchRefreshResult.Complete && reloadVisibleTrip is not null)
            await reloadVisibleTrip(ct);
        saves.RecordRefresh(sync.CatchRefresh);
    }

    private async Task<List<TallyLocalEntity>> PendingTalliesAsync(CancellationToken ct)
        => tallies is null ? [] : await tallies.PendingAsync(ct);

    private async Task<bool> HasWorkAsync(PendingSaves saves, CancellationToken ct)
    {
        var parents = await trips.GetDirtyAsync(ct);
        if (saves.NeedsRefresh || saves.HasPendingChoices(await choices.PendingAsync(ct))) return true;
        return parents.Any(row => !saves.IsRejected(row)) ||
               (await PendingTalliesAsync(ct)).Any(row => saves.CanUpload(row, parents)) ||
               (await catches.GetDirtyAsync(ct)).Any(row => saves.CanUpload(row, parents));
    }
}
