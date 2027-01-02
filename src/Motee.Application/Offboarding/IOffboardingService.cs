using Motee.Application.Common;
using Motee.Domain.Offboarding;

namespace Motee.Application.Offboarding;

public interface IOffboardingService
{
    Task<PagedResult<OffboardingListItemDto>> ListAsync(
        OffboardingQuery query,
        CancellationToken cancellationToken = default);

    Task<OffboardingDto?> GetAsync(Guid id, CancellationToken cancellationToken = default);

    // The caller's own exit, if they are leaving. Null when they are not, and null for
    // an account with no employee record — the owner is permanently in that case.
    //
    // A narrower shape than GetAsync on purpose: see MyOffboardingDto. Every other route
    // here is behind the HR permission, which is correct for HR's register and wrong for
    // the one person the record is about.
    Task<MyOffboardingDto?> MineAsync(CancellationToken cancellationToken = default);

    Task<OffboardingStatsDto> StatsAsync(CancellationToken cancellationToken = default);

    Task<OffboardingResult> InitiateAsync(
        InitiateOffboardingRequest request,
        CancellationToken cancellationToken = default);

    Task<OffboardingResult> UpdateAsync(
        Guid id,
        UpdateOffboardingRequest request,
        CancellationToken cancellationToken = default);

    // One entry point for every state change instead of five near-identical methods.
    // The lifecycle decides whether the move is legal; this applies what it means.
    Task<OffboardingResult> ApplyAsync(
        Guid id,
        OffboardingAction action,
        string? reason = null,
        CancellationToken cancellationToken = default);

    Task<OffboardingResult> CompleteClearanceAsync(
        Guid id,
        Guid itemId,
        string? notes = null,
        CancellationToken cancellationToken = default);

    Task<OffboardingResult> RevokeAccessAsync(
        Guid id,
        CancellationToken cancellationToken = default);

    // interviewerEmployeeId is optional: a date can be fixed before anybody has
    // been found to hold it, and leaving it null is how that looks.
    Task<OffboardingResult> ScheduleExitInterviewAsync(
        Guid id,
        DateTimeOffset scheduledAt,
        Guid? interviewerEmployeeId = null,
        CancellationToken cancellationToken = default);

    // wouldRecommend is the one answer from an exit interview worth counting rather
    // than reading, so it is captured alongside the notes. Optional: an interview can
    // be recorded without it, and null stays "not asked" rather than becoming a no.
    Task<OffboardingResult> CompleteExitInterviewAsync(
        Guid id,
        string? notes,
        bool? wouldRecommend = null,
        CancellationToken cancellationToken = default);

    Task<OffboardingResult> GenerateExitDocumentsAsync(
        Guid id,
        CancellationToken cancellationToken = default);

    // Whether the company would have this person back.
    //
    // Deliberately not folded into UpdateAsync. It is recorded after the exit has
    // completed, which is when every other write to the record is refused, and it is
    // usually answered by somebody other than whoever filed the notice.
    Task<OffboardingResult> DecideRehireAsync(
        Guid id,
        RehireDecisionRequest request,
        CancellationToken cancellationToken = default);

    Task<OffboardingOutcome> DeleteAsync(Guid id, CancellationToken cancellationToken = default);

    // ── handover ────────────────────────────────────────────────────────────
    //
    // What a leaver hands over before they go, and who to. Separate from the clearance
    // checklist beside it, which is about returning things rather than about knowledge.

    // The handover for one exit, created with the five standard steps on first read.
    //
    // Materialised here rather than at InitiateAsync so there is one creation path
    // instead of two, and so exits opened before this existed get theirs the moment
    // somebody opens the tab. Null only when the record itself is not there.
    Task<HandoverDto?> HandoverAsync(Guid id, CancellationToken cancellationToken = default);

