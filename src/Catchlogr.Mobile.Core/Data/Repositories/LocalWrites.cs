using Catchlogr.Sync.Entities;
using SQLite;

namespace Catchlogr.Mobile.Core.Data.Repositories;

/// <summary>Compare and apply within one SQLite transaction, without holding locks during HTTP.</summary>
internal static class LocalWrites
{
    internal static void Edit<T>(SQLiteConnection db, T edit) where T : class, ILocalSyncRow, new()
    {
        var current = db.Find<T>(edit.Id);
        if (current is null || current.IsDeleted)
            return;

        if (edit is FishingTripLocalEntity trip && current is FishingTripLocalEntity saved)
            TripRules.CheckSnapshot(trip, saved);

        edit.ClientCreateId = current.ClientCreateId;
        edit.ServerId = current.ServerId;
        edit.LocalRevision = (current.LocalRevision ?? 1) + 1;
        edit.IsDirty = true;
        edit.LastModifiedUtc = DateTime.UtcNow;
        if (edit is CatchLocalEntity fish && current is CatchLocalEntity stored)
        {
            fish.DetailOf = stored.DetailOf;
            MergeCatchState(fish, stored);
            TallyStore.ReviseDraft(db, fish);
        }
        db.Update(edit);
    }

    private static void MergeCatchState(CatchLocalEntity edit, CatchLocalEntity stored)
    {
        edit.FishingTripServerId = stored.FishingTripServerId ?? edit.FishingTripServerId;
        if (edit.IsPhotoRemovalPending == true)
        {
            edit.IsPhotoRemovalPending = true;
            edit.PhotoUrl = null;
            edit.PhotoUrlPendingDeletion = stored.PhotoUrl ?? stored.PhotoUrlPendingDeletion;
            return;
        }

        if (edit.IsPhotoUploadPending && edit.LocalPhotoPath != stored.LocalPhotoPath)
        {
            edit.PhotoUrlPendingDeletion = stored.PhotoUrl ?? stored.PhotoUrlPendingDeletion;
            return;
        }

        // A text-only save may have read the photo fields before upload completed.
        edit.PhotoUrl = stored.PhotoUrl;
        edit.LocalPhotoPath = stored.LocalPhotoPath;
        edit.IsPhotoUploadPending = stored.IsPhotoUploadPending;
        edit.PhotoUrlPendingDeletion = stored.PhotoUrlPendingDeletion;
        edit.IsPhotoRemovalPending = stored.IsPhotoRemovalPending;
    }

    internal static void Delete<T>(SQLiteConnection db, int id) where T : class, ILocalSyncRow, new()
    {
        var current = db.Find<T>(id);
        if (current is null || current.IsDeleted)
            return;

        current.IsDeleted = true;
        current.IsDirty = true;
        current.LocalRevision = (current.LocalRevision ?? 1) + 1;
        current.LastModifiedUtc = DateTime.UtcNow;
        if (current is CatchLocalEntity fish) TallyStore.ReviseDraft(db, fish);
        db.Update(current);
    }

    internal static bool Apply<T>(SQLiteConnection db, T reply) where T : class, ILocalSyncRow, new()
    {
        if (reply is FishingTripLocalEntity trip)
            TripRules.PrepareDownload(db, trip);

        if (reply.Id == 0)
            return db.Insert(reply) == 1;

        var current = db.Find<T>(reply.Id);
        if (current is null)
            return false;

        if (current.LocalRevision == reply.LocalRevision)
            return db.Update(reply) == 1;

        LinkLateReply(db, current, reply);
        return false;
    }

    private static void LinkLateReply<T>(SQLiteConnection db, T current, T reply) where T : class, ILocalSyncRow
    {
        if (current.ServerId is null && current.ClientCreateId == reply.ClientCreateId)
        {
            current.ServerId = reply.ServerId;
            if (current is CatchLocalEntity fish && reply is CatchLocalEntity created)
                fish.FishingTripServerId = created.FishingTripServerId;
            db.Update(current);
        }
    }
}
