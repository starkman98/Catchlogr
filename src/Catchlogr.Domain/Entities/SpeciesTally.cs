namespace Catchlogr.Domain.Entities;

/// <summary>Optional species membership independent of detailed fish and their photos.</summary>
public sealed record SpeciesTally(Guid Id, Guid TripId, string? SpeciesId, Guid? CustomSpeciesId, long Revision, bool Removed,
    string? TapHistory = null);
