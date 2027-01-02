using Motee.Domain.Authorization;
using Motee.Domain.Organisation;

namespace Motee.Application.Organisation;

public enum BranchMoveOutcome
{
    Succeeded,

    // The employee does not exist, or is out of this viewer's reach. One answer to both,
    // because telling somebody an id is real but none of their business is itself a fact
    // about the directory.
    NoEmployeeRecord,

    NotFound,

    // One move at a time. A second request while the first is still with an approver
    // would leave the record with two live chains and no answer to where they are going.
    AlreadyPending,

    NotPending,

    // A move with no reason given. Required because this is the one field the approver
    // has that is not a fact already on the record.
    ReasonRequired,

    BranchNotFound,

    // Moving somebody to the branch they are already in. Nothing to approve, and the
    // history would read as a transfer that went nowhere.
    SameBranch,

    // A transfer raised against somebody who has no branch yet. Their first posting is
    // set on their profile — there is nothing to move them from, and nobody to ask.
    NoCurrentBranch,

    ManagerNotFound,

    // Somebody set as their own manager, which is a reporting line with no end.
    ManagerIsSelf,

    // A move dated before the posting it replaces. The history would then disagree with
    // itself: two approved moves, and the older one the one in force.
    EffectiveBeforeCurrent,

    // Nobody is configured to decide it. Refused rather than left standing: a move stuck
    // pending with no approver reads on the record as a transfer in progress that no one
    // can finish, and it blocks the next one.
    NoApprovalChain,

    // The transfer chain asks the person requesting the move to sign a declaration and
    // none was sent. Split out of NoApprovalChain, which it used to be reported as: that
    // sent somebody to configure a chain they already had, when what was missing was a
    // signature they could have given on the spot.
    SignatureRequired,
}

public sealed record BranchMoveDto
{
    public required Guid Id { get; init; }

    public required BranchMoveKind Kind { get; init; }

    public Guid? FromBranchId { get; init; }

    public string? FromBranchName { get; init; }

    public required Guid ToBranchId { get; init; }

    public required string ToBranchName { get; init; }

    public string? FromJobTitle { get; init; }

    public string? ToJobTitle { get; init; }

    public Guid? FromManagerId { get; init; }

    public Guid? ToManagerId { get; init; }

    public required DateOnly EffectiveDate { get; init; }

    public string? Reason { get; init; }

    public required BranchMoveStatus Status { get; init; }

    public Guid? RequestedByUserId { get; init; }

    // Resolved at read time rather than snapshotted, so somebody who changes their name
    // is not two different people across one employee's history.
    public string? RequestedByName { get; init; }

    public DateTimeOffset? RequestedAt { get; init; }

    public string? DecidedByName { get; init; }

    public DateTimeOffset? DecidedAt { get; init; }

    public Guid? ApprovalInstanceId { get; init; }
}

public sealed record BranchMoveRequest
{
    public required Guid ToBranchId { get; init; }

    public required DateOnly EffectiveDate { get; init; }

    public required string Reason { get; init; }

    // Left out when it stays the same, which is what the form sends: a transfer that
    // does not change the job is the common case, and a title echoed back unchanged
    // would make every move look like a promotion on the approver's screen.
    public string? NewJobTitle { get; init; }

    public Guid? NewManagerId { get; init; }

    // Whoever is requesting the move, signing it, where the chain asks for one. An
    // uploaded ApprovalSignature file, as POST /approvals takes, and required only by
    // the chain rather than by this request.
    public Guid? SignatureFileId { get; init; }
}

public sealed record BranchMoveResult
{
    public required BranchMoveOutcome Outcome { get; init; }

    public BranchMoveDto? Move { get; init; }

    // Why it was refused, when the approval engine knows something the outcome alone
    // cannot say. Not the business reason for the move — that is on the request and on
    // BranchMoveDto, and this one only ever appears on a failure.
    public string? FailureReason { get; init; }

    public bool Succeeded => Outcome == BranchMoveOutcome.Succeeded;

    public static BranchMoveResult Failed(
        BranchMoveOutcome outcome,
        string? failureReason = null) =>
        new() { Outcome = outcome, FailureReason = failureReason };

    public static BranchMoveResult Ok(BranchMoveDto move) =>
        new() { Outcome = BranchMoveOutcome.Succeeded, Move = move };
}

// Where somebody works, as a history.
//
// The branch in force is on the employee record, because that is what the rest of the
// product reads. This is the account of how it got there: the posting they were hired
// into, every transfer with its decision, and the one still being decided.
public interface IBranchMoveService
{
    // Null when this viewer may not see that person — the same answer as an employee who
    // does not exist. An employee reading their own record gets approved moves only:
    // they should not learn from this screen that a transfer was asked for on their
    // behalf and refused.
    Task<IReadOnlyList<BranchMoveDto>?> ForAsync(
        Guid employeeId,
        Viewer viewer,
        CancellationToken cancellationToken = default);

    Task<BranchMoveResult> RequestAsync(
        Guid employeeId,
        BranchMoveRequest request,
        Viewer viewer,
        CancellationToken cancellationToken = default);

    Task<BranchMoveResult> WithdrawAsync(
        Guid employeeId,
        Guid moveId,
        Viewer viewer,
        CancellationToken cancellationToken = default);

    // The posting somebody was hired into, written at intake. Not approved by anybody:
    // the offer said where they would work, and there is nobody left to ask.
    //
    // Does nothing when the employee has no branch, or already has a posting recorded —
    // both are ordinary, and neither is worth an error on an intake path.
    Task RecordInitialAsync(
        Guid employeeId,
        CancellationToken cancellationToken = default);

    // Writes every approved move whose date has arrived onto the employee record. Run
    // per tenant, in the tenant's own day, because the whole question is which day it is
    // there. Returns how many were applied.
    Task<int> ApplyDueAsync(DateOnly today, CancellationToken cancellationToken = default);
}
