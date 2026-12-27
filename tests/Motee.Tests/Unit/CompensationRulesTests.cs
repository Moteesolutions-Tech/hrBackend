using Motee.Domain.Approvals;
using Motee.Domain.Compensation;

namespace Motee.Tests.Unit;

public class CompensationRulesTests
{
    private static readonly DateOnly Today = new(2026, 6, 30);

    private static SalaryChange Change(
        decimal amount,
        DateOnly effectiveOn,
        SalaryChangeStatus status = SalaryChangeStatus.Approved,
        SalaryPeriod period = SalaryPeriod.Yearly) =>
        new()
        {
            Id = Guid.NewGuid(),
            NewAmount = amount,
            Currency = "NGN",
            Period = period,
            EffectiveDate = effectiveOn,
            ChangeType = SalaryChangeType.Adjustment,
            Status = status,
        };

    [Fact]
    public void NoChangesMeansNoPay()
    {
        CompensationView view = Compensation.ViewOf([], Today);

        Assert.Null(view.Current);
        Assert.Null(view.Upcoming);
        Assert.Null(view.Pending);
    }

    [Fact]
    public void TheCurrentSalaryIsTheLatestApprovedOneAlreadyInForce()
    {
        SalaryChange older = Change(100, Today.AddYears(-2));
        SalaryChange newer = Change(200, Today.AddMonths(-1));

        CompensationView view = Compensation.ViewOf([older, newer], Today);

        Assert.Equal(newer.Id, view.Current?.Id);
    }

    // A raise signed off in April to start in July is not what they earn in June.
    [Fact]
    public void AnApprovedRaiseThatHasNotStartedIsUpcoming()
    {
        SalaryChange now = Change(100, Today.AddMonths(-1));
        SalaryChange july = Change(200, Today.AddDays(1));

        CompensationView view = Compensation.ViewOf([now, july], Today);

        Assert.Equal(now.Id, view.Current?.Id);
        Assert.Equal(july.Id, view.Upcoming?.Id);
    }

    [Fact]
    public void AChangeStartingTodayIsAlreadyInForce()
    {
        SalaryChange today = Change(200, Today);

        CompensationView view = Compensation.ViewOf([today], Today);

        Assert.Equal(today.Id, view.Current?.Id);
        Assert.Null(view.Upcoming);
    }

    [Fact]
    public void TheNearestOfSeveralFutureChangesIsTheUpcomingOne()
    {
        SalaryChange far = Change(300, Today.AddMonths(6));
        SalaryChange near = Change(200, Today.AddDays(2));

        CompensationView view = Compensation.ViewOf([far, near], Today);

        Assert.Equal(near.Id, view.Upcoming?.Id);
    }

    [Theory]
    [InlineData(SalaryChangeStatus.PendingApproval)]
    [InlineData(SalaryChangeStatus.Rejected)]
    [InlineData(SalaryChangeStatus.Withdrawn)]
    public void OnlyAnApprovedChangeCanBeWhatSomebodyEarns(SalaryChangeStatus status)
    {
        SalaryChange undecided = Change(200, Today.AddMonths(-1), status);

        CompensationView view = Compensation.ViewOf([undecided], Today);

        Assert.Null(view.Current);
        Assert.Null(view.Upcoming);
    }

    [Fact]
    public void TheChangeWaitingForADecisionIsPendingWhateverItsDate()
    {
        SalaryChange waiting = Change(200, Today.AddYears(-1), SalaryChangeStatus.PendingApproval);

        CompensationView view = Compensation.ViewOf([waiting], Today);

        Assert.Equal(waiting.Id, view.Pending?.Id);
        Assert.Null(view.Current);
    }

    [Fact]
    public void HistoryIsApprovedChangesNewestFirst()
    {
        SalaryChange first = Change(100, Today.AddYears(-2));
        SalaryChange second = Change(200, Today.AddYears(-1));
        SalaryChange refused = Change(900, Today, SalaryChangeStatus.Rejected);

        IReadOnlyList<SalaryChange> history = Compensation.History([first, refused, second]);

        Assert.Equal([second.Id, first.Id], history.Select(change => change.Id));
    }

    // ── what may still be withdrawn ──────────────────────────────────────────

    [Fact]
    public void AChangeWaitingForADecisionMayBeWithdrawn() =>
        Assert.True(Compensation.CanWithdraw(SalaryChangeStatus.PendingApproval));

    [Theory]
    [InlineData(SalaryChangeStatus.Approved)]
    [InlineData(SalaryChangeStatus.Rejected)]
    [InlineData(SalaryChangeStatus.Withdrawn)]
    public void ADecidedChangeMayNot(SalaryChangeStatus status) =>
        Assert.False(Compensation.CanWithdraw(status));

    // ── the engine's verdict, in this module's words ─────────────────────────

    [Theory]
    [InlineData(ApprovalStatus.Approved, SalaryChangeStatus.Approved)]
    [InlineData(ApprovalStatus.Rejected, SalaryChangeStatus.Rejected)]
    [InlineData(ApprovalStatus.Cancelled, SalaryChangeStatus.Withdrawn)]
    [InlineData(ApprovalStatus.Draft, SalaryChangeStatus.PendingApproval)]
    [InlineData(ApprovalStatus.InProgress, SalaryChangeStatus.PendingApproval)]
    [InlineData(ApprovalStatus.Returned, SalaryChangeStatus.PendingApproval)]
    public void EveryApprovalStatusHasAnAnswer(
        ApprovalStatus approval, SalaryChangeStatus expected) =>
        Assert.Equal(expected, Compensation.StatusFor(approval));

    [Fact]
    public void NoApprovalStatusFallsThrough()
    {
        foreach (ApprovalStatus status in Enum.GetValues<ApprovalStatus>())
        {
            Assert.True(Enum.IsDefined(Compensation.StatusFor(status)));
        }
    }

    // ── a monthly figure beside a yearly one ─────────────────────────────────

    [Fact]
    public void AYearlyFigureIsTwelveTimesTheMonthlyOne()
    {
        Assert.Equal(1200m, Compensation.Yearly(100m, SalaryPeriod.Monthly));
        Assert.Equal(1200m, Compensation.Yearly(1200m, SalaryPeriod.Yearly));
    }

    // Two figures quoted in different periods are not comparable as typed. The
    // company-wide list sorts and filters on pay, so it needs one scale.
    [Fact]
    public void TheMonthlyFigureIsTheYearlyOneOverTwelve()
    {
        Assert.Equal(100m, Compensation.Monthly(1200m, SalaryPeriod.Yearly));
        Assert.Equal(100m, Compensation.Monthly(100m, SalaryPeriod.Monthly));
    }
}
