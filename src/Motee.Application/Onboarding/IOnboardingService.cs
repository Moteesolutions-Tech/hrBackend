using Motee.Application.Approvals;
using Motee.Application.Common;
using Motee.Domain.Employees;
using Motee.Domain.Onboarding;

namespace Motee.Application.Onboarding;

// Onboarding as a process: who is in their first months, how far through, and whether
// what they submitted has been looked at.
//
// The review is not implemented here. It is an approval chain, and the engine owns it —
// this service starts one, reads where it stands, and refuses to complete a record whose
// chain has not been approved. That is the whole of the relationship, and it points one
// way: onboarding knows about approvals, approvals knows nothing about onboarding.
public interface IOnboardingService
{
    Task<PagedResult<OnboardingDto>> ListAsync(
        OnboardingQuery query,
        CancellationToken cancellationToken = default);

    Task<OnboardingDto?> GetAsync(Guid id, CancellationToken cancellationToken = default);

    // The joiner's own record, for the screen they see. Separate from GetAsync because it
    // is answered from the caller's identity rather than an id they could change.
    Task<OnboardingDto?> MineAsync(CancellationToken cancellationToken = default);

    // Called when an employee is created. Idempotent: an employee has one onboarding, and
    // a second call returns the existing one rather than starting a rival.
    Task<OnboardingRecord> EnsureAsync(
        Guid employeeId,
        CancellationToken cancellationToken = default);

    // The joiner's tasks, from the company's onboarding workflow.
    //
    // Separate from EnsureAsync, and called after it, because EnsureAsync deliberately
    // does not save — the caller creating the employee owns that transaction — and a
    // run cannot be started against a record that is not committed yet.
    //
    // Idempotent: a record that already has a run keeps it. Nothing here fails the
    // caller, since a company with no onboarding workflow is not a company where hiring
    // should be refused; the record carries the reason instead.
    Task StartTasksAsync(
        Guid employeeId,
        CancellationToken cancellationToken = default);

    // Called when a joiner completes the invitation wizard. Their submission is what
    // starts the review, so accepting the invite and submitting the pack are one act
    // rather than two the joiner has to remember.
    Task<OnboardingResult> SubmitAsync(
        Guid employeeId,
        CancellationToken cancellationToken = default);

    // HR moving somebody along: pre-boarding to day one, day one to first week. Free in
    // both directions — see OnboardingLifecycle for why.
    Task<OnboardingResult> MoveAsync(
        Guid id,
        OnboardingStage stage,
        CancellationToken cancellationToken = default);

    // The one guarded transition. Refuses while any of the three gates is open — which
    // in the ordinary case nobody ever calls, because passing the last gate completes the
    // record on its own.
    Task<OnboardingResult> CompleteAsync(Guid id, CancellationToken cancellationToken = default);

    // Signing off a record that will never pass its gates: a contractor who needs no
    // induction, a joiner whose reviewer has left, a company whose approval route was
    // never configured.
    //
    // The reason is mandatory, and it is the whole point. Without it this is just a
    // second complete, and "completed" would stop meaning anything.
    Task<OnboardingResult> CloseAsync(
        Guid id,
        string reason,
        CancellationToken cancellationToken = default);
}

public enum OnboardingOutcome
{
    Succeeded,
    NotFound,

    // Already submitted, already completed, or moving out of a completed record.
    NotAllowed,

    // Completing before the chain has approved. Kept distinct from NotAllowed because the
    // caller can say something useful about it — who it is still waiting on.
    ReviewIncomplete,

    // The review could not be started: no chain configured for onboarding, or none of its
    // steps resolved to anybody. The submission still stands; it is the review that
    // did not begin.
    ReviewUnstartable,

    // Required work on the joiner's checklist is still open. Distinct from
    // ReviewIncomplete for the same reason that one is distinct from NotAllowed: the
    // caller can name what is outstanding and who holds it.
    TasksIncomplete,

    // Closing early with nothing said. The reason is the only thing that separates a
    // closed record from a completed one afterwards.
    ReasonRequired,
}

public sealed record OnboardingQuery : PagedQuery
{
    public OnboardingStage? Stage { get; init; }

    public OnboardingSubmission? Submission { get; init; }

    public Guid? DepartmentId { get; init; }

    // Name, email or job title.
    public string? Search { get; init; }

    // The people HR need to chase, which is the reason most of them open this screen:
    // started already and still nothing submitted.
    public bool? Overdue { get; init; }

    // The records that will not finish on their own: a review nobody could start, work
    // already past its date, or no checklist at all. Distinct from Overdue, which is
    // about the joiner being late — these are the ones where the company's own
    // configuration is the holdup, and they are invisible otherwise.
    public bool? NeedsAttention { get; init; }
}

public sealed record OnboardingResult
{
    public required OnboardingOutcome Outcome { get; init; }

