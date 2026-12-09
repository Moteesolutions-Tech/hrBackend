using Motee.Application.Search;

namespace Motee.Tests.Unit;

// What the navbar search spans.
//
// The catalogue carries no permission gate, which is the opposite of ReportCatalogue
// and is deliberate — the first version gated each kind on its module and gave the
// wrong answer for nearly all of them. operations.documents is on the self-service
// floor, so a gate there admits everybody; announcements and knowledge are not, so the
// same gate would have hidden the company's own announcements from every employee
// without an access level.
//
// So these tests pin the shape of the catalogue and the request. Who may see what is
// pinned where it now lives: on each kind's narrowing, in SearchServiceTests.
//
// Written before the service.
public class SearchCatalogueTests
{
    [Fact]
    public void EveryKindIsNamedOnceAndCarriesAGroup()
    {
        Assert.NotEmpty(SearchCatalogue.All);

        Assert.Equal(
            SearchCatalogue.All.Count,
            SearchCatalogue.All
                .Select(kind => kind.Key)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count());

        Assert.All(SearchCatalogue.All, kind =>
        {
            Assert.False(string.IsNullOrWhiteSpace(kind.Key));
            Assert.False(string.IsNullOrWhiteSpace(kind.Group));
        });
    }

    // The ordinary case for a navbar box: somebody types a name without deciding first
    // what sort of thing it is.
    [Fact]
    public void AskingForNoKindsSearchesAllOfThem()
    {
        Assert.Equal(SearchCatalogue.All.Count, SearchCatalogue.Resolve(null).Count);
        Assert.Equal(SearchCatalogue.All.Count, SearchCatalogue.Resolve([]).Count);
    }

    [Fact]
    public void AskingForSomeKindsNarrowsToThem() =>
        Assert.Equal(
            ["employee"],
            SearchCatalogue.Resolve(["employee"]).Select(kind => kind.Key).ToArray());

    // Ignored rather than refused: a client asking for a kind we have not built yet
    // should get the kinds that do exist, not a 400 for the whole search.
    //
    // The example has had to move twice, as "knowledge" and then "project" became real.
    // "invoice" is the stand-in now — a word the catalogue has no entry for and no plan
    // to add, which is what this test needs rather than a kind that is merely next.
    [Fact]
    public void AnUnknownKindIsIgnoredRatherThanRefused() =>
        Assert.Equal(
            ["employee"],
            SearchCatalogue.Resolve(["employee", "invoice"])
                .Select(kind => kind.Key)
                .ToArray());

    [Fact]
    public void AskingOnlyForUnknownKindsSearchesNothing() =>
        Assert.Empty(SearchCatalogue.Resolve(["nonsense"]));

    [Fact]
    public void KindsAreFoundByKeyCaseInsensitively()
    {
        Assert.NotNull(SearchCatalogue.Find("EMPLOYEE"));
        Assert.Null(SearchCatalogue.Find("employees"));
    }

    // The limit is per kind, so a ceiling matters: without one this endpoint is a way
    // to page the whole company one letter at a time.
    [Fact]
    public void TheLimitHasACeilingAndADefault()
    {
        Assert.True(SearchRequest.MaxLimit > SearchRequest.DefaultLimit);
        Assert.True(SearchRequest.DefaultLimit > 0);
    }

    // Only the kinds with a narrowing rule behind them are declared. A kind listed here
    // with no rule would be a search that returns other people's records, which is the
    // one failure the catalogue exists to prevent — so the list is pinned, and adding to
    // it is a deliberate act rather than a convenience.
    //
    // Projects were off this list for a long time on the grounds that
    // ProjectService.ListAsync applies no reach, so there was nothing to narrow a
    // project search with. That read the register's design backwards: it does not narrow
    // because workspace.projects is a management view with no employee-side screen. So
    // the project kind carries a ScopeModule and narrows here instead — see the
    // catalogue, which records the whole argument.
    [Fact]
    public void OnlyTheKindsWithANarrowingRuleAreDeclared() =>
        Assert.Equal(
            ["announcement", "document", "employee", "knowledge", "project", "ticket"],
            SearchCatalogue.All.Select(kind => kind.Key).Order().ToArray());

    // Each declared kind has a reader behind it. The service throws for a kind it does
    // not handle, deliberately, so that declaring one without a reader fails loudly
    // rather than quietly returning nothing — and this asserts the enum and the
    // catalogue have not drifted apart, which is what that throw would catch at
    // runtime instead.
    [Fact]
    public void EveryDeclaredKindMapsToADistinctEnumMember() =>
        Assert.Equal(
            SearchCatalogue.All.Count,
            SearchCatalogue.All.Select(kind => kind.Kind).Distinct().Count());
}
