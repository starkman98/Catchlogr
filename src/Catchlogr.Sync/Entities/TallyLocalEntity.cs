using Catchlogr.Contracts.CatchDTOs;
using SQLite;

namespace Catchlogr.Sync.Entities;

/// <summary>One persistent membership per trip and identity, even when hidden.</summary>
public sealed class TallyLocalEntity : ILocalSyncRow
{
    /// <inheritdoc/>
    [PrimaryKey, AutoIncrement]
    public int Id { get; set; }

    /// <inheritdoc/>
    [Indexed(Unique = true)]
    public Guid? ClientCreateId { get; set; }

    /// <inheritdoc/>
    public string? ServerId { get; set; }

    /// <inheritdoc/>
    public long? LocalRevision { get; set; }

    /// <inheritdoc/>
    public DateTime LastModifiedUtc { get; set; }

    /// <inheritdoc/>
    public bool IsDirty { get; set; }

    /// <inheritdoc/>
    public bool IsDeleted { get; set; }

    /// <summary>Parent in this account database.</summary>
    [Indexed("UX_TallyCatalogue", 1, Unique = true), Indexed("UX_TallyPrivate", 1, Unique = true)]
    public int TripId { get; set; }

    /// <summary>Accepted catalogue identity.</summary>
    [Indexed("UX_TallyCatalogue", 2, Unique = true)]
    public string? SpeciesId { get; set; }

    /// <summary>Private identity instead of a catalogue identity.</summary>
    [Indexed("UX_TallyPrivate", 2, Unique = true)]
    public Guid? CustomSpeciesId { get; set; }

    /// <summary>The persisted GUID doubles as the remote primary key.</summary>
    public TallyDto ToRequest(Guid parent) =>
        new(ClientCreateId!.Value, parent, SpeciesId, CustomSpeciesId, LocalRevision!.Value, IsDeleted);
}
