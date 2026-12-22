namespace Catchlogr.Sync.Entities;

/// <summary>Local parent and explicit catalogue or private identity.</summary>
public readonly record struct TallyKey(int TripId, string? SpeciesId, Guid? CustomSpeciesId);
