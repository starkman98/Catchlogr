namespace Catchlogr.Application.Exceptions;

/// <summary>A write conflicts with the current state of a related record.</summary>
public sealed class ResourceConflictException(string message) : Exception(message);
