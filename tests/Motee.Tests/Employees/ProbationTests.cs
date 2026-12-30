using Motee.Domain.Employees;

namespace Motee.Tests.Employees;

// When probation ends, and what may move it.
public class ProbationTests
{
    private static readonly DateOnly Started = new(2026, 1, 15);

    [Fact]
    public void TheBaselineIsTheStartDatePlusTheCompanysMonths()
    {
        Assert.Equal(new DateOnly(2026, 7, 15), Probation.BaselineEnd(Started, 6));
    }

    // An employment type the company runs no probation for has no probation to end.
    // Zero months is not "ends the day they start".
    [Fact]
    public void NoMonthsMeansNoEndDate()
    {
        Assert.Null(Probation.BaselineEnd(Started, 0));
    }

    [Fact]
    public void NoStartDateMeansNoEndDate()
    {
        Assert.Null(Probation.BaselineEnd(null, 6));
    }

    [Fact]
    public void AnExtensionWinsOverTheDerivedDate()
    {
        Assert.Equal(
            new DateOnly(2026, 10, 15),
            Probation.EndOf(Started, 6, new DateOnly(2026, 10, 15)));

        Assert.Equal(new DateOnly(2026, 7, 15), Probation.EndOf(Started, 6, null));
    }

    // An extension stands even where the company's own probation length is zero: HR can
    // put one person under review whose employment type runs none.
    [Fact]
    public void AnExtensionStandsWhereThereIsNoCompanyProbationAtAll()
    {
        Assert.Equal(
            new DateOnly(2026, 4, 1),
            Probation.EndOf(Started, 0, new DateOnly(2026, 4, 1)));
    }

    // Their last day of probation is a day they are on probation. A review held that
    // morning is held while it is still running, which is the whole point of holding it.
    [Theory]
    [InlineData("2026-07-14", true)]
    [InlineData("2026-07-15", true)]
    [InlineData("2026-07-16", false)]
    public void EndingTodayIsStillOnProbation(string today, bool expected)
    {
        Assert.Equal(
            expected,
            Probation.IsOn(new DateOnly(2026, 7, 15), DateOnly.Parse(today)));
    }

    [Fact]
    public void NoEndDateIsNotOnProbation()
    {
        Assert.False(Probation.IsOn(null, Started));
    }

    [Fact]
    public void AnExtensionNeedsAReason()
    {
        Assert.Equal(
            ProbationRefusal.ReasonRequired,
            Probation.Check(Started, new DateOnly(2026, 7, 15), new DateOnly(2026, 10, 15), null));

        Assert.Equal(
            ProbationRefusal.ReasonRequired,
            Probation.Check(Started, new DateOnly(2026, 7, 15), new DateOnly(2026, 10, 15), "  "));
    }

    [Fact]
    public void AProbationWithNoStartDateCannotBeExtended()
    {
        Assert.Equal(
            ProbationRefusal.NoStartDate,
            Probation.Check(null, null, new DateOnly(2026, 10, 15), "Still settling in"));
    }

    // Shortening a probation is confirming somebody early, which is a status change and
    // a different decision. The same date is not an extension either.
    [Theory]
    [InlineData("2026-05-01")]
    [InlineData("2026-07-15")]
    public void MovingTheDateBackOrNowhereIsNotAnExtension(string proposed)
    {
        Assert.Equal(
            ProbationRefusal.NotAnExtension,
            Probation.Check(
                Started,
                new DateOnly(2026, 7, 15),
                DateOnly.Parse(proposed),
                "Needs longer"));
    }

    // Where there is no current end, the date is judged against the start instead: a
    // probation has to end after it began.
    [Fact]
    public void WithNoCurrentEndTheDateIsJudgedAgainstTheStart()
    {
        Assert.Equal(
            ProbationRefusal.NotAnExtension,
            Probation.Check(Started, null, new DateOnly(2026, 1, 10), "Needs longer"));

        Assert.Equal(
            ProbationRefusal.None,
            Probation.Check(Started, null, new DateOnly(2026, 4, 1), "Needs longer"));
    }

    // Two years from their start date, the same ceiling the company-wide setting is held
    // to. A probation longer than that is not a probation.
    [Fact]
    public void PastTwoYearsFromTheStartDateIsRefused()
    {
        Assert.Equal(
            ProbationRefusal.None,
            Probation.Check(
                Started,
                new DateOnly(2027, 6, 1),
                Started.AddMonths(Probation.LongestMonths),
                "One last review"));

        Assert.Equal(
            ProbationRefusal.TooLong,
            Probation.Check(
                Started,
                new DateOnly(2027, 6, 1),
                Started.AddMonths(Probation.LongestMonths).AddDays(1),
                "One last review"));
    }

    [Fact]
    public void AGoodExtensionIsAccepted()
    {
        Assert.Equal(
            ProbationRefusal.None,
            Probation.Check(
                Started,
                new DateOnly(2026, 7, 15),
                new DateOnly(2026, 10, 15),
                "Objectives not yet met"));
    }
}
