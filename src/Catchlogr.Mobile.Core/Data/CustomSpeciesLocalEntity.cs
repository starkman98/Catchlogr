using SQLite;

namespace Catchlogr.Mobile.Core.Data;

internal sealed class CustomSpeciesLocalEntity
{
    /// <summary>Stable GUID used for offline selection and create replay.</summary>
    [PrimaryKey]
    public Guid Id { get; set; }

    /// <summary>Immutable name chosen by the active account.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Whether this creation still needs server confirmation.</summary>
    public bool IsDirty { get; set; }
}
