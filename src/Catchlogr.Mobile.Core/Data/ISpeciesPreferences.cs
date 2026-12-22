namespace Catchlogr.Mobile.Core.Data;

/// <summary>Offline picker history for a captured account activation.</summary>
public interface ISpeciesPreferences
{
    /// <summary>Read local favourites and recent selections.</summary>
    Task<List<SpeciesPreference>> ReadAsync(object scope, CancellationToken ct);

    /// <summary>Set favourite status or, when null, record an explicit selection.</summary>
    Task<SpeciesPreference> UpdateAsync(object scope, string key, bool? favourite, CancellationToken ct);
}
