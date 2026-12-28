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

    Task<OffboardingOutcome> DeleteAsync(Guid id, CancellationToken cancellationToken = default);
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

    public ExitReason? ExitReason { get; init; }

    public string? Search { get; init; }
}

public sealed record InitiateOffboardingRequest
{
    public required Guid EmployeeId { get; init; }

    public required ExitReason ExitReason { get; init; }

    public required DateOnly LastWorkingDate { get; init; }

    public string? Notes { get; init; }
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

    public bool Succeeded => Outcome == OffboardingOutcome.Succeeded;

    public static OffboardingResult Failed(OffboardingOutcome outcome) => new() { Outcome = outcome };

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

    public required DateTimeOffset InitiatedAt { get; init; }

    // Which version of this row you are looking at. On the list as well as the single
    // read, because the exit form opens from a register row without loading the record
    // again. Opaque: compare it, do not read it.
    public string? RowVersion { get; init; }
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
