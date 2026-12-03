using Motee.Application.Common;

namespace Motee.Tests.Unit;

// The page-size ceiling, and the thing that was wrong with it.
//
// PageSize clamped silently: ask for 500 and you got 200, with a successful response and
// no indication that 300 rows were missing. The reports screen asks for 500. So every
// report over 200 rows was quietly truncated and looked complete — the response carried
// TotalItems, but nothing read it, and a truncated page that answers 200 OK is worse than
// one that refuses, because the refusal is visible and the truncation is not.
//
// The clamp stays, as a floor under internal callers that set PageSize from code. What is
// added is a record of what was actually asked for, so the wire boundary can refuse a
// request it cannot honour instead of answering a different one.
public class PagedQueryTests
{
    [Fact]
    public void APageSizeWithinTheCapIsKept()
    {
        PagedQuery query = new() { PageSize = 50 };

        Assert.Equal(50, query.PageSize);
        Assert.Equal(50, query.RequestedPageSize);
        Assert.False(query.ExceedsPageSizeCap);
    }

    // The cap itself is allowed. An off-by-one here would refuse the largest page the
    // API actually offers, which is the one a client settles on after being refused once.
    [Fact]
    public void TheCapItselfIsNotTooLarge()
    {
        PagedQuery query = new() { PageSize = PagedQuery.MaxPageSize };

        Assert.Equal(PagedQuery.MaxPageSize, query.PageSize);
        Assert.False(query.ExceedsPageSizeCap);
    }

    [Fact]
    public void APageSizeAboveTheCapIsFlagged()
    {
        PagedQuery query = new() { PageSize = PagedQuery.MaxPageSize + 1 };

        Assert.True(query.ExceedsPageSizeCap);
    }

    // What the caller asked for survives the clamp, so a refusal can name it. "pageSize
    // cannot be more than 200" is a worse message than "you asked for 500".
    [Fact]
    public void TheSizeThatWasAskedForSurvivesTheClamp()
    {
        PagedQuery query = new() { PageSize = 500 };

        Assert.Equal(500, query.RequestedPageSize);
        Assert.Equal(PagedQuery.MaxPageSize, query.PageSize);
    }

    // The clamp is still there. Internal callers set PageSize from code — DashboardService
    // and LeaveYearEndService both page with MaxPageSize deliberately — and they never go
    // through the wire check, so the ceiling has to hold without it.
    [Fact]
    public void APageSizeAboveTheCapIsStillClamped() =>
        Assert.Equal(PagedQuery.MaxPageSize, new PagedQuery { PageSize = 10_000 }.PageSize);

    [Fact]
    public void AnUnsetPageSizeIsTheDefaultAndNoExcess()
    {
        PagedQuery query = new();

        Assert.Equal(PagedQuery.DefaultPageSize, query.PageSize);
        Assert.Equal(PagedQuery.DefaultPageSize, query.RequestedPageSize);
        Assert.False(query.ExceedsPageSizeCap);
    }

    // Zero and negative fall back rather than being refused. A client sending pageSize=0
    // has sent nothing meaningful, not something too large, and the fallback is the
    // behaviour every endpoint has had since it shipped.
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void AZeroOrNegativePageSizeFallsBackRatherThanBeingRefused(int asked)
    {
        PagedQuery query = new() { PageSize = asked };

        Assert.Equal(PagedQuery.DefaultPageSize, query.PageSize);
        Assert.False(query.ExceedsPageSizeCap);
    }

    // The flag travels with the record through inheritance, because every wire-facing
    // paged request is a derived record rather than a PagedQuery itself — which is what
    // the filter on the controllers actually sees.
    [Fact]
    public void ADerivedQueryCarriesTheSameAnswer()
    {
        PagedQuery query = new Derived { Name = "Ada", PageSize = 500 };

        Assert.True(query.ExceedsPageSizeCap);
        Assert.Equal(500, query.RequestedPageSize);
    }

    // And through a with-expression, which is how a service narrows a query it was
    // handed. Losing the requested size here would be harmless; losing the clamp would
    // not, so both are pinned.
    [Fact]
    public void AWithExpressionKeepsBothAnswers()
    {
        PagedQuery query = new PagedQuery { PageSize = 500 } with { Page = 3 };

        Assert.Equal(500, query.RequestedPageSize);
        Assert.Equal(PagedQuery.MaxPageSize, query.PageSize);
        Assert.Equal(3, query.Page);
    }

    private sealed record Derived : PagedQuery
    {
        public required string Name { get; init; }
    }
}
