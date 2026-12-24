namespace Catchlogr.Sync.Entities;

/// <summary>Local identity and pending state shared by synchronized rows.</summary>
public interface ILocalSyncRow
{
    /// <summary>SQLite primary key.</summary>
    int Id { get; }
    /// <summary>Stable logical create identity.</summary>
    Guid? ClientCreateId { get; set; }
    /// <summary>API identity, once known.</summary>
    string? ServerId { get; set; }
    /// <summary>Incremented only by local writes, independent of server time.</summary>
    long? LocalRevision { get; set; }
    /// <summary>Modification timestamp in UTC.</summary>
    DateTime LastModifiedUtc { get; set; }
    /// <summary>Whether a local change is pending.</summary>
    bool IsDirty { get; set; }
    /// <summary>Whether a deletion is pending.</summary>
    bool IsDeleted { get; set; }
}