    // A patch: the screen sets whether it is required, names a successor and writes
    // notes as three separate acts, and sending the whole handover on each would make
    // two people working one exit overwrite each other.
    Task<HandoverResult> UpdateHandoverAsync(
        Guid id,
        HandoverRequest request,
        CancellationToken cancellationToken = default);

    // Completed is sent rather than toggled. A toggle is a function of what the caller
    // last saw, and two clicks on a slow connection would land as one.
    Task<HandoverResult> SetHandoverStepAsync(
        Guid id,
        Guid stepId,
        bool completed,
        CancellationToken cancellationToken = default);
}

public sealed record RehireDecisionRequest
{
    // Null clears the answer back to "not decided", which is how a decision recorded in
    // error is taken back. Not the same as a no, and the register counts them apart.
    public bool? Eligible { get; init; }

    // Required when the answer is no. Optional otherwise — "yes, no reservations" needs
    // no essay, and demanding one would get "n/a" typed into every box.
    public string? Note { get; init; }
}

public sealed record HandoverRequest
{
    public bool? Required { get; init; }

    // Sent as null to leave alone, which means there is no way to clear a successor
    // through this field. ClearSuccessor is how that is said, because "unset" and "not
    // mentioned" cannot both be null.
    public Guid? SuccessorEmployeeId { get; init; }

    public bool ClearSuccessor { get; init; }

    public string? Notes { get; init; }
}

public sealed record HandoverDto
{
    public required Guid Id { get; init; }

    public required bool Required { get; init; }

    public Guid? SuccessorEmployeeId { get; init; }

    // Resolved on read, so a rename cannot leave a stale name on a handover.
    public string? SuccessorName { get; init; }

    public string? Notes { get; init; }

    public required IReadOnlyList<HandoverStepDto> Steps { get; init; }

    public DateTimeOffset? CompletedAt { get; init; }

    // Whether this handover is currently standing in the way of signing the exit off.
    // Sent so the screen can say why the complete button is disabled, rather than
    // offering it and having the request refused.
    public required bool BlocksCompletion { get; init; }
}

public sealed record HandoverStepDto
{
    public required Guid Id { get; init; }

    public required string Label { get; init; }

    public required int Sequence { get; init; }

    public required bool Completed { get; init; }

    public DateTimeOffset? CompletedAt { get; init; }

    public string? CompletedBy { get; init; }
}

public sealed record HandoverResult
{
    public required OffboardingOutcome Outcome { get; init; }

    public HandoverDto? Handover { get; init; }

    public bool Succeeded => Outcome == OffboardingOutcome.Succeeded;

    public static HandoverResult Failed(OffboardingOutcome outcome) => new() { Outcome = outcome };

    public static HandoverResult Ok(HandoverDto handover) =>
        new() { Outcome = OffboardingOutcome.Succeeded, Handover = handover };
}

public enum OffboardingOutcome
{
    Succeeded,
    NotFound,
    EmployeeNotFound,

    // Somebody is already leaving. A second live record would give one person two exit
    // dates and two clearance checklists, and payroll would have to guess.
    AlreadyOffboarding,

    // The lifecycle refuses the move: approving twice, completing a refused exit,
    // undoing a departure.
    NotAllowed,

    // Disapproving without saying why.
    ReasonRequired,

    ClearanceItemNotFound,

    // A chain is deciding this exit, so the direct approve and disapprove buttons are
    // not the way it gets decided. Refused rather than allowed alongside the chain,
    // because one click past a chain the company deliberately built is the same as not
    // having built it — and it was how somebody approved an exit they had raised.
    AwaitingApproval,

    // The record moved on after the form was loaded.
    StaleVersion,

    // The handover is marked required and has steps still outstanding. The one gate
    // this module adds that is not about the lifecycle: signing off an exit while
    // nobody can do the job is the thing a handover exists to prevent.
    HandoverIncomplete,

    HandoverStepNotFound,

    // The named successor is not an employee here.
    SuccessorNotFound,

    // Handing over to the person who is leaving. Accepted silently, it would read on
    // the screen as a handover arranged.
    SuccessorIsTheLeaver,

