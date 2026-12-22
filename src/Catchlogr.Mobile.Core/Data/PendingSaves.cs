using Catchlogr.Contracts.CatchDTOs;
using Catchlogr.Sync.Abstractions;
using Catchlogr.Sync.Entities;

namespace Catchlogr.Mobile.Core.Data;

/// <summary>Accessed under one activation's sync lock. A new edit is always eligible.</summary>
internal sealed class PendingSaves
{
    private readonly Dictionary<(Type, int), long?> _rejected = [];

    internal bool NeedsLogin { get; set; }
    internal int Attempts { get; private set; }

    internal void Reject(ILocalSyncRow row) => _rejected[(row.GetType(), row.Id)] = row.LocalRevision;

    internal bool IsRejected(ILocalSyncRow row)
        => row is FishingTripLocalEntity { IsDeleted: false, ServerId: null, IsActive: null, EndTime: null }
            || _rejected.TryGetValue((row.GetType(), row.Id), out var revision) && revision == row.LocalRevision;

    private readonly HashSet<Guid> _rejectedChoices = [];

    private CatchRefreshResult _refresh;
    internal bool NeedsRefresh => _refresh is CatchRefreshResult.MissingSpecies or CatchRefreshResult.MissingTallies;

    internal void RecordRefresh(CatchRefreshResult result)
    {
        if (result != CatchRefreshResult.Deferred)
            _refresh = result;
    }

    internal void Reject(Guid id) => _rejectedChoices.Add(id);
    internal bool IsRejected(Guid id) => _rejectedChoices.Contains(id);

    internal bool HasPendingChoices(List<CustomSpeciesDto> pending)
    {
        _rejectedChoices.IntersectWith(pending.Select(c => c.Id));
        return pending.Any(c => !IsRejected(c.Id));
    }

    internal void AllowRetry()
    {
        _rejected.Clear();
        _rejectedChoices.Clear();
    }

    internal bool CanUpload(ILocalSyncRow row, List<FishingTripLocalEntity> trips)
    {
        if (IsRejected(row)) return false;
        if (row is CatchLocalEntity { IsDeleted: false, CustomSpeciesId: Guid id } && _rejectedChoices.Contains(id))
            return false;
        if (row is TallyLocalEntity tally)
            return CanUploadTally(tally, trips);
        if (row is not CatchLocalEntity { ServerId: null } fish) return true;
        return !trips.Any(t => t.Id == fish.FishingTripLocalId && t.ServerId is null && IsRejected(t));
    }

    private bool CanUploadTally(TallyLocalEntity tally, List<FishingTripLocalEntity> trips)
    {
        if (tally.CustomSpeciesId is Guid custom && IsRejected(custom)) return false;
        var parent = trips.Find(t => t.Id == tally.TripId);
        if (parent is null || parent is { IsDeleted: false, ServerId: not null }) return true;
        return !IsRejected(parent);
    }

    internal string RecordOutcome(IEnumerable<ILocalSyncRow> rows, bool retry)
    {
        Attempts = retry ? Math.Min(Attempts + 1, 5) : 0;
        if (NeedsLogin)
            return "Sign out from Fishing Trips and sign back in to sync. Local saves are kept.";
        if (_refresh == CatchRefreshResult.MissingTallies) return "Tallies may be incomplete. Retrying the download.";
        if (_refresh == CatchRefreshResult.MissingSpecies) return "Catch history may be incomplete. Retrying the private species and catch download.";
        return DescribePending(rows);
    }

    private string DescribePending(IEnumerable<ILocalSyncRow> rows)
    {
        if (_rejectedChoices.Count > 0) return "Couldn’t sync a private species. Check the choice and retry.";
        var rejected = rows.FirstOrDefault(IsRejected);
        if (rejected is FishingTripLocalEntity { IsActive: null, EndTime: null } pending)
            return $"Review “{pending.Name}” to keep it active or end it.";
        if (rejected is FishingTripLocalEntity trip)
            return $"Couldn’t save trip “{trip.Name}”. Check the details and retry.";
        if (rejected is TallyLocalEntity) return "Couldn’t save a tally. Refresh the trip and retry.";
        if (rejected is CatchLocalEntity fish)
            return $"Couldn’t save catch “{fish.Species}”. Check the details and retry.";
        return Attempts >= 3 ? "Changes saved locally. Still trying to sync." : string.Empty;
    }
}
