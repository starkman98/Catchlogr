namespace Catchlogr.Contracts.CatchDTOs;

/// <summary>An immutable private choice with a client-generated identity.</summary>
public sealed record CustomSpeciesDto(Guid Id, string Name);