    // The exit chain asks the person initiating the exit to sign a declaration and none
    // was sent. Nothing was recorded: sign and initiate it again.
    SignatureRequired,

    // The chain asked for evidence the exit did not carry. Beside SignatureRequired
    // because both are the initiator's to fix, and apart from it because they ask for
    // different things.
    CouldNotStartApproval,
}

public sealed record OffboardingQuery : PagedQuery
{
    // Absent means every state, which is the "All" tab.
    public OffboardingStatus? Status { get; init; }

    // The tabs group several states — "Approved" covers approved, in progress and
    // completed — so the client sends the set rather than the backend hard-coding tabs
    // it would then have to keep in step with the screen.
    public IReadOnlyList<OffboardingStatus>? Statuses { get; init; }

    public Guid? DepartmentId { get; init; }

    // One person's record, for the exit tile on their profile. The register is read by
    // HR only, so this narrows a list the caller may already see rather than opening
    // one they may not.
    public Guid? EmployeeId { get; init; }

    // Named Reason rather than ExitReason because a property sharing its type's name
    // makes every later use of that type inside the record ambiguous.
    public ExitReason? Reason { get; init; }

    // Three states, so nullable: null leaves the filter off rather than meaning
    // "not asked".
    public bool? WouldRecommend { get; init; }

    // Same three states, same reason. Recruitment reads this one: "who have we said we
    // would take back" is the question a re-applying candidate raises.
    public bool? RehireEligible { get; init; }

    public ExitReason? ExitReason { get; init; }

    public string? Search { get; init; }
}

public sealed record InitiateOffboardingRequest
{
    public required Guid EmployeeId { get; init; }

    public required ExitReason ExitReason { get; init; }

    public required DateOnly LastWorkingDate { get; init; }

    public string? Notes { get; init; }

    // Whoever is initiating the exit, signing it, where the chain asks for one. An
    // uploaded ApprovalSignature file, as POST /approvals takes, and required only by
    // the chain rather than by this request.
    public Guid? SignatureFileId { get; init; }
}

public sealed record UpdateOffboardingRequest
{
    public required ExitReason ExitReason { get; init; }

    public required DateOnly LastWorkingDate { get; init; }

    public string? Notes { get; init; }

    // The version the form was opened at, from the DTO. Optional: a form that does not
    // send one is still saved.
    public string? RowVersion { get; init; }
}

public sealed record OffboardingResult
{
    public required OffboardingOutcome Outcome { get; init; }

    public OffboardingDto? Record { get; init; }

    // The approval engine's own sentence when it has one, which names the requirement
    // that was not met rather than the category.
    public string? Reason { get; init; }

    public bool Succeeded => Outcome == OffboardingOutcome.Succeeded;

    public static OffboardingResult Failed(
        OffboardingOutcome outcome,
        string? reason = null) =>
        new() { Outcome = outcome, Reason = reason };

    public static OffboardingResult Ok(OffboardingDto record) =>
        new() { Outcome = OffboardingOutcome.Succeeded, Record = record };
}

public sealed record OffboardingListItemDto
{
    public required Guid Id { get; init; }

    public required Guid EmployeeId { get; init; }

    public required string EmployeeName { get; init; }

    public required string Initials { get; init; }

    public string? JobTitle { get; init; }

    public string? Department { get; init; }

    public required DateOnly LastWorkingDate { get; init; }

    public required ExitReason ExitReason { get; init; }

    public required OffboardingStatus Status { get; init; }

    // Counted, not stored — a stored total is wrong the moment an item is ticked.
    public required int ClearanceCompleted { get; init; }

    public required int ClearanceTotal { get; init; }

    // What the interface may offer from here, straight from the lifecycle. Sent so the
    // client never has to keep its own copy of the rules in step with the backend's.
    //
    // Already narrowed for a chain: a row a chain is deciding does not offer Approve or
    // Disapprove, because the service refuses them.
    public required IReadOnlyList<OffboardingAction> AvailableActions { get; init; }

