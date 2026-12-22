namespace Catchlogr.Application.Services;

/// <summary>An accepted taxon and its offline display names.</summary>
public sealed record CatalogueFish(string Id, string Name, string Scientific)
{
    /// <summary>Include the scientific name to distinguish ambiguous common names.</summary>
    public string Description => Name == Scientific ? Scientific : $"{Name} · {Scientific}";
}
