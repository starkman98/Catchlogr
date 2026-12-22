using System.Text.Json;

namespace Catchlogr.Contracts.CatchDTOs;

/// <summary>Reported timing for a detail without an exact instant. Bounds retain UTC ticks.</summary>
public sealed record CatchTiming(string Precision, DateTime? FromUtc = null, DateTime? ToUtc = null)
{
    /// <summary>Display the supplied precision in local time.</summary>
    public static string Label(DateTime? instant, CatchTiming? timing)
    {
        if (instant is DateTime time) return DateTime.SpecifyKind(time, DateTimeKind.Utc).ToLocalTime().ToString("G");
        if (timing is { FromUtc: DateTime start, ToUtc: DateTime end })
            return $"Approx. {start.ToLocalTime():g} – {end.ToLocalTime():g}";
        return "Time unknown";
    }

    /// <summary>Reduce a batch to the timing of a single fish.</summary>
    public static CatchTiming? From(QuickBatch? batch) =>
        batch is null ? null : new(batch.Precision, batch.FromUtc, batch.ToUtc);

    /// <summary>Exactly one timing representation is required.</summary>
    public static bool Valid(DateTime? instant, CatchTiming? timing) => timing switch
    {
        null => instant is { Kind: DateTimeKind.Utc } && instant != DateTime.MinValue,
        { Precision: QuickBatch.Unknown, FromUtc: null, ToUtc: null } => instant is null,
        { Precision: QuickBatch.Approximate, FromUtc.Kind: DateTimeKind.Utc, ToUtc.Kind: DateTimeKind.Utc }
            => instant is null && timing.FromUtc < timing.ToUtc,
        _ => false
    };

    /// <summary>Restore uncertain timing, leaving legacy exact rows unchanged.</summary>
    public static CatchTiming? Read(string? json) =>
        json is null ? null : JsonSerializer.Deserialize<CatchTiming>(json) ?? throw new InvalidDataException();

    /// <summary>Persist both interval endpoints without database timestamp rounding.</summary>
    public string Write() => JsonSerializer.Serialize(this);
}
