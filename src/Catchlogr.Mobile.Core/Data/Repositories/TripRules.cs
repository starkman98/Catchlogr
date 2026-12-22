using Catchlogr.Sync.Entities;
using SQLite;

namespace Catchlogr.Mobile.Core.Data.Repositories;

internal static class TripRules
{
    internal static void PrepareDownload(SQLiteConnection db, FishingTripLocalEntity trip)
    {
        if (trip.IsActive == true && db.ExecuteScalar<int>("""
            SELECT COUNT(*) FROM FishingTripLocalEntity WHERE Id <> ? AND IsDeleted = 0 AND IsActive = 1
            """, trip.Id) > 0)
            trip.IsActive = null; // Surface a competing server trip for explicit resolution.
    }

    internal static void Validate(SQLiteConnection db, FishingTripLocalEntity trip)
    {
        if (trip.IsActive == true && trip.EndTime.HasValue)
            throw new TripValidationException("An active trip cannot have an end time.");
        if (trip.EndTime?.Ticks / TimeSpan.TicksPerMicrosecond <= trip.StartTime.Ticks / TimeSpan.TicksPerMicrosecond)
            throw new TripValidationException("Choose an actual end after the start.");
        if (trip.IsActive == true)
            ValidateStart(db, trip.Id);
        if (trip.Id != 0 && db.ExecuteScalar<int>("""
            SELECT COUNT(*) FROM CatchLocalEntity WHERE FishingTripLocalId = ? AND IsDeleted = 0
            AND (CaughtAt < ? OR CaughtAt > ?)
            """, trip.Id, trip.StartTime, trip.EndTime) > 0)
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
