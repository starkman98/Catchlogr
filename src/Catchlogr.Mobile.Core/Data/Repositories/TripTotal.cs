namespace Catchlogr.Mobile.Core.Data.Repositories;

/// <summary>Read-only projection for history totals.</summary>
internal sealed class TripTotal
{
    /// <summary>Local trip key.</summary>
    public int Id { get; set; }

    /// <summary>Live catches.</summary>
    public long Total { get; set; }
}
