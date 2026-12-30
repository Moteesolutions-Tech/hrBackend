using Motee.Domain.Reports;

namespace Motee.Tests.Reports;

// C8 — when a scheduled report goes out, without a database.
//
// Every date here is pinned against nextRunOf in src/lib/reports/studio.ts, which the
// Studio uses to show "Next delivery 2026-07-06" before anything is saved. If the two ever
// disagree the user is told one date and gets another, and nobody would find out why —
// so these are as much a contract with the frontend as a test of the rule.
public class ReportDeliveryTests
{
    // A Wednesday, chosen because it is in the middle of a week, a month and a quarter, so
    // every rounding rule below has somewhere to round to.
    private static readonly DateOnly Wednesday = new(2026, 7, 1);

    private static ReportDelivery Delivery(DateOnly nextRun, bool paused = false) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = Guid.NewGuid(),
        SavedReportId = Guid.NewGuid(),
        Frequency = DeliveryFrequency.Daily,
        NextRunOn = nextRun,
        IsPaused = paused,
    };

    // ── daily ────────────────────────────────────────────────────────────────

    [Fact]
    public void DailyIsTomorrow() =>
        Assert.Equal(
            new DateOnly(2026, 7, 2),
            ReportDeliveries.NextRun(DeliveryFrequency.Daily, Wednesday));

    // ── weekly ───────────────────────────────────────────────────────────────

    // Monday-anchored, like every other week in the system — see TenantClock.WeekStart.
    [Theory]
    [InlineData("2026-06-29", "2026-07-06")] // Monday → the Monday after, not today
    [InlineData("2026-06-30", "2026-07-06")] // Tuesday
    [InlineData("2026-07-01", "2026-07-06")] // Wednesday
    [InlineData("2026-07-04", "2026-07-06")] // Saturday
    [InlineData("2026-07-05", "2026-07-06")] // Sunday → tomorrow
    public void WeeklyIsTheComingMonday(string from, string expected) =>
        Assert.Equal(
            DateOnly.Parse(expected, System.Globalization.CultureInfo.InvariantCulture),
            ReportDeliveries.NextRun(
                DeliveryFrequency.Weekly,
                DateOnly.Parse(from, System.Globalization.CultureInfo.InvariantCulture)));

    // The case the modulo gets wrong if written the obvious way: a weekly report saved on
    // a Monday must go out next Monday, not within the hour of being saved.
    [Fact]
    public void AWeeklyReportSavedOnAMondayDoesNotGoOutThatSameDay()
    {
        DateOnly monday = new(2026, 6, 29);

        Assert.Equal(DayOfWeek.Monday, monday.DayOfWeek);
        Assert.NotEqual(monday, ReportDeliveries.NextRun(DeliveryFrequency.Weekly, monday));
    }

    // ── monthly ──────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("2026-07-01", "2026-08-01")] // the first → the next first
    [InlineData("2026-07-15", "2026-08-01")]
    [InlineData("2026-07-31", "2026-08-01")]
    [InlineData("2026-12-15", "2027-01-01")] // over the year
    public void MonthlyIsTheFirstOfNextMonth(string from, string expected) =>
        Assert.Equal(
            DateOnly.Parse(expected, System.Globalization.CultureInfo.InvariantCulture),
            ReportDeliveries.NextRun(
                DeliveryFrequency.Monthly,
                DateOnly.Parse(from, System.Globalization.CultureInfo.InvariantCulture)));

    // January in a leap year, because "first of next month" computed by adding days
    // rather than months is how February breaks.
    [Fact]
    public void MonthlyCrossesFebruaryInALeapYear() =>
        Assert.Equal(
            new DateOnly(2028, 2, 1),
            ReportDeliveries.NextRun(DeliveryFrequency.Monthly, new DateOnly(2028, 1, 31)));

    // ── quarterly ────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("2026-01-15", "2026-04-01")]
    [InlineData("2026-03-31", "2026-04-01")]
    [InlineData("2026-04-01", "2026-07-01")]
    [InlineData("2026-07-01", "2026-10-01")]
    [InlineData("2026-11-20", "2027-01-01")] // the last quarter rolls the year
    public void QuarterlyIsTheFirstOfNextQuarter(string from, string expected) =>
        Assert.Equal(
            DateOnly.Parse(expected, System.Globalization.CultureInfo.InvariantCulture),
            ReportDeliveries.NextRun(
                DeliveryFrequency.Quarterly,
                DateOnly.Parse(from, System.Globalization.CultureInfo.InvariantCulture)));

    // Every month of a year lands in the right quarter. The arithmetic is the sort that
    // works for the month you tested and is off by one for the month you did not.
    [Theory]
    [InlineData(1, "2026-04-01")]
    [InlineData(2, "2026-04-01")]
    [InlineData(3, "2026-04-01")]
    [InlineData(4, "2026-07-01")]
    [InlineData(5, "2026-07-01")]
    [InlineData(6, "2026-07-01")]
    [InlineData(7, "2026-10-01")]
    [InlineData(8, "2026-10-01")]
    [InlineData(9, "2026-10-01")]
    [InlineData(10, "2027-01-01")]
    [InlineData(11, "2027-01-01")]
    [InlineData(12, "2027-01-01")]
    public void EveryMonthFallsInTheRightQuarter(int month, string expected) =>
        Assert.Equal(
            DateOnly.Parse(expected, System.Globalization.CultureInfo.InvariantCulture),
            ReportDeliveries.NextRun(DeliveryFrequency.Quarterly, new DateOnly(2026, month, 10)));

    // ── when it is due ───────────────────────────────────────────────────────

    [Fact]
    public void ADeliveryIsDueOnItsDate() =>
        Assert.True(ReportDeliveries.IsDue(Delivery(Wednesday), Wednesday));

    [Fact]
    public void ADeliveryIsNotDueBeforeItsDate() =>
        Assert.False(ReportDeliveries.IsDue(Delivery(Wednesday), Wednesday.AddDays(-1)));

    // Due, not skipped. A company whose instance was down for a day should receive the
    // report late rather than never — a schedule that fires only on an exact date match
    // silently drops whatever it missed, and nobody notices a report that did not arrive.
    [Fact]
    public void ADeliveryMissedYesterdayIsStillDueToday() =>
        Assert.True(ReportDeliveries.IsDue(Delivery(Wednesday), Wednesday.AddDays(5)));

    [Fact]
    public void APausedDeliveryIsNeverDue()
    {
        Assert.False(ReportDeliveries.IsDue(Delivery(Wednesday, paused: true), Wednesday));
        Assert.False(
            ReportDeliveries.IsDue(Delivery(Wednesday, paused: true), Wednesday.AddDays(90)));
    }

    // ── recipients ───────────────────────────────────────────────────────────

    // A schedule with nobody on it looks live on the screen and delivers to nobody, which
    // is the one failure a user cannot see.
    [Fact]
    public void ADeliveryWithNoRecipientsIsRefused() =>
        Assert.Equal(ReportDeliveryRefusal.NoRecipients, ReportDeliveries.Check([]));

    [Fact]
    public void AReasonableListIsAccepted() =>
        Assert.Equal(
            ReportDeliveryRefusal.None,
            ReportDeliveries.Check([.. Enumerable.Range(0, 10).Select(_ => Guid.NewGuid())]));

    // Each recipient is a separate run of the report under their own permissions, so the
    // cap is on work as much as on taste.
    [Fact]
    public void TooLongAListIsRefused() =>
        Assert.Equal(
            ReportDeliveryRefusal.TooManyRecipients,
            ReportDeliveries.Check(
                [.. Enumerable.Range(0, ReportDeliveries.MostRecipients + 1)
                    .Select(_ => Guid.NewGuid())]));

    // Counted after de-duplication, so somebody picked twice does not eat the budget or
    // get the report twice.
    [Fact]
    public void RepeatsDoNotCountTowardsTheCap()
    {
        Guid once = Guid.NewGuid();

        Assert.Equal(
            ReportDeliveryRefusal.None,
            ReportDeliveries.Check(
                [.. Enumerable.Range(0, ReportDeliveries.MostRecipients + 5).Select(_ => once)]));
    }
}
