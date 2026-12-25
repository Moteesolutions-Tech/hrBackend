using Motee.Domain.Employees;
using Motee.Domain.Onboarding;

namespace Motee.Tests.Unit;

// The onboarding machine is deliberately looser than the offboarding one, and these say
// where the looseness stops.
public class OnboardingLifecycleTests
{
    // Companies that do not run sixty and ninety day check-ins should not have to walk
    // every joiner through them, so skipping ahead is allowed.
    [Fact]
    public void StagesCanBeSkipped()
    {
        Assert.True(OnboardingLifecycle.CanMove(OnboardingStage.PreBoarding, OnboardingStage.ThirtyDay));
        Assert.True(OnboardingLifecycle.CanMove(OnboardingStage.DayOne, OnboardingStage.NinetyDay));
    }

    // Somebody who advances a record by mistake can put it back. Nothing irreversible
    // happened, so refusing would be ceremony.
    [Fact]
    public void StagesCanGoBack()
    {
        Assert.True(OnboardingLifecycle.CanMove(OnboardingStage.ThirtyDay, OnboardingStage.DayOne));
    }

    // Completing goes through CanComplete and its review check, so it must not be
    // reachable by the unguarded path that everything else uses.
    [Fact]
    public void CompletingIsNotAnOrdinaryMove()
    {
        Assert.False(OnboardingLifecycle.CanMove(OnboardingStage.NinetyDay, OnboardingStage.Completed));
    }

    [Fact]
    public void ACompletedRecordDoesNotMove()
    {
        Assert.False(OnboardingLifecycle.CanMove(OnboardingStage.Completed, OnboardingStage.ThirtyDay));
        Assert.True(OnboardingLifecycle.IsFinal(OnboardingStage.Completed));
    }

    // The rule the whole machine exists for. Closing a record whose pack nobody looked at
    // makes "onboarding complete" mean nothing — and so does closing one with the
    // right-to-work check still open, which is the gate that was missing entirely.
    [Theory]
    [InlineData(false, true, true, false)]
    [InlineData(true, false, true, false)]
    [InlineData(true, true, false, false)]
    [InlineData(true, true, true, true)]
    public void CompletingNeedsAllThreeGates(
        bool packSubmitted,
        bool reviewApproved,
        bool tasksDone,
        bool expected) =>
        Assert.Equal(
            expected,
            OnboardingLifecycle.CanComplete(
                new OnboardingGates(packSubmitted, reviewApproved, tasksDone)));

    // A joiner's own pack: they hand it in, somebody reads it, the work gets done.
    [Theory]
    [InlineData(OnboardingSubmission.NotStarted, null, 0, false, false, true)]
    [InlineData(OnboardingSubmission.Submitted, null, 0, true, false, true)]
    [InlineData(OnboardingSubmission.Submitted, true, 2, true, true, false)]
    [InlineData(OnboardingSubmission.Submitted, true, 0, true, true, true)]
    public void AnInvitedJoinersGates(
        OnboardingSubmission submission,
        bool? reviewApproved,
        int outstanding,
        bool pack,
        bool review,
        bool tasks)
    {
        OnboardingGates gates = OnboardingLifecycle.Gates(
            submission, OnboardingMethod.Invite, reviewApproved, outstanding);

        Assert.Equal(pack, gates.PackSubmitted);
        Assert.Equal(review, gates.ReviewApproved);
        Assert.Equal(tasks, gates.TasksDone);
    }

    // HR typed it in, so there is nothing to hand in and nobody to review their own data
    // entry. Both gates are passed from the start, and the work is all that is left.
    [Theory]
    [InlineData(OnboardingMethod.Manual)]
    [InlineData(OnboardingMethod.Bulk)]
    public void APackHrEnteredNeedsNeitherSubmissionNorReview(OnboardingMethod method)
    {
        OnboardingGates gates = OnboardingLifecycle.Gates(
            OnboardingSubmission.NotStarted, method, null, 0);

        Assert.True(gates.PackSubmitted);
        Assert.True(gates.ReviewApproved);
        Assert.True(gates.AllPassed);
        Assert.False(OnboardingLifecycle.NeedsReview(method));
    }

    // The gap this closes: a pack the joiner handed in with no chain behind it is one
    // nobody has read. It used to count as approved, so a company with no approval route
    // signed its first joiners off unexamined and nothing said so.
    [Fact]
    public void AJoinersPackWithNoReviewDoesNotCountAsReviewed() =>
        Assert.False(
            OnboardingLifecycle.Gates(
                    OnboardingSubmission.Submitted, OnboardingMethod.Invite, null, 0)
                .ReviewApproved);

    // A company with no onboarding workflow must not have its joiners stuck for ever on
    // a checklist that was never going to exist.
    [Fact]
    public void NoTasksAtAllIsNotAnOpenGate() =>
        Assert.True(
            OnboardingLifecycle.Gates(
                    OnboardingSubmission.Submitted, OnboardingMethod.Invite, true, 0)
                .TasksDone);

    [Fact]
    public void APackCanOnlyBeHandedInOnce()
    {
        Assert.True(OnboardingLifecycle.CanSubmit(OnboardingSubmission.NotStarted));
        Assert.True(OnboardingLifecycle.CanSubmit(OnboardingSubmission.InProgress));
        Assert.False(OnboardingLifecycle.CanSubmit(OnboardingSubmission.Submitted));
    }

    // Returned means it is theirs again, which has to include being able to resubmit —
    // leaving it Submitted would lock the joiner out of fixing what HR asked about.
    [Fact]
    public void AReturnedPackBecomesADraftAgain()
    {
        OnboardingSubmission afterReturn = OnboardingLifecycle.OnReturned();

        Assert.Equal(OnboardingSubmission.InProgress, afterReturn);
        Assert.True(OnboardingLifecycle.CanSubmit(afterReturn));
    }
}
