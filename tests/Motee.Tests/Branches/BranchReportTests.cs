using Motee.Domain.Branches;

namespace Motee.Tests.Branches;

// The rules a scheduled branch performance report is held to.
//
// C13. Three things are worth pinning here and the rest follows: when a schedule is next
// due, what a recipient has to have before anything can be sent to them, and which
// targets are figures the indicator can actually take.
//
// The dates are pinned against the frontend's own nextRun in
// components/hr/branches/performance/schedule-utils.ts, deliberately: when the panel says
// "next on Monday 21 December" and the run goes out on the 22nd, the panel is wrong and
// nobody can tell which half to trust.
public class BranchReportTests
{
    // 2026-12-29 is a Tuesday.
    private static readonly DateOnly Tuesday = new(2026, 12, 29);

    // ── when it next runs ───────────────────────────────────────────────────

    [Fact]
    public void AWeeklyReportLandsOnItsChosenWeekday() =>
        Assert.Equal(
            new DateOnly(2026, 12, 31),
            BranchReports.NextRun(
                BranchReportFrequency.Weekly, BranchReportWeekday.Thursday, Tuesday));

    // Strictly after today. A schedule that has just run must not be due again the same
    // day, or an hourly job sends it every hour until midnight.
    [Fact]
    public void AWeeklyReportDueTodayGoesToNextWeek() =>
        Assert.Equal(
            new DateOnly(2027, 1, 5),
            BranchReports.NextRun(
                BranchReportFrequency.Weekly, BranchReportWeekday.Tuesday, Tuesday));

    [Fact]
    public void AWeeklyReportRollsIntoTheNewYear() =>
        Assert.Equal(
            new DateOnly(2027, 1, 1),
            BranchReports.NextRun(
                BranchReportFrequency.Weekly, BranchReportWeekday.Friday, Tuesday));

    // Monthly and quarterly ignore the weekday: the screen says they run on the first of
    // the period, so a stored weekday is read for weekly alone.
    [Fact]
    public void AMonthlyReportLandsOnTheFirstOfNextMonth() =>
        Assert.Equal(
            new DateOnly(2027, 1, 1),
            BranchReports.NextRun(
                BranchReportFrequency.Monthly, BranchReportWeekday.Thursday, Tuesday));

    [Fact]
    public void AMonthlyReportFromMidMonthStillLandsOnTheFirst() =>
        Assert.Equal(
            new DateOnly(2026, 7, 1),
            BranchReports.NextRun(
                BranchReportFrequency.Monthly,
                BranchReportWeekday.Monday,
                new DateOnly(2026, 6, 16)));

    [Theory]
    // Q1 → 1 April, Q2 → 1 July, Q3 → 1 October, Q4 → 1 January next year.
    [InlineData("2026-01-15", "2026-04-01")]
    [InlineData("2026-03-31", "2026-04-01")]
    [InlineData("2026-04-01", "2026-07-01")]
    [InlineData("2026-08-20", "2026-10-01")]
    [InlineData("2026-12-29", "2027-01-01")]
    public void AQuarterlyReportLandsOnTheFirstOfTheNextQuarter(string from, string expected) =>
        Assert.Equal(
            DateOnly.Parse(expected, null),
            BranchReports.NextRun(
                BranchReportFrequency.Quarterly,
                BranchReportWeekday.Monday,
                DateOnly.Parse(from, null)));

    // ── what is due ─────────────────────────────────────────────────────────

    [Fact]
    public void AScheduleDueTodayIsDue() =>
        Assert.True(BranchReports.IsDue(Schedule(Tuesday), Tuesday));

    // Overdue, not skipped. A day the job did not run — a deploy, an outage — must not
    // swallow the report.
    [Fact]
    public void AnOverdueScheduleIsStillDue() =>
        Assert.True(BranchReports.IsDue(Schedule(Tuesday.AddDays(-9)), Tuesday));

    [Fact]
    public void AScheduleDueTomorrowIsNotDue() =>
        Assert.False(BranchReports.IsDue(Schedule(Tuesday.AddDays(1)), Tuesday));

    // Paused keeps its recipients and its indicators rather than being deleted and
    // rebuilt from memory in the new year.
    [Fact]
    public void APausedScheduleIsNeverDue()
    {
        BranchReportSchedule paused = Schedule(Tuesday);

        paused.IsActive = false;

        Assert.False(BranchReports.IsDue(paused, Tuesday));
    }

    // ── who can be sent to ──────────────────────────────────────────────────

    [Fact]
    public void AScheduleWithAnEmployeeRecipientIsAccepted() =>
        Assert.Equal(
            BranchReportRefusal.None,
            BranchReports.Check("Weekly branch summary", [BranchKpi.Attendance], [Employee()]));

    [Fact]
    public void AScheduleWithATypedAddressIsAccepted() =>
        Assert.Equal(
            BranchReportRefusal.None,
            BranchReports.Check(
                "Owner summary", [BranchKpi.Attendance], [Typed("owner@example.com")]));

    [Fact]
    public void ANamelessScheduleIsRefused() =>
        Assert.Equal(
            BranchReportRefusal.NameRequired,
            BranchReports.Check("   ", [BranchKpi.Attendance], [Employee()]));

    [Fact]
    public void AnOverlongNameIsRefused() =>
        Assert.Equal(
            BranchReportRefusal.NameTooLong,
            BranchReports.Check(
                new string('n', BranchReports.LongestName + 1),
                [BranchKpi.Attendance],
                [Employee()]));

