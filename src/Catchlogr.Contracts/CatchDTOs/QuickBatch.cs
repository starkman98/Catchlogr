namespace Catchlogr.Contracts.CatchDTOs;

/// <summary>One addition with an explicit timing choice and no exact catch instant.</summary>
public sealed record QuickBatch(int Quantity, string Precision, DateTime? FromUtc = null, DateTime? ToUtc = null)
{
    /// <summary>No timing was reported.</summary>
    public const string Unknown = "Unknown";

    /// <summary>The angler supplied both ends of a rough interval.</summary>
    public const string Approximate = "Approximate";
}
