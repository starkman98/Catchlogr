namespace Catchlogr.Domain.Entities;

/// <summary>An account-owned name, independent of any taxon.</summary>
public sealed record CustomSpecies(Guid Id, Guid UserId, string Name);
