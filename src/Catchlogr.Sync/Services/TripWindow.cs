using Catchlogr.Contracts.FishingTripDTOs;
using Catchlogr.Sync.Abstractions;
using Catchlogr.Sync.Entities;
using Microsoft.Extensions.Logging;

namespace Catchlogr.Sync.Services;

/// <summary>Allows a corrected catch to move before its pending trip can be narrowed.</summary>
internal sealed class TripWindow(IFishingTripLocalRepository trips, IFishingTripApiClient api,
    ILogger logger, IUploadPolicy? policy)
{
    internal async Task<bool> PrepareAsync(CatchLocalEntity fish, CancellationToken ct)
    {
        if (fish.IsDeleted)
            return true;

        var local = await trips.GetByIdAsync(fish.FishingTripLocalId, ct);
        if (local is not { IsDeleted: false })
            return false;
        if (!local.IsDirty || fish.CaughtAt is null)
            return true;
        if (!Guid.TryParse(local.ServerId, out var id))
            return false;
        return await EnsureBoundsAsync(local, id, fish.CaughtAt.Value, ct);
    }

    private async Task<bool> EnsureBoundsAsync(FishingTripLocalEntity local, Guid id, DateTime caughtAt, CancellationToken ct)
    {
        try
        {
            var remote = await api.GetByIdAsync(id, ct);
            if (remote is null)
                return false;
            if (Contains(remote, caughtAt))
                return true;
            if (policy?.IsRejected(local) == true)
                return false;

            // Never acknowledge this intermediate response locally. The original dirty
            // revision drives the final PUT after the children fit, even after restart.
            var expanded = await api.UpdateAsync(id, Expand(remote, local), ct);
            return expanded is not null && Contains(expanded, caughtAt);
        }
        catch (Exception ex) when (SyncFailure.CanContinue(ex, ct))
        {
            // A parent failure must not park a valid child revision.
            logger.LogWarning("Trip correction pending for LocalId={Id} ({ErrorType}).", local.Id, ex.GetType().Name);
            return false;
        }
    }

    private static bool Contains(FishingTripResponse trip, DateTime time)
        => new TripTimeBounds(trip.StartTime, trip.EndTime).Contains(time);

    private static UpdateFishingTripRequest Expand(FishingTripResponse remote, FishingTripLocalEntity local)
    {
        var bounds = new TripTimeBounds(remote.StartTime, remote.EndTime);
        var start = local.StartTime < bounds.First ? local.StartTime : remote.StartTime;
        var end = local.EndTime is null || local.EndTime > bounds.Last ? local.EndTime : remote.EndTime;
        return new(remote.Name, remote.LocationName, remote.WaterTemp, remote.WeatherDescription,
            remote.Latitude, remote.Longitude, start, end, remote.Note, remote.IsActive, remote.PlannedEndTime);
    }
}
