using Catchlogr.Sync.Abstractions;
using Catchlogr.Sync.Entities;
using Microsoft.Extensions.Logging;

namespace Catchlogr.Sync.Services;

/// <summary>Exchange memberships after trips and private species are available.</summary>
public sealed class TallySync(ITallyStore store, ITallyApi api, IFishingTripLocalRepository trips,
    IUploadPolicy policy, ILogger<TallySync> logger)
{
    internal bool HasConversions { get; private set; }

    internal async Task<bool> ReconcileAsync(HashSet<Guid> confirmed, TripWindow window, CancellationToken ct)
    {
        foreach (var row in await store.PendingAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            if (policy.IsRejected(row)) continue;
            if (row.CustomSpeciesId is Guid custom && !confirmed.Contains(custom)) continue;
            try
            {
                await UploadAsync(row, window, ct);
            }
            catch (Exception ex) when (SyncFailure.CanContinue(ex, ct))
            {
                SyncFailure.RecordUpload(policy, logger, row, ex);
            }
        }

        return await DownloadAsync(ct);
    }

    private async Task<bool> DownloadAsync(CancellationToken ct)
    {
        try
        {
            var rows = await api.ListAsync(ct);
            HasConversions = rows.Any(r => r.Taps?.Any(t => t.DetailOf.HasValue) == true);
            await store.MergeAsync(rows, ct);
            return true;
        }
        catch (Exception ex) when (SyncFailure.CanContinue(ex, ct))
        {
            logger.LogWarning("Tally refresh deferred ({ErrorType}).", ex.GetType().Name);
            return false;
        }
    }

    private async Task UploadAsync(TallyLocalEntity row, TripWindow window, CancellationToken ct)
    {
        var trip = await trips.GetByIdAsync(row.TripId, ct);
        if (!Guid.TryParse(trip?.ServerId, out var parent)) return;
        var request = row.ToRequest(parent);
        var upload = row.PendingDetails is null ? request : request with { Details = row.Drafts() };
        foreach (var draft in upload.Details ?? [])
        {
            var fish = new CatchLocalEntity { FishingTripLocalId = row.TripId, IsDeleted = draft.Deleted,
                CaughtAt = draft.Fish.CaughtAt };
            if (!await window.PrepareAsync(fish, ct)) return;
        }
        var saved = await api.SaveAsync(upload, ct);
        if (request.TripId == saved.TripId && row.Matches(saved)) await store.MergeAsync([saved], ct);
    }
}
