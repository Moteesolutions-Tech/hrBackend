using Motee.Domain.Reports;

namespace Motee.Tests.Reports;

// Which of a report's filters a delivered file can actually honour.
//
// Reported as B22. A delivered file is built from the saved report's plain Filters —
// equality, AND, one per column — and the runner never read Definition, where everything
// else lives: greater-than, contains, not-equal, match-any. So a report of people paid
// over 5,000,000 was delivered as a file of everybody. Each recipient still saw only what
// their own permissions allowed, which is not the point: it was the wrong report.
//
// The rule is about which rows are in the file and nothing else. Grouping, sort order,
// renamed columns and calculated fields are also absent from a delivered file, and that
// is a plain table rather than a wrong one — it is already said on the screen and does
// not refuse anything.
public class ReportFilterDeliveryTests
{
    [Fact]
    public void PlainEqualityFiltersAreDeliverable() =>
        Assert.Empty(ReportFilters.CannotBeDelivered(
            [Eq("department"), Eq("status")],
            ReportFilterMatch.All));

    [Fact]
    public void NoFiltersAtAllIsDeliverable() =>
        Assert.Empty(ReportFilters.CannotBeDelivered([], ReportFilterMatch.All));

    // The example from the report. A dictionary of column-to-value cannot say "over".
    [Theory]
    [InlineData(ReportFilterOperator.Gt)]
    [InlineData(ReportFilterOperator.Gte)]
    [InlineData(ReportFilterOperator.Lt)]
    [InlineData(ReportFilterOperator.Lte)]
    [InlineData(ReportFilterOperator.Neq)]
    [InlineData(ReportFilterOperator.Contains)]
    public void AnyOperatorOtherThanEqualityCannotBeDelivered(ReportFilterOperator op) =>
        Assert.Equal(
            ["salary"],
            ReportFilters.CannotBeDelivered(
                [new ReportFilterClause { Field = "salary", Operator = op }],
                ReportFilterMatch.All));

    // These two carry no value, so the blank-filter rule must not excuse them.
    [Theory]
    [InlineData(ReportFilterOperator.Empty)]
    [InlineData(ReportFilterOperator.NotEmpty)]
    public void AskingWhetherAColumnIsEmptyCannotBeDelivered(ReportFilterOperator op) =>
        Assert.Equal(
            ["manager"],
            ReportFilters.CannotBeDelivered(
                [new ReportFilterClause
                {
                    Field = "manager",
                    Operator = op,
                    HasValue = false,
                }],
                ReportFilterMatch.All));

    // An operator added to the Studio after this was written. It has to count as lost
    // rather than be ignored, or the next control they ship delivers wrong files quietly.
    [Fact]
    public void AnOperatorThisBackendDoesNotKnowCannotBeDelivered() =>
        Assert.Equal(
            ["startDate"],
            ReportFilters.CannotBeDelivered(
                [new ReportFilterClause
                {
                    Field = "startDate",
                    Operator = ReportFilterOperator.Unknown,
                }],
                ReportFilterMatch.All));

    // Saving half of an OR would narrow a report meant to widen: "Lagos or Abuja"
    // delivered as "Lagos".
    [Fact]
    public void MatchAnyOverSeveralFiltersCannotBeDelivered() =>
        Assert.Equal(
            ["branch", "department"],
            ReportFilters.CannotBeDelivered(
                [Eq("branch"), Eq("department")],
                ReportFilterMatch.Any));

    // One filter is one filter however it is combined. Refusing this would refuse a
    // perfectly ordinary report because a dropdown says "any".
    [Fact]
    public void MatchAnyOverOneFilterIsDeliverable() =>
        Assert.Empty(ReportFilters.CannotBeDelivered([Eq("branch")], ReportFilterMatch.Any));

    // The second would overwrite the first in a dictionary, so the file would honour one
    // of the two and nothing would say which.
    [Fact]
    public void TwoFiltersOnOneColumnCannotBeDelivered() =>
        Assert.Equal(
            ["status"],
            ReportFilters.CannotBeDelivered(
                [Eq("status"), Eq("status")],
                ReportFilterMatch.All));

    // A filter row somebody added and left blank does nothing on the screen, so it must
    // not refuse a schedule either.
    [Fact]
    public void AFilterWithNothingTypedInItIsIgnored() =>
        Assert.Empty(ReportFilters.CannotBeDelivered(
            [
                Eq("department"),
                new ReportFilterClause
                {
                    Field = "salary",
                    Operator = ReportFilterOperator.Gt,
                    HasValue = false,
                },
            ],
            ReportFilterMatch.All));

    // Named, so the refusal can tell somebody which column to change.
    [Fact]
    public void TheColumnsThatCannotTravelAreNamed() =>
        Assert.Equal(
            ["salary", "tenureYears"],
            ReportFilters.CannotBeDelivered(
                [
                    Eq("department"),
                    new ReportFilterClause
                    {
                        Field = "salary",
                        Operator = ReportFilterOperator.Gt,
                    },
                    new ReportFilterClause
                    {
                        Field = "tenureYears",
                        Operator = ReportFilterOperator.Gte,
                    },
                ],
                ReportFilterMatch.All));

    private static ReportFilterClause Eq(string field) =>
        new() { Field = field, Operator = ReportFilterOperator.Eq };
}
