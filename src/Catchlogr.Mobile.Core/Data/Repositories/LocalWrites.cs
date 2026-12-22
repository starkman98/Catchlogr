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

        edit.ClientCreateId = current.ClientCreateId;
        edit.ServerId = current.ServerId;
        edit.LocalRevision = (current.LocalRevision ?? 1) + 1;
        edit.IsDirty = true;
        edit.LastModifiedUtc = DateTime.UtcNow;
        if (edit is CatchLocalEntity fish && current is CatchLocalEntity stored)
            fish.FishingTripServerId = stored.FishingTripServerId ?? fish.FishingTripServerId;
        db.Update(edit);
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
        db.Update(current);
    }

    internal static bool Apply<T>(SQLiteConnection db, T reply) where T : class, ILocalSyncRow, new()
    {
        if (reply.Id == 0)
            return db.Insert(reply) == 1;

        var current = db.Find<T>(reply.Id);
        if (current is null)
            return false;

        if (current.LocalRevision == reply.LocalRevision)
            return db.Update(reply) == 1;

        if (current.ServerId is null && current.ClientCreateId == reply.ClientCreateId)
        {
            current.ServerId = reply.ServerId;
            if (current is CatchLocalEntity fish && reply is CatchLocalEntity created)
                fish.FishingTripServerId = created.FishingTripServerId;
            db.Update(current);
        }
        return false;
    }
}
