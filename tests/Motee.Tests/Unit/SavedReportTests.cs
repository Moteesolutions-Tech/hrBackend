using Motee.Domain.Reports;

namespace Motee.Tests.Unit;

// Who may see and change a saved report definition.
//
// Two rules, and the second is the one that surprises people. A private draft is its
// author's alone. A shared one is the company's — anybody may change or remove it, on
// purpose: a company report only its author can fix is a report that rots the day they
// leave, and the alternative is an HR team asking somebody who left to rename a column.
//
// Nothing here is about the data behind the report. Reading the rows goes through the
// report service, which checks the dataset against the caller's own permissions and
// narrows every row — so sharing a definition never shares the figures.
//
// Written before the service.
public class SavedReportDefinitionTests
{
    private static readonly Guid Author = Guid.Parse("00000000-0000-0000-0000-00000000a001");
    private static readonly Guid Somebody = Guid.Parse("00000000-0000-0000-0000-00000000b002");

    private static SavedReport Report(bool shared, Guid? author) => new()
    {
        Id = Guid.NewGuid(),
        Name = "Headcount",
        Dataset = "employees",
        IsShared = shared,
        CreatedByUserId = author,
    };

    // ── reading ─────────────────────────────────────────────────────────────

    [Fact]
    public void ASharedReportIsReadableByAnybody()
    {
        SavedReport report = Report(shared: true, author: Author);

        Assert.True(SavedReports.CanRead(report, Author));
        Assert.True(SavedReports.CanRead(report, Somebody));

        // Including a caller with no user id behind them, such as a background job.
        Assert.True(SavedReports.CanRead(report, null));
    }

    [Fact]
    public void APrivateDraftIsReadableByItsAuthorAlone()
    {
        SavedReport report = Report(shared: false, author: Author);

        Assert.True(SavedReports.CanRead(report, Author));
        Assert.False(SavedReports.CanRead(report, Somebody));
    }

    // A private draft with no author is nobody's, so it is nobody's to read. That only
    // arises from a row written without a signed-in user, and treating it as everyone's
    // would publish a draft by accident.
    [Fact]
    public void APrivateDraftWithNoAuthorIsNobodysToRead()
    {
        SavedReport report = Report(shared: false, author: null);

        Assert.False(SavedReports.CanRead(report, Author));
        Assert.False(SavedReports.CanRead(report, null));
    }

    // ── writing ─────────────────────────────────────────────────────────────

    // Deliberately the same rule as reading. A shared report is the company's, so
    // anybody may fix it; a private draft is its author's.
    [Fact]
    public void WritingFollowsTheSameRuleAsReading()
    {
        SavedReport shared = Report(shared: true, author: Author);

        Assert.True(SavedReports.CanWrite(shared, Somebody));

        SavedReport draft = Report(shared: false, author: Author);

        Assert.True(SavedReports.CanWrite(draft, Author));
        Assert.False(SavedReports.CanWrite(draft, Somebody));
    }

    // ── naming ──────────────────────────────────────────────────────────────

    [Fact]
    public void ADefinitionNeedsAName()
    {
        Assert.Equal(SavedReportRefusal.NameRequired, SavedReports.Refusal(null));
        Assert.Equal(SavedReportRefusal.NameRequired, SavedReports.Refusal("   "));
        Assert.Equal(SavedReportRefusal.None, SavedReports.Refusal("Headcount"));
    }
}
