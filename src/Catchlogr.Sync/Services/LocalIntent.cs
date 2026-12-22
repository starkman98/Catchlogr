using Catchlogr.Sync.Entities;

namespace Catchlogr.Sync.Services;

/// <summary>Protects pending device writes independently of server clock skew.</summary>
internal static class LocalIntent
{
    internal static bool KeepOnCreate(ILocalSyncRow row, Guid? key, DateTime serverTime)
    {
        // A replay can return the first POST, even when the retry sent a later edit.
        if (row.IsDeleted || row.LocalRevision > 1)
            return true;
        return key.HasValue && row.LastModifiedUtc > serverTime;
    }

    internal static bool KeepOnDownload(ILocalSyncRow row, DateTime serverTime)
        => row.IsDirty && (row.LocalRevision.HasValue || row.IsDeleted || row.LastModifiedUtc > serverTime);
}
