using System.Text.Json;

namespace Catchlogr.Application.Services;

/// <summary>Immutable offline catalogue shared by the picker and API validation.</summary>
public static class FishCatalogue
{
    private static readonly Dictionary<string, CatalogueFish> Species = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, string[]> Index = new(StringComparer.Ordinal);

    /// <summary>Source acknowledgement for offline display.</summary>
    public static string Credit { get; }

    static FishCatalogue()
    {
        using var stream = typeof(FishCatalogue).Assembly.GetManifestResourceStream("fish-se-v1.json")!;
        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;
        Credit = root.GetProperty("credit").GetString()!;
        foreach (var row in root.GetProperty("species").EnumerateObject())
            Species.Add(row.Name, ReadFish(row));
        foreach (var term in root.GetProperty("index").EnumerateObject())
            Index.Add(term.Name, term.Value.EnumerateArray().Select(id => id.GetString()!).ToArray());
    }

    private static CatalogueFish ReadFish(JsonProperty row)
    {
        var scientific = row.Value.GetProperty("scientific").GetString()!;
        var name = row.Value.GetProperty("sv").EnumerateArray()
            .Where(n => n.GetProperty("preferred").GetBoolean())
            .Select(n => n.GetProperty("name").GetString()).FirstOrDefault();
        return new(row.Name, name ?? scientific, scientific);
    }

    /// <summary>Browse all accepted identities without entering a search term.</summary>
    public static IEnumerable<CatalogueFish> All => Species.Values;

    /// <summary>Resolve only an accepted source identifier, never infer one from text.</summary>
    public static CatalogueFish? Find(string id) => Species.GetValueOrDefault(id);

    /// <summary>Rank exact terms ahead of prefixes and substrings, retaining all candidates.</summary>
    public static IReadOnlyList<CatalogueFish> Search(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return [];

        var term = query.Trim().Normalize().ToLowerInvariant();
        return Index.Where(pair => pair.Key.Contains(term, StringComparison.Ordinal))
            .OrderBy(pair => Rank(pair.Key, term))
            .ThenBy(pair => pair.Key, StringComparer.Ordinal)
            .SelectMany(pair => pair.Value)
            .Distinct(StringComparer.Ordinal)
            .Select(id => Species[id])
            .ToArray();
    }

    private static int Rank(string key, string term)
    {
        if (key == term)
            return 0;
        return key.StartsWith(term, StringComparison.Ordinal) ? 1 : 2;
    }
}
