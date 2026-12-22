namespace Catchlogr.Application.Exceptions;

/// <summary>A create key has already been used with a different parent.</summary>
public sealed class CreateConflictException(string message) : Exception(message);
