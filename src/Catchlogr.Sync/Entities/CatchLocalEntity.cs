using SQLite;
using Catchlogr.Contracts.CatchDTOs;

namespace Catchlogr.Sync.Entities;

/// <summary>
/// Represents an offline-first catch stored in the mobile SQLite database.
/// </summary>
public class CatchLocalEntity : ILocalSyncRow
{
    /// <summary>Local auto-increment primary key. Never sent to the server.</summary>
    [PrimaryKey, AutoIncrement]
    public int Id { get; set; }

    /// <summary>
    /// The server's GUID for this record.
    /// Null until the record has been synced at least once.
    /// Stored as a string because sqlite-net-pcl handles Guid as string internally.
    /// </summary>
    [Indexed]
    public string? ServerId { get; set; }

    /// <inheritdoc/>
    public long? LocalRevision { get; set; }

    /// <summary>Stable create key, independent of the local and server primary keys.</summary>
    [Indexed(Unique = true)]
    public Guid? ClientCreateId { get; set; }

    /// <summary>UTC timestamp of the last modification. Used as the sync cursor.</summary>
    public DateTime LastModifiedUtc { get; set; } = DateTime.UtcNow;

    /// <summary>True when this record has local changes that have not been uploaded yet.</summary>
    public bool IsDirty { get; set; } = true;

    /// <summary>True when this record has been soft-deleted locally.</summary>
    public bool IsDeleted { get; set; }

    /// <summary>Unique local identifier for the trip of the catch.</summary>
    [Indexed]
    public int FishingTripLocalId { get; set; }

    /// <summary>
    /// Unique server identifier for the trip of the catch.
    /// Null until the parent trip has been synced to the server.
    /// </summary>
    [Indexed]
    public string? FishingTripServerId { get; set; }

    /// <summary>The name of the species (Required).</summary>
    public string Species { get; set; } = string.Empty;

    /// <summary>Disambiguate private and unclassified names in trip details.</summary>
    [Ignore] public string Identification => CustomSpeciesId is Guid custom ? $"Private {custom:N}"
        : SpeciesId is null ? "Unidentified" : "Catalogue";

    /// <summary>Private identity independent of the shared catalogue.</summary>
    public Guid? CustomSpeciesId { get; set; }

    /// <summary>Accepted source LSID for a catalogue selection.</summary>
    public string? SpeciesId { get; set; }

    /// <summary>Verbatim text retained when identifying a legacy catch.</summary>
    public string? OriginalSpecies { get; set; }

    /// <summary>Length in centimeters of the catch.</summary>
    public int? Length { get; set; }

    /// <summary>Weight in grams of the catch.</summary>
    public int? Weight { get; set; }

    /// <summary>An URL to a photo of the catch.</summary>
    public string? PhotoUrl { get; set; }

    /// <summary>Private on-device path used for offline photo display and upload.</summary>
    public string? LocalPhotoPath { get; set; }

    /// <summary>True when <see cref="LocalPhotoPath"/> still needs to be uploaded.</summary>
    public bool IsPhotoUploadPending { get; set; }

    /// <summary>Explicit removal even if a pending upload has not returned its URL yet.</summary>
    public bool? IsPhotoRemovalPending { get; set; }

    /// <summary>Previous server photo URL that should be deleted after catch sync succeeds.</summary>
    public string? PhotoUrlPendingDeletion { get; set; }

    /// <summary>Best available source for displaying the photo on this device.</summary>
    [Ignore]
    public string? DisplayPhotoSource => LocalPhotoPath ?? PhotoUrl;

    /// <summary>True when a local or remote photo is available.</summary>
    [Ignore]
    public bool HasPhoto => !string.IsNullOrWhiteSpace(DisplayPhotoSource);

    /// <summary>Free-text note about the catch.</summary>
    public string? Note { get; set; }

    private DateTime? _caughtAt;

    /// <summary>SQLite stores UTC ticks without a DateTime kind.</summary>
    public DateTime? CaughtAt
    {
        get => _caughtAt;
        set => _caughtAt = value is DateTime time ? DateTime.SpecifyKind(time, DateTimeKind.Utc) : null;
    }

    /// <summary>Unknown timing or an approximate interval when CaughtAt is absent.</summary>
    public string? TimingJson { get; set; }

    /// <summary>Initial creation belongs exclusively to a tally PUT.</summary>
    public Guid? DetailOf { get; set; }

    /// <summary>Local timing without fabricating a moment for uncertain fish.</summary>
    [Ignore]
    public string TimingLabel => CatchTiming.Label(CaughtAt, CatchTiming.Read(TimingJson));

    /// <summary>The water depth at the catch position.</summary>
    public double? Depth { get; set; }

    /// <summary>GPS latitude of the fishing location.</summary>
    public double? Latitude { get; set; }

    /// <summary>GPS longitude of the fishing location.</summary>
    public double? Longitude { get; set; }

    /// <summary>The bait name of the catch.</summary>
    public string? BaitName { get; set; }

    /// <summary>The bait type of the catch.</summary>
    public string? BaitType { get; set; }

    /// <summary>The bait color of the catch.</summary>
    public string? BaitColor { get; set; }

    /// <summary>The bait weight of the catch.</summary>
    public int? BaitWeightGrams { get; set; }

    /// <summary>The bait length of the catch.</summary>
    public int? BaitLengthMm { get; set; }
}
