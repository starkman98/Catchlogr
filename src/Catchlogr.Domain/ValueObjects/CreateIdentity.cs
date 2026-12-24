namespace Catchlogr.Domain.ValueObjects;

/// <summary>A client create key scoped to the authenticated account.</summary>
public readonly record struct CreateIdentity(Guid UserId, Guid ClientCreateId);
