namespace Catchlogr.Contracts.CatchDTOs;

/// <summary>Versioned presence of a species on a trip. Removal retains the client-generated identity.</summary>
public sealed record TallyDto(Guid Id, Guid TripId, string? SpeciesId, Guid? CustomSpeciesId, long Revision, bool Removed,
    QuickTap[]? Taps = null, CountedDetail[]? Details = null);
