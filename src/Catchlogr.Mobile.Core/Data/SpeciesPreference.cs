using SQLite;

namespace Catchlogr.Mobile.Core.Data;

/// <summary>Device-only picker state keyed by catalogue LSID or private GUID.</summary>
public sealed class SpeciesPreference
{
    /// <summary>Namespaced stable identity independent of the display label.</summary>
    [PrimaryKey]
    public string Key { get; set; } = string.Empty;

    /// <summary>Whether to pin the identity above ordinary recents.</summary>
    public bool Favourite { get; set; }

    /// <summary>Account-local selection sequence, zero if never selected.</summary>
    public long LastUse { get; set; }
}