    // A report with no indicators is an empty file with a subject line.
    [Fact]
    public void AScheduleWithNoIndicatorsIsRefused() =>
        Assert.Equal(
            BranchReportRefusal.NoKpis,
            BranchReports.Check("Weekly", [], [Employee()]));

    // Refused rather than saved dormant: a schedule with nobody on it looks live on the
    // screen and delivers to nobody, which is the one failure a user cannot see.
    [Fact]
    public void AScheduleWithNobodyOnItIsRefused() =>
        Assert.Equal(
            BranchReportRefusal.NoRecipients,
            BranchReports.Check("Weekly", [BranchKpi.Attendance], []));

    [Fact]
    public void MoreRecipientsThanTheCapIsRefused() =>
        Assert.Equal(
            BranchReportRefusal.TooManyRecipients,
            BranchReports.Check(
                "Weekly",
                [BranchKpi.Attendance],
                [.. Enumerable.Range(0, BranchReports.MostRecipients + 1)
                    .Select(i => Typed($"owner{i}@example.com"))]));

    // Neither an employee nor an address is a recipient nothing can be sent to. Caught
    // here rather than discovered by the job at seven on a Monday.
    [Fact]
    public void ARecipientWithNeitherAnAccountNorAnAddressIsRefused() =>
        Assert.Equal(
            BranchReportRefusal.RecipientNeedsAnAddress,
            BranchReports.Check(
                "Weekly",
                [BranchKpi.Attendance],
                [new BranchReportRecipient { Name = "A regional owner" }]));

    [Theory]
    [InlineData("not-an-address")]
    [InlineData("owner@host")]
    [InlineData("owner@.example.com")]
    [InlineData("owner@example.com.")]
    [InlineData("two words@example.com")]
    public void AnAddressNothingCouldBeDeliveredToIsRefused(string email) =>
        Assert.Equal(
            BranchReportRefusal.RecipientAddressInvalid,
            BranchReports.Check("Weekly", [BranchKpi.Attendance], [Typed(email)]));

    // An employee's address is read from their account when the report is sent, so a
    // recipient picked from the directory needs no address stored against them.
    [Fact]
    public void AnEmployeeRecipientNeedsNoStoredAddress() =>
        Assert.Equal(
            BranchReportRefusal.None,
            BranchReports.Check(
                "Weekly",
                [BranchKpi.Attendance],
                [new BranchReportRecipient { EmployeeId = Guid.NewGuid() }]));

    // ── targets ─────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(BranchKpi.Attendance, 95)]
    [InlineData(BranchKpi.TaskCompletion, 90)]
    [InlineData(BranchKpi.SicknessRate, 3)]
    [InlineData(BranchKpi.Staffing, 100)]
    public void APercentageTargetWithinAHundredIsSensible(BranchKpi kpi, int target) =>
        Assert.True(BranchReports.TargetIsSensible(kpi, target));

    // A percentage above a hundred cannot be met, so it is a target nobody can hit and a
    // branch permanently in the red.
    [Theory]
    [InlineData(BranchKpi.Attendance)]
    [InlineData(BranchKpi.Punctuality)]
    [InlineData(BranchKpi.Training)]
    [InlineData(BranchKpi.Compliance)]
    public void APercentageTargetOverAHundredIsRefused(BranchKpi kpi) =>
        Assert.False(BranchReports.TargetIsSensible(kpi, 101m));

    // Ratings are one to five, which is what the review module records.
    [Theory]
    [InlineData(1)]
    [InlineData(3.5)]
    [InlineData(5)]
    public void ARatingTargetInsideTheScaleIsSensible(decimal target) =>
        Assert.True(BranchReports.TargetIsSensible(BranchKpi.Rating, target));

    [Theory]
    [InlineData(0)]
    [InlineData(0.9)]
    [InlineData(5.1)]
    [InlineData(6)]
    public void ARatingTargetOutsideTheScaleIsRefused(decimal target) =>
        Assert.False(BranchReports.TargetIsSensible(BranchKpi.Rating, target));

    // Counts have no percentage ceiling: "no more than 2 overdue tasks" and "no more
    // than 150" are both things a company might mean.
    [Theory]
    [InlineData(BranchKpi.OverdueTasks, 2)]
    [InlineData(BranchKpi.OverdueTasks, 150)]
    [InlineData(BranchKpi.Issues, 0)]
    public void ACountTargetIsSensibleAtAnyReasonableSize(BranchKpi kpi, int target) =>
        Assert.True(BranchReports.TargetIsSensible(kpi, target));

    [Fact]
    public void ANegativeTargetIsRefused() =>
        Assert.False(BranchReports.TargetIsSensible(BranchKpi.OverdueTasks, -1m));

    [Fact]
    public void AnAbsurdTargetIsRefused() =>
        Assert.False(
            BranchReports.TargetIsSensible(
                BranchKpi.OverdueTasks, BranchReports.HighestTarget + 1m));

    // ── helpers ─────────────────────────────────────────────────────────────

    private static BranchReportSchedule Schedule(DateOnly nextRunOn) => new()
    {
        Name = "Weekly branch summary",
        Frequency = BranchReportFrequency.Weekly,
        NextRunOn = nextRunOn,
    };

    private static BranchReportRecipient Employee() =>
        new() { EmployeeId = Guid.NewGuid(), Name = "Ada Okafor" };

    private static BranchReportRecipient Typed(string email) =>
        new() { Name = "A regional owner", Email = email };
}
