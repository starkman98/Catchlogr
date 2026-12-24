using Catchlogr.Contracts.FishingTripDTOs;
using Catchlogr.Application.Validators;
using Catchlogr.Sync.Entities;
using SQLite;

namespace Catchlogr.Mobile.Core.Data.Repositories;

internal static class TripRules
{
    internal static void CheckSnapshot(FishingTripLocalEntity edit, FishingTripLocalEntity saved)
    {
        if (edit.OriginalTiming != saved.Timing || edit.ClientCreateId != saved.ClientCreateId)
            throw new TripValidationException("This trip changed. Reopen it before editing.");
    }

    internal static void PrepareDownload(SQLiteConnection db, FishingTripLocalEntity trip)
    {
        if (trip.IsActive == true && db.ExecuteScalar<int>("""
            SELECT COUNT(*) FROM FishingTripLocalEntity WHERE Id <> ? AND IsDeleted = 0 AND IsActive = 1
            """, trip.Id) > 0)
            trip.IsActive = null; // Surface a competing server trip for explicit resolution.
    }

    internal static void Validate(SQLiteConnection db, FishingTripLocalEntity trip, DateTime utcNow)
    {
        var bounds = new TripTimeBounds(trip.StartTime, trip.EndTime);
        if (TripChronology.TimeError(bounds, trip.IsActive, trip.PlannedEndTime, utcNow) is { } error)
            throw new TripValidationException(error);
        if (trip.IsActive == true)
            ValidateStart(db, trip.Id);
        if (trip.Id != 0 && db.ExecuteScalar<int>("""
            SELECT COUNT(*) FROM CatchLocalEntity WHERE FishingTripLocalId = ? AND IsDeleted = 0
            AND (CaughtAt < ? OR CaughtAt > ?)
            """, trip.Id, bounds.First, bounds.Last) > 0)
            throw new TripValidationException("Trip times must include all catches.");
    }

    private static void ValidateStart(SQLiteConnection db, int id)
    {
        if (db.Find<FishingTripLocalEntity>(id) is { IsActive: false })
            throw new TripValidationException("This trip has already ended.");
        if (db.ExecuteScalar<int>("""
            SELECT COUNT(*) FROM FishingTripLocalEntity WHERE Id <> ? AND IsDeleted = 0
            AND EndTime IS NULL AND (IsActive IS NULL OR IsActive = 1)
            """, id) > 0)
            throw new TripValidationException("End the other active or unreviewed trips first.");
    }
}
