namespace Catchlogr.Mobile.Core.Data;

/// <summary>A trip change conflicts with the current local history.</summary>
public sealed class TripValidationException(string message) : Exception(message);
