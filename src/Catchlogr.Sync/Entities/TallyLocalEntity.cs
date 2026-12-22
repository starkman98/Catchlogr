using Catchlogr.Contracts.CatchDTOs;
using SQLite;
using System.Text.Json;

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

    /// <summary>Ordered quick operations, retained across removal and recreation.</summary>
    public string? TapHistory { get; set; }

    /// <summary>Length of the confirmed operation prefix. Older SQLite rows start with no known prefix.</summary>
    public int? ConfirmedTapCount { get; set; }

    /// <summary>Server revision of the confirmed prefix, including changes to membership alone.</summary>
    public long? ConfirmedRevision { get; set; }

    /// <summary>Local receipts for surplus minus commands that never changed the server state.</summary>
    public string? EmptyUndoIds { get; set; }

    /// <summary>Detail creates retained until the matching tally revision is acknowledged.</summary>
    public string? PendingDetails { get; set; }

    /// <summary>Read the local outbox without adding catch data to permanent tap history.</summary>
    public CountedDetail[] Drafts() => PendingDetails is null ? [] :
        JsonSerializer.Deserialize<CountedDetail[]>(PendingDetails) ?? throw new InvalidDataException();

    /// <summary>Compare round-tripped operations by value, including their order.</summary>
    public bool Matches(TallyDto remote)
    {
        var local = ToRequest(remote.TripId);
        return local with { Taps = remote.Taps } == remote && local.Taps.AsSpan().SequenceEqual(remote.Taps);
    }

    /// <summary>The persisted GUID doubles as the remote primary key.</summary>
    public TallyDto ToRequest(Guid parent) =>
        new(ClientCreateId!.Value, parent, SpeciesId, CustomSpeciesId, LocalRevision!.Value, IsDeleted, QuickTap.Read(TapHistory));
}
