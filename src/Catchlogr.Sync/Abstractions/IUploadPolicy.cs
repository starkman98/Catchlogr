using Catchlogr.Sync.Entities;

namespace Catchlogr.Sync.Abstractions;

/// <summary>Tracks rejected revisions separately from retryable upload failures.</summary>
public interface IUploadPolicy
{
    /// <summary>Whether a private creation is waiting for manual retry.</summary>
    bool IsRejected(Guid privateId);

    /// <summary>Remember a permanent private creation failure for this activation.</summary>
    void RecordFailure(Guid privateId, Exception error);

    /// <summary>Whether this exact edit is waiting for correction.</summary>
    bool IsRejected(ILocalSyncRow row);

    /// <summary>Records a failed attempt without discarding the local change.</summary>
    void RecordFailure(ILocalSyncRow row, Exception error);
}
