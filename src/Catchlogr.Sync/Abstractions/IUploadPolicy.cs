using Catchlogr.Sync.Entities;

namespace Catchlogr.Sync.Abstractions;

/// <summary>Tracks rejected revisions separately from retryable upload failures.</summary>
public interface IUploadPolicy
{
    /// <summary>Whether this exact edit is waiting for correction.</summary>
    bool IsRejected(ILocalSyncRow row);

    /// <summary>Records a failed attempt without discarding the local change.</summary>
    void RecordFailure(ILocalSyncRow row, Exception error);
}
