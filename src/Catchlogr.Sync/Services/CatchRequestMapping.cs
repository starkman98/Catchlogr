using Catchlogr.Contracts.CatchDTOs;
using Catchlogr.Sync.Entities;

namespace Catchlogr.Sync.Services;

/// <summary>Maps the same catch fields for offline validation and upload.</summary>
public static class CatchRequestMapping
{
    /// <summary>Builds the initial create request before a private photo is attached.</summary>
    public static CreateCatchRequest ToCreateRequest(this CatchLocalEntity c) => new(
        c.Species,
        c.Length,
        c.Weight,
        null,
        c.Note,
        c.CaughtAt,
        c.Depth,
        c.Latitude,
        c.Longitude,
        MapToBaitDto(c),
        c.ClientCreateId,
        c.SpeciesId,
        c.OriginalSpecies,
        c.CustomSpeciesId, CatchTiming.Read(c.TimingJson));

    private static bool HasBait(CatchLocalEntity c)
    {
        var hasText = !string.IsNullOrWhiteSpace(c.BaitName) || !string.IsNullOrWhiteSpace(c.BaitType)
            || !string.IsNullOrWhiteSpace(c.BaitColor);
        var hasMeasurements = c.BaitWeightGrams.HasValue || c.BaitLengthMm.HasValue;
        return hasText || hasMeasurements;
    }

    internal static BaitDto? MapToBaitDto(CatchLocalEntity c)
    {
        if (!HasBait(c)) return null;

        BaitType? baitType = Enum.TryParse<BaitType>(c.BaitType, ignoreCase: true, out var parsed) ? parsed : null;
        return new BaitDto(
            c.BaitName ?? string.Empty,
            baitType,
            c.BaitColor,
            c.BaitWeightGrams,
            c.BaitLengthMm);
    }
}
