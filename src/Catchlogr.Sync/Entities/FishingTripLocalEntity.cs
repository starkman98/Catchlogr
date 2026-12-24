using SQLite;
using System.Text.RegularExpressions;

namespace Catchlogr.Sync.Entities;

public class FishingTripLocalEntity : ILocalSyncRow
{
    // -------------------------
    // Local database identity
    // -------------------------

    /// <summary>Local auto-increment primary key. Never sent to the server.</summary>
    [PrimaryKey, AutoIncrement]
    public int Id { get; set; }

    // -------------------------
    // Sync metadata columns
    // -------------------------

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

    // -------------------------
    // Fishing trip data
    // Mirrors Catchlogr.Domain.Entities.FishingTrip
    // -------------------------

    /// <summary>Display name of the trip.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Human-readable location name.</summary>
    public string? LocationName { get; set; }

    /// <summary>Water temperature at the time of the trip.</summary>
    public double? WaterTemp { get; set; }

    /// <summary>Free-text weather description.</summary>
    public string? WeatherDescription { get; set; }

    /// <summary>GPS latitude.</summary>
    public double? Latitude { get; set; }

    /// <summary>GPS longitude.</summary>
    public double? Longitude { get; set; }

    /// <summary>When the trip started (UTC).</summary>
    public DateTime StartTime { get; set; } = DateTime.UtcNow;

    /// <summary>True while active, false once ended, null for unresolved legacy trips.</summary>
    public bool? IsActive { get; set; }

    /// <summary>Current lifecycle and reminder values, independent of sync metadata.</summary>
    [Ignore] public TripTiming Timing => new(IsActive, EndTime, PlannedEndTime);

    /// <summary>Values read before editing. Downloads need not advance the local revision.</summary>
    [Ignore] public TripTiming? OriginalTiming { get; set; }

    /// <summary>True for rows that need a decision before starting another trip.</summary>
    [Ignore] public bool NeedsResolution => !EndTime.HasValue && IsActive != false;

    /// <summary>Remaining quick fish plus live detailed catches in trip history.</summary>
    [Ignore] public long CatchCount { get; set; }

    /// <summary>Identified live fish in this local history snapshot.</summary>
    [Ignore] public HashSet<TallyKey> CaughtSpecies { get; } = [];

    /// <summary>Trip state displayed in history and details.</summary>
    [Ignore] public string Status => EndTime.HasValue ? "Ended" : IsActive switch
    {
        true => "Active",
        false => "Ended · time unknown",
        null => "Needs review"
    };

    /// <summary>Local start shown in history.</summary>
    [Ignore] public DateTime LocalStart => StartTime.ToLocalTime();

    /// <summary>Actual end in UTC when known.</summary>
    public DateTime? EndTime { get; set; }

    /// <summary>Optional UTC reminder, independent of the actual end and active state.</summary>
    public DateTime? PlannedEndTime { get; set; }

    /// <summary>Free-text notes about the trip.</summary>
    public string? Note { get; set; }

    /// <summary>When this record was first created locally (UTC).</summary>
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;


    /// <summary>Air temperature in degrees Celsius.</summary>
    public double? AirTemperatureC { get; set; }

    /// <summary>WMO weather interpretation code.</summary>
    public int? WeatherCode { get; set; }

    /// <summary>Wind speed at 10 metres in metres per second.</summary>
    public double? WindSpeedMps { get; set; }

    /// <summary>Wind direction at 10 metres in degrees.</summary>
    public double? WindDirectionDegrees { get; set; }

    /// <summary>Mean sea-level pressure in hectopascals.</summary>
    public double? PressureHpa { get; set; }

    /// <summary>UTC timestamp represented by the weather sample.</summary>
    public DateTime? WeatherSampleTimeUtc { get; set; }

    /// <summary>Name of the weather-data provider.</summary>
    public string? WeatherProvider { get; set; }

    /// <summary>
    /// Server-calculated lunar phase at the trip start time.
    /// Null for trips created before moon-phase enrichment was introduced.
    /// </summary>
    public string? MoonPhase { get; set; }
}
