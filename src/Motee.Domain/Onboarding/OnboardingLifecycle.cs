using Motee.Domain.Employees;

namespace Motee.Domain.Onboarding;

// How far into their first months somebody is. Milestones, not decisions — which is why
// this is looser than the offboarding machine: nothing irreversible happens when a
// record moves from first week to thirty days.
public enum OnboardingStage
{
    // Signed, not started. Paperwork and equipment happen here.
    PreBoarding,

    DayOne,
    FirstWeek,
    ThirtyDay,
    SixtyDay,
    NinetyDay,

    Completed,
}

// What the joiner has done about their own pack. Distinct from the stage: somebody can be
// three weeks in with their documents still unsubmitted, and conflating the two hides
// exactly the people HR need to chase.
public enum OnboardingSubmission
{
    // Nothing filled in yet.
    NotStarted,

    // A saved draft exists.
    InProgress,

    // Sent to HR. From here the approval chain owns it.
    Submitted,
}

// The three things that have to be true before somebody is onboarded.
//
// Completion used to ask two questions and ignore the third: it checked the submission
// and the review, and said nothing at all about the work. A joiner could be signed off
// with their IT account unopened and their right-to-work check never done, because the
// checklist lived in another table and nobody joined the two.
//
// Reported rather than just enforced. "Cannot complete" with no explanation is the kind
// of refusal that gets worked around; three booleans let a screen say which one is open
// and who it is waiting on.
public readonly record struct OnboardingGates(
    bool PackSubmitted,
    bool ReviewApproved,
    bool TasksDone)
{
    public bool AllPassed => PackSubmitted && ReviewApproved && TasksDone;
}

// Stages move freely forwards, and back. Deliberately permissive:
//
// A company that does not run sixty and ninety day check-ins should not have to walk
// every joiner through them, and somebody who advances a record by mistake should be
// able to put it back. Constraining that would be ceremony — no access is granted, no
// money moves, nothing is irreversible.
//
// The one rule worth enforcing is at the end, and it is not about order.
public static class OnboardingLifecycle
{
    // Whether creating this person starts an onboarding at all.
    //
    // Somebody recorded as already employed is not joining: a company migrating two
    // hundred long-serving staff was getting two hundred packs at PreBoarding, and once
    // lifecycle events started runs, two hundred onboarding checklists to go with them —
    // for people who finished onboarding years ago. The pipeline then reads as the whole
    // company arriving on Monday.
    //
    // Driven off the status rather than the import route, because the route is not the
    // question. A bulk upload of genuine new hires should onboard them, and an employee
    // typed in as Active by hand should not.
    public static bool Starts(EmployeeStatus status) =>
        status is EmployeeStatus.Pending or EmployeeStatus.Onboarded;

    // Which milestone the calendar puts somebody at.
    //
    // The stage used to move only by hand, and every record was created at PreBoarding,
    // so a company that does not babysit its pipeline had people three months in still
    // filed under "signed, not started". The dates were right there on the employee.
    //
    // Deliberately a milestone rather than a window: NinetyDay is where a record stays
    // once it is past sixty days, however long nobody closes it for. A joiner from last
    // year sitting at the last check-in is true, and it is what makes them findable —
    // falling off the end into nothing would hide them.
    //
    // No start date means nobody has said when they begin, so they have not. Measuring
    // from the record's creation instead would walk somebody with no start date through
    // every milestone and out the other side.
    public static OnboardingStage StageOn(DateOnly? startDate, DateOnly today)
    {
        if (startDate is not DateOnly start)
        {
            return OnboardingStage.PreBoarding;
        }

        int days = today.DayNumber - start.DayNumber;

        return days switch
        {
            < 0 => OnboardingStage.PreBoarding,
            0 => OnboardingStage.DayOne,
            <= 7 => OnboardingStage.FirstWeek,
            <= 30 => OnboardingStage.ThirtyDay,
            <= 60 => OnboardingStage.SixtyDay,
            _ => OnboardingStage.NinetyDay,
        };
    }

    // Completing is the only transition with a consequence: it is what says this person
    // is fully onboarded, and it is what reporting counts as a finished joiner.
    //
    // Not the employee's status. Those move on their own dates — somebody is employed
    // from their first day whether or not their paperwork is in, and unfinished
    // paperwork is an overdue item rather than a reason to read as not employed. This
    // comment used to claim the status was read from here, and nothing ever did.
    //
    // It requires the review to have been approved, because otherwise "onboarding
    // complete" means nothing — a record could be closed with the joiner's documents
    // never looked at, which is precisely the gap the review exists to close.
    public static bool CanComplete(OnboardingGates gates) => gates.AllPassed;

    // Whose pack a person checks, which is only ever the joiner's own.
    //
    // Manual Entry and Bulk Upload are HR typing in what they already had in front of
    // them, and a chain there is a rubber stamp that buries the real approvals among
    // ceremony. Asked in one place so that the gate and the thing that starts the review
    // cannot come to disagree about which records have one.
    public static bool NeedsReview(OnboardingMethod method) => method == OnboardingMethod.Invite;

    // Where the three gates stand.
    //
    // reviewApproved is the chain's own answer, and null means there is no chain: either
    // none was needed, or none could be started. Those two are opposite situations and
    // the method is what tells them apart — a pack the joiner filled in with no chain
    // behind it is one nobody has read, and it does not pass. That case used to count as
    // approved, so a company with no approval route signed off its first joiners
    // unexamined and nothing anywhere said so.
    public static OnboardingGates Gates(
        OnboardingSubmission submission,
        OnboardingMethod method,
        bool? reviewApproved,
        int requiredTasksOutstanding) =>
        new(
            // HR entered the data on the other two routes, so there is nothing for the
            // joiner to hand in and this is passed from the start.
            PackSubmitted: submission == OnboardingSubmission.Submitted
                || !NeedsReview(method),
            ReviewApproved: !NeedsReview(method) || reviewApproved == true,

            // Nothing outstanding, which includes having no tasks at all. A company with
            // no onboarding workflow must not have its joiners stuck for ever on a
            // checklist that was never going to exist.
            TasksDone: requiredTasksOutstanding == 0);

    // Submitting is the joiner's act, and only theirs to make once.
    public static bool CanSubmit(OnboardingSubmission submission) =>
        submission is OnboardingSubmission.NotStarted or OnboardingSubmission.InProgress;

    // Returned by HR: the pack is theirs again, so the submission goes back to being a
    // draft rather than staying "submitted" while they edit it.
    public static OnboardingSubmission OnReturned() => OnboardingSubmission.InProgress;

    public static bool IsFinal(OnboardingStage stage) => stage == OnboardingStage.Completed;

    // Advancing to a stage already passed is allowed; advancing to Completed is not,
    // because that one goes through CanComplete and its review check.
    public static bool CanMove(OnboardingStage from, OnboardingStage to) =>
        from != OnboardingStage.Completed && to != OnboardingStage.Completed;
}
