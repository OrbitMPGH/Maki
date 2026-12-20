namespace Maki.Api.Tests;
public class CustomRailSortsTests {
    [Fact] public void Catalogue_sorts_are_exactly_the_BrowseSort_constants() { Assert.Equal([BrowseSort.Popular, BrowseSort.Rating, BrowseSort.Newest, BrowseSort.Oldest], CustomRailSorts.For(CustomRailSources.Catalogue)); }
}
