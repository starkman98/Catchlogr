using Catchlogr.Application.Services;
using FluentAssertions;

namespace Catchlogr.Tests.Services;

/// <summary>Verified names and collisions in the embedded offline input.</summary>
public sealed class FishCatalogueTests
{
    /// <summary>Aliases resolve to accepted identities across languages and spelling forms.</summary>
    [Theory]
    [InlineData("  GÖS ", "206199")]
    [InlineData("Go\u0308s", "206199")]
    [InlineData("Perca lucioperca", "206199")]
    [InlineData("zander", "206199")]
    [InlineData("Atlantic mack", "206243")]
    [InlineData("strömming", "206089")]
    [InlineData("havsöring", "100127")]
    [InlineData("Misgurnus nikolskyi", "6330588")]
    public void Search_RanksVerifiedSpeciesFirst(string query, string id)
    {
        var results = FishCatalogue.Search(query);
        results.First().Id.Should().Be("urn:lsid:dyntaxa.se:Taxon:" + id);
        results.Should().OnlyHaveUniqueItems(f => f.Id);
    }

    /// <summary>Ambiguous terms present both scientific names without assigning either.</summary>
    [Fact]
    public void Search_KeepsBothExactMatches()
    {
        FishCatalogue.Search("löja").Take(2).Select(f => f.Scientific)
            .Should().BeEquivalentTo("Alburnus alburnus", "Coregonus albula");
        FishCatalogue.Search("Sebastes marinus").Should().BeEmpty();
        FishCatalogue.Search(" ").Should().BeEmpty();
        FishCatalogue.Credit.Should().Contain("10.15468/j43wfc");
    }
}