    // The chain deciding this exit, on the list as well as the detail, so a row can link
    // to it without a call per row.
    public Guid? ApprovalInstanceId { get; init; }

    public Domain.Approvals.ApprovalStatus? ApprovalStatus { get; init; }

    // On the list as well as the detail, because the leavers report charts the share
    // who would recommend and a report should not have to fetch each record to do it.
    public bool? ExitInterviewWouldRecommend { get; init; }

    // The register's interview column: when it is booked for, and whether it has been
    // held. Without these a row could say an interview was outstanding but never when,
    // so the column was unrenderable from the list alone.
    public DateTimeOffset? ExitInterviewScheduledAt { get; init; }

    public DateTimeOffset? ExitInterviewCompletedAt { get; init; }

    // On the row as well, so the register can badge it and HR can see at a glance which
    // leavers still have no answer. The note is not here — that is read on the record.
    public bool? RehireEligible { get; init; }

    public required DateTimeOffset InitiatedAt { get; init; }

    // The handover in four numbers. The register renders a badge per row and disables
    // the complete button from it, so the alternative was a call per row.
    //
    // Null until a handover exists, which is until somebody opens the tab. Null reads as
    // "not required", which is the truth: nobody has said one is needed.
    public HandoverSummaryDto? Handover { get; init; }

    // Which version of this row you are looking at. On the list as well as the single
    // read, because the exit form opens from a register row without loading the record
    // again. Opaque: compare it, do not read it.
    public string? RowVersion { get; init; }
}

// Enough to render a badge and disable a button, without the steps themselves.
//
// Deliberately not the whole handover: the register shows fifty rows and each handover
// is five more, which is 250 rows read to draw fifty badges. The tab reads the full one.
public sealed record HandoverSummaryDto
{
    public required bool Required { get; init; }

    public required int StepsCompleted { get; init; }

    public required int StepsTotal { get; init; }

    public Guid? SuccessorEmployeeId { get; init; }

    public DateTimeOffset? CompletedAt { get; init; }

    public required bool BlocksCompletion { get; init; }
}

public sealed record OffboardingDto
{
    public required Guid Id { get; init; }

    public required Guid EmployeeId { get; init; }

    public required string EmployeeName { get; init; }

    public required string Initials { get; init; }

    public string? JobTitle { get; init; }

    public string? Department { get; init; }

    public required OffboardingStatus Status { get; init; }

    public required ExitReason ExitReason { get; init; }

    public required DateOnly LastWorkingDate { get; init; }

    public string? Notes { get; init; }

    public required IReadOnlyList<ClearanceItemDto> Clearance { get; init; }

    public required IReadOnlyList<OffboardingAction> AvailableActions { get; init; }

    public Guid? InitiatedByUserId { get; init; }

    public required DateTimeOffset InitiatedAt { get; init; }

    public Guid? DecidedByUserId { get; init; }

    public DateTimeOffset? DecidedAt { get; init; }

    public string? DecisionReason { get; init; }

    // The chain deciding this exit, so a screen can show its steps and hide the direct
    // Approve and Disapprove buttons. Both null where the company has no chain, which is
    // the case the single approval still covers.
    //
    // The status is carried beside the id so the common question — is this still being
    // decided — needs no second call for every row in a list.
    public Guid? ApprovalInstanceId { get; init; }

    public Domain.Approvals.ApprovalStatus? ApprovalStatus { get; init; }

    public DateTimeOffset? CompletedAt { get; init; }

    public DateTimeOffset? ReactivatedAt { get; init; }

    public DateTimeOffset? SystemAccessRevokedAt { get; init; }

    public DateTimeOffset? ExitInterviewScheduledAt { get; init; }

    // Who is holding it, and their name so a screen need not fetch the employee
    // to render one line.
    public Guid? ExitInterviewerEmployeeId { get; init; }

