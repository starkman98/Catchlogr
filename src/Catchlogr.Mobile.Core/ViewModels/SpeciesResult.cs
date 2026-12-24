using Catchlogr.Application.Services;
using Catchlogr.Mobile.Core.Data;

namespace Catchlogr.Mobile.Core.ViewModels;

/// <summary>A selectable identity with its local ranking and favourite action.</summary>
public sealed class SpeciesResult
{
    internal SpeciesResult(CatalogueFish? fish, PrivateChoice? choice, Dictionary<string, SpeciesPreference> history)
    {
        Fish = fish;
        Private = choice;
        Key = fish?.Id ?? $"private:{choice!.Entry.Id:N}";
        var state = history.GetValueOrDefault(Key);
        Favourite = state?.Favourite == true;
        LastUse = state?.LastUse ?? 0;
    }

    /// <summary>Accepted catalogue identity, if present.</summary>
    public CatalogueFish? Fish { get; }

    /// <summary>Account-owned identity, if present.</summary>
    public PrivateChoice? Private { get; }

    /// <summary>Stable persistence key.</summary>
    public string Key { get; }

    /// <summary>Disambiguated label for selection.</summary>
    public string Description => Fish?.Description ?? Private!.Description;

    /// <summary>Whether this choice is pinned.</summary>
    public bool Favourite { get; }

    /// <summary>Action shown beside this choice.</summary>
    public string FavouriteAction => Favourite ? "Unfavourite" : "Favourite";

    internal long LastUse { get; }

    internal static SpeciesResult[] Rank(string query, List<PrivateChoice> choices,
        Dictionary<string, SpeciesPreference> history)
    {
        var term = query.Trim().Normalize();
        var catalogue = term.Length == 0 ? FishCatalogue.All : FishCatalogue.Search(term);
        var personal = choices.Where(c => c.Entry.Name.Normalize().Contains(term, StringComparison.OrdinalIgnoreCase))
            .Select(c => new SpeciesResult(null, c, history))
            .OrderBy(c => c.Description, StringComparer.OrdinalIgnoreCase);
        var rows = personal.Concat(catalogue.Select(f => new SpeciesResult(f, null, history)));
        if (term.Length == 0)
            rows = rows.OrderBy(r => r.Description, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Key, StringComparer.Ordinal);

        // Stable ordering retains the catalogue's exact, prefix and substring order within each tier.
        return rows.OrderByDescending(r => r.Favourite).ThenByDescending(r => r.LastUse).ToArray();
    }
}