    public OnboardingDto? Record { get; init; }

    public bool Succeeded => Outcome == OnboardingOutcome.Succeeded;

    public static OnboardingResult Failed(OnboardingOutcome outcome) => new() { Outcome = outcome };

    public static OnboardingResult Ok(OnboardingDto record) =>
        new() { Outcome = OnboardingOutcome.Succeeded, Record = record };
}

// Who or what a joiner's onboarding is stuck behind, as one line a row can print.
//
// The pipeline screen's whole job is telling HR where to push, and the three gates say
// which kind of thing is open rather than who holds it. "Waiting on the review" sends
// somebody looking; "Pack review: Line Manager (Ada Obi)" is actionable.
//
// One blocker, not a list. A record waiting on four things is waiting on the first of
// them, and a column that prints four is a column nobody reads.
public enum WaitingOnKind
{
    // Nothing outstanding. The ordinary state of a completed record, and briefly of one
    // about to complete itself.
    None,

    // Their own pack, unsubmitted.
    Joiner,

    // The chain reviewing it, or the fact that no chain could start.
    Reviewer,

    // Required work on the checklist.
    Task,
}

public sealed record WaitingOnDto
{
    public required WaitingOnKind Kind { get; init; }

    // Ready to print: "Pack review: Line Manager (Ada Obi)", "IT account: IT Admin".
    public required string Label { get; init; }

    // Whoever holds it, when a person does. Null for work that sits with a function
    // nobody in scope holds, which is exactly when the access level below is the answer.
    public Guid? EmployeeId { get; init; }

    public Guid? AccessLevelId { get; init; }
}

public sealed record OnboardingDto
{
    public required Guid Id { get; init; }

    public required Guid EmployeeId { get; init; }

    public required string EmployeeName { get; init; }

    public required string Email { get; init; }

    public string? JobTitle { get; init; }

    public string? DepartmentName { get; init; }

    public Guid? AvatarFileId { get; init; }

    // Signed after the query, like everywhere else avatars are shown. A link with a
    // lifetime cannot be produced by a projection.
    public string? AvatarUrl { get; init; }

    public required OnboardingStage Stage { get; init; }

    public required OnboardingSubmission Submission { get; init; }

    public required OnboardingMethod Method { get; init; }

    public DateOnly? StartDate { get; init; }

    // Their start date has passed and their pack is still not in. Derived rather than
    // stored: a stored flag would be right on the day it was written and wrong every
    // day after.
    public required bool IsOverdue { get; init; }

    // The review, straight from the engine. Null before they submit, and null for the
    // routes where HR entered everything themselves — reviewing your own data entry is
    // theatre, so those records skip it.
    public ApprovalDto? Review { get; init; }

    // Set when a review was wanted and none could start, saying which: "No line
    // manager is recorded for this employee."
    //
    // Reading Review on its own cannot tell the two apart. Null there means both "this
    // needs no review" and "nobody could be found to review this", and a pack of the
    // second kind completes exactly like one of the first — so a company's first hires
    // were signed off unexamined and nothing on the screen said so.
    //
    // Non-null means this pack went unreviewed and here is the gap to close, usually by
    // recording a manager or appointing an HR admin.
    public string? ReviewUnavailableReason { get; init; }

    // The workflow run carrying this joiner's tasks, so a screen can render the pack
    // without first searching runs by subject.
    public Guid? RunId { get; init; }

    // And why there is none, in the same shape as the review reason above: a company
    // with no active onboarding workflow gets a joiner with an empty checklist, and
    // this is what separates that from a bug.
    public string? WorkflowUnavailableReason { get; init; }

    // Where the three gates stand. Filled after materialising, from the facts below and
    // the review beside them, so a list of fifty renders without a query each.
    public OnboardingGates Gates { get; init; }

    // The checklist, in two numbers. Settled counts skipped work as done: deciding that
    // shipping a laptop does not apply to an office hire is finishing it, not dodging it.
    public required int TasksTotal { get; init; }

    public required int TasksDone { get; init; }

    // The required ones still open — critical and high, the same rule the builder and the
    // joiner's own screen read. The gate above is this reaching zero; the number itself
    // is what a row shows when it has not.
    public required int RequiredTasksOutstanding { get; init; }

    // Set when somebody signed this off with gates still open, saying why. Null for the
    // records that got there on their own, which is what makes it a filter worth having.
    public string? ClosedEarlyReason { get; init; }

    // The workflow the checklist came from, so a row can name it without looking the
    // run up. Null where there is no run.
    public string? WorkflowTitle { get; init; }

    // The single next thing this record is stuck behind. Filled after materialising,
    // from the review and one query across the page's tasks.
    public WaitingOnDto? WaitingOn { get; init; }

    public DateTimeOffset? SubmittedAt { get; init; }

    public DateTimeOffset? CompletedAt { get; init; }
}
