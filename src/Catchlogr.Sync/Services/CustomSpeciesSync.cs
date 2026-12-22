using Catchlogr.Sync.Abstractions;
using Microsoft.Extensions.Logging;

namespace Catchlogr.Sync.Services;

/// <summary>Confirm immutable dependencies before uploading or applying dependent catches.</summary>
public sealed class CustomSpeciesSync(ICustomSpeciesStore store, ICustomSpeciesApi api, IUploadPolicy policy, ILogger<CustomSpeciesSync> logger)
{
    internal bool RefreshFailed { get; private set; }

    internal async Task<HashSet<Guid>> ReconcileAsync(CancellationToken ct)
    {
        foreach (var choice in await store.PendingAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            if (policy.IsRejected(choice.Id)) continue;
            try
            {
                var saved = await api.CreateAsync(choice, ct);
                if (saved == choice) await store.MergeAsync([saved], ct);
            }
            catch (Exception ex) when (SyncFailure.CanContinue(ex, ct))
            {
                policy.RecordFailure(choice.Id, ex);
                logger.LogWarning("Private species upload pending ({ErrorType}).", ex.GetType().Name);
            }
        }

        try
        {
            await store.MergeAsync(await api.ListAsync(ct), ct);
            RefreshFailed = false;
        }
        catch (Exception ex) when (SyncFailure.CanContinue(ex, ct))
        {
            RefreshFailed = true;
            logger.LogWarning("Private species refresh deferred ({ErrorType}).", ex.GetType().Name);
        }

        // Snapshot all choices first so a concurrent creation cannot appear confirmed.
        var confirmed = (await store.ListAsync(ct)).Select(c => c.Id).ToHashSet();
        confirmed.ExceptWith((await store.PendingAsync(ct)).Select(c => c.Id));
        return confirmed;
    }
}
