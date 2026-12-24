namespace Catchlogr.Mobile.Core.Data.Repositories;

/// <summary>Read-only projection for history totals.</summary>
internal sealed class TripTotal
{
    /// <summary>Local trip key.</summary>
    public int Id { get; set; }

    /// <summary>Catalogue identity when known.</summary>
    public string? SpeciesId { get; set; }

    /// <summary>Account species identity when known.</summary>
    public Guid? CustomSpeciesId { get; set; }

    /// <summary>Live catches.</summary>
    public long Total { get; set; }
}
