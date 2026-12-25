using Motee.Domain.Employees;
using Motee.Domain.Onboarding;

namespace Motee.Tests.Onboarding;

// Where a joiner is, by the calendar.
//
// Every record was created at PreBoarding and stayed there until somebody moved it by
// hand, so a company that does not babysit the pipeline had people three months in
// still filed under "signed, not started" — and nothing moved a new hire to Active
// either, so somebody who had been working for weeks read as not employed.
//
// Written before the rule.
public class OnboardingClockTests
{
    private static readonly DateOnly Start = new(2027, 1, 5);

    [Theory]

    // Before the day: still preparing, however close.
    [InlineData(-30, OnboardingStage.PreBoarding)]
    [InlineData(-1, OnboardingStage.PreBoarding)]

    // The day itself.
    [InlineData(0, OnboardingStage.DayOne)]

    // The first week runs to day seven inclusive, so the boundary is where the
    // document puts it rather than a day either side.
    [InlineData(1, OnboardingStage.FirstWeek)]
    [InlineData(7, OnboardingStage.FirstWeek)]
    [InlineData(8, OnboardingStage.ThirtyDay)]
    [InlineData(30, OnboardingStage.ThirtyDay)]
    [InlineData(31, OnboardingStage.SixtyDay)]
    [InlineData(60, OnboardingStage.SixtyDay)]
    [InlineData(61, OnboardingStage.NinetyDay)]

    // And it stops there. Ninety days is the last milestone, not a window: a record
    // nobody closed is still at the last check-in a year later, which is true and is
    // what makes it findable.
    [InlineData(400, OnboardingStage.NinetyDay)]
    public void TheStageFollowsTheStartDate(int days, OnboardingStage expected) =>
        Assert.Equal(expected, OnboardingLifecycle.StageOn(Start, Start.AddDays(days)));

    // Nobody has said when they start, so they have not. Guessing from the record's
    // creation date would walk somebody with no start date through every milestone and
    // out the other side.
    [Fact]
    public void WithNoStartDateNothingHasBegun() =>
        Assert.Equal(
            OnboardingStage.PreBoarding,
            OnboardingLifecycle.StageOn(null, Start));

    // The acceptance criterion, as a date: starting soon on the 4th, started on the 5th.
    [Fact]
    public void AHireStartingOnTheFifthIsStillPreparingOnTheFourth()
    {
        Assert.Equal(
            OnboardingStage.PreBoarding,
            OnboardingLifecycle.StageOn(new DateOnly(2027, 1, 5), new DateOnly(2027, 1, 4)));

        Assert.Equal(
            OnboardingStage.DayOne,
            OnboardingLifecycle.StageOn(new DateOnly(2027, 1, 5), new DateOnly(2027, 1, 5)));
    }

    // ── the employee's own status ───────────────────────────────────────────

    // The other half, and the one that mattered: nothing in the codebase moved a new
    // hire to Active. They sat at Onboarded for ever, which every headcount figure
    // reads as "has not started".
    [Theory]
    [InlineData(EmployeeStatus.Pending)]
    [InlineData(EmployeeStatus.Onboarded)]
    public void SomebodyWhoseFirstDayHasComeIsEmployed(EmployeeStatus from) =>
        Assert.Equal(
            EmployeeStatus.Active,
            EmployeeLifecycle.Started(from, Start, Start, probationMonths: 0));

    [Fact]
    public void WithAProbationPeriodTheyStartOnProbationInstead() =>
        Assert.Equal(
            EmployeeStatus.Probation,
            EmployeeLifecycle.Started(
                EmployeeStatus.Onboarded, Start, Start, probationMonths: 6));

    // The day before, nothing moves.
    [Fact]
    public void BeforeTheirFirstDayNothingMoves() =>
        Assert.Null(EmployeeLifecycle.Started(
            EmployeeStatus.Onboarded, Start, Start.AddDays(-1), probationMonths: 0));

    [Fact]
    public void WithNoStartDateNobodyIsMoved() =>
        Assert.Null(EmployeeLifecycle.Started(
            EmployeeStatus.Pending, null, Start, probationMonths: 0));

    // A hire added a fortnight after they started is employed the moment they are
    // recorded, not a day later when the job next runs.
    [Fact]
    public void AStartDateInThePastCountsTheSameAsToday() =>
        Assert.Equal(
            EmployeeStatus.Active,
            EmployeeLifecycle.Started(
                EmployeeStatus.Pending, Start, Start.AddDays(14), probationMonths: 0));

    // Everything else is somebody's decision, and the clock does not get a vote.
    // Probation in particular: coming off it is a review, not a date.
    [Theory]
    [InlineData(EmployeeStatus.Active)]
    [InlineData(EmployeeStatus.Probation)]
    [InlineData(EmployeeStatus.OnLeave)]
    [InlineData(EmployeeStatus.Offboarding)]
    [InlineData(EmployeeStatus.Inactive)]
    [InlineData(EmployeeStatus.Deleted)]
    public void NoOtherStatusIsTouched(EmployeeStatus from) =>
        Assert.Null(EmployeeLifecycle.Started(
            from, Start.AddYears(-1), Start, probationMonths: 6));
}
