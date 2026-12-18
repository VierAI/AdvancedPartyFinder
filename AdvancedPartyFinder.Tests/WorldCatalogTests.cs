using AdvancedPartyFinder.Core.Parsing;

namespace AdvancedPartyFinder.Tests;

public sealed class WorldCatalogTests
{
    [Theory]
    [InlineData("Gol", "Golem")]
    [InlineData("Fam", "Famfrit")]
    [InlineData("Lev", "Leviathan")]
    [InlineData("Mat", "Mateus")]
    [InlineData("Cac", "Cactuar")]
    [InlineData("Cer", "Cerberus")]
    [InlineData("Rag", "Ragnarok")]
    [InlineData("Gilg", "Gilgamesh")]
    [InlineData("Bism", "Bismarck")]
    [InlineData("Tonb", "Tonberry")]
    public void ResolvesShortestUnambiguousPrefixes(string token, string expectedWorld)
    {
        TestAssert.True(WorldCatalog.TryResolveToken(token, out var info), $"Expected '{token}' to resolve.");
        TestAssert.NotNull(info);
        TestAssert.Equal(expectedWorld, info!.Name);
    }

    [Theory]
    [InlineData("gil")]
    [InlineData("raid")]
    [InlineData("bis")]
    [InlineData("gob")]
    [InlineData("top")]
    [InlineData("shi")]
    public void RejectsAmbiguousStopwordPrefixes(string token)
    {
        TestAssert.False(WorldCatalog.TryResolveToken(token, out _), $"Expected stopword '{token}' NOT to resolve as a world.");
    }

    [Fact]
    public void DisambiguatesCollidingPrefixByPreferredRegion()
    {
        TestAssert.True(WorldCatalog.TryResolveToken("ult", out var naWorld, preferredRegion: "NA"));
        TestAssert.Equal("Ultros", naWorld!.Name);

        TestAssert.True(WorldCatalog.TryResolveToken("ult", out var jpWorld, preferredRegion: "JP"));
        TestAssert.Equal("Ultima", jpWorld!.Name);
    }

    [Theory]
    [InlineData("OCE", "OCE", true)]
    [InlineData("OCE", "NA", false)]
    [InlineData("OCE", "EU", false)]
    [InlineData("OCE", "JP", false)]
    [InlineData("NA", "NA", true)]
    [InlineData("NA", "EU", true)]
    [InlineData("NA", "OCE", true)]
    [InlineData("NA", "JP", false)]
    [InlineData("EU", "EU", true)]
    [InlineData("EU", "NA", true)]
    [InlineData("EU", "OCE", true)]
    [InlineData("EU", "JP", false)]
    [InlineData("JP", "JP", true)]
    [InlineData("JP", "OCE", true)]
    [InlineData("JP", "NA", false)]
    [InlineData("JP", "EU", false)]
    public void EnforcesCrossRegionTravelReachability(string homeRegion, string targetRegion, bool expectedReachable)
    {
        TestAssert.Equal(expectedReachable, WorldCatalog.CanTravelBetweenRegions(homeRegion, targetRegion));
    }
}