    public string? ExitInterviewerName { get; init; }

    public DateTimeOffset? ExitInterviewCompletedAt { get; init; }

    public string? ExitInterviewNotes { get; init; }

    // Whether they would recommend the company. Null means not asked, which is not the
    // same as no — the figure worth reporting is the share of leavers who said yes.
    public bool? ExitInterviewWouldRecommend { get; init; }

    public DateTimeOffset? ExitDocumentsGeneratedAt { get; init; }

    // Whether the company would have them back, why, and who said so. Null means nobody
    // has decided — not a no.
    public bool? RehireEligible { get; init; }

    public string? RehireNote { get; init; }

    public Guid? RehireDecidedByUserId { get; init; }

    public DateTimeOffset? RehireDecidedAt { get; init; }

    // The same four numbers as on the register row, so the exit form can disable the
    // complete button without a second call. The steps themselves come from the handover
    // read, which is also what creates the handover in the first place — so this stays
    // null until somebody has opened that tab, and null means "not required".
    public HandoverSummaryDto? Handover { get; init; }

    // Which version of this row you are looking at. Send it back on a save and a save
    // against a version that has moved on is refused rather than silently overwriting
    // whoever got there first. Opaque: compare it, do not read it.
    public string? RowVersion { get; init; }
}

// A leaver's own copy of their exit.
//
// Deliberately not OffboardingDto. The HR record carries the exit interview notes, the
// internal note behind the decision and whether they said they would recommend the
// company — all of it written about them and none of it theirs to read. Handing the
// interview back to its subject is how an exit interview stops being worth running.
//
// What is here is what a leaver has to act on: what they must return, when the interview
// is, and whether their documents are ready. A field added to the HR record does not
// arrive here by accident, which is the point of the second type.
public sealed record MyOffboardingDto
{
    public required Guid Id { get; init; }

    public required OffboardingStatus Status { get; init; }

    public required ExitReason ExitReason { get; init; }

    public required DateOnly LastWorkingDate { get; init; }

    // What they have to hand back. Theirs to see: a clearance list somebody cannot read
    // is a list they cannot clear.
    public required IReadOnlyList<MyClearanceItemDto> Clearance { get; init; }

    public DateTimeOffset? ExitInterviewScheduledAt { get; init; }

    // Who they are meeting. The name, so they know who to expect.
    public string? ExitInterviewerName { get; init; }

    // That it happened, never what was said.
    public DateTimeOffset? ExitInterviewCompletedAt { get; init; }

    public DateTimeOffset? ExitDocumentsGeneratedAt { get; init; }

    public DateTimeOffset? SystemAccessRevokedAt { get; init; }

    public required DateTimeOffset InitiatedAt { get; init; }

    public DateTimeOffset? CompletedAt { get; init; }
}

// One line of the leaver's own checklist. No CompletedByUserId and no notes: who in IT
// ticked the laptop off, and what they wrote about it, is the company's record.
public sealed record MyClearanceItemDto
{
    public required Guid Id { get; init; }

    public required string Label { get; init; }

    public required string Department { get; init; }

    public required int Sequence { get; init; }

    public required bool Completed { get; init; }

    public DateTimeOffset? CompletedAt { get; init; }
}

public sealed record ClearanceItemDto
{
    public required Guid Id { get; init; }

    public required string Label { get; init; }

    public required string Department { get; init; }

    public required int Sequence { get; init; }

    public required bool Completed { get; init; }

    public DateTimeOffset? CompletedAt { get; init; }

    public Guid? CompletedByUserId { get; init; }

    public string? Notes { get; init; }
}

public sealed record OffboardingStatsDto
{
    public required int Total { get; init; }

    public required int Pending { get; init; }

    public required int InProgress { get; init; }

    public required int Completed { get; init; }

    // Live exits with clearance still outstanding — the number HR chases.
    public required int ClearancePending { get; init; }
}
