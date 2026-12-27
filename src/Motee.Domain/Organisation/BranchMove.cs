using Motee.Domain.Approvals;
using Motee.Domain.Common;

namespace Motee.Domain.Organisation;

public enum BranchMoveKind
{
    // The branch they were hired into. Written at intake and never approved: there is
    // nobody to ask, because the offer said where they would work.
    Initial,

    Transfer,
}

public enum BranchMoveStatus
{
    PendingApproval,
    Approved,
    Rejected,

    // Taken back by whoever raised it. Distinct from rejected: nobody refused it.
    Withdrawn,
}

// One posting, or one move between postings.
//
// A history rather than a current branch — but unlike a salary, the branch in force is
// not derived from this list. Every screen in the product reads Employee.BranchId, so a
// move that has been approved and reached its date has to be written onto the employee
// row by something. That is the sweep, and AppliedAt is how it knows which rows it has
// already done.
//
// Keeping both is deliberate. The employee row answers "where are they now" for a
// hundred queries that have no business knowing this table exists; this table answers
// "how did they get there", which the employee row cannot, because it is overwritten.
public class BranchMove : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid EmployeeId { get; set; }

    public BranchMoveKind Kind { get; set; }

    // Where they were, copied in when the move is raised. Null on the initial posting —
    // there was nowhere before it.
    //
    // Stored rather than read back off the previous row, for the same reason a salary
    // change stores what it replaced: this is a statement about what happened, and a
    // later correction to an earlier row must not silently rewrite it.
    public Guid? FromBranchId { get; set; }

    public Guid ToBranchId { get; set; }

    // A transfer often comes with a new title and a new manager, and sometimes with
    // neither. Held as a from/to pair rather than a flag so the approver reads the
    // actual change rather than "job title: yes".
    public string? FromJobTitle { get; set; }

    public string? ToJobTitle { get; set; }

    public Guid? FromManagerId { get; set; }

    public Guid? ToManagerId { get; set; }

    public DateOnly EffectiveDate { get; set; }

    public string? Reason { get; set; }

    public BranchMoveStatus Status { get; set; }

    public Guid? RequestedByUserId { get; set; }

    public DateTimeOffset? RequestedAt { get; set; }

    public Guid? DecidedByUserId { get; set; }

    public DateTimeOffset? DecidedAt { get; set; }

    // The chain deciding it. Null for an initial posting, which has none.
    public Guid? ApprovalInstanceId { get; set; }

    // When the employee record was actually moved. Separate from DecidedAt because the
    // two are different days in the ordinary case: a transfer agreed in November to
    // start in January is approved once and applied twice as far away.
    //
    // Null on an approved move whose date has not come yet, which is exactly what the
    // sweep looks for. Once set it is never cleared, so a move cannot be applied twice.
    public DateTimeOffset? AppliedAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

public static class BranchMoves
{
    public const string SubjectType = "branch_move";

    // At most one undecided move per employee, enforced where a move is raised. Two
    // would leave the record with two live chains and no answer to which branch they
    // are going to.
    public static BranchMove? Pending(IEnumerable<BranchMove> moves) =>
        moves.FirstOrDefault(move => move.Status == BranchMoveStatus.PendingApproval);

    // Oldest first, which is how a posting history reads. Same-day moves fall back to
    // when they were asked for, so two corrections on one day keep their order.
    public static IReadOnlyList<BranchMove> Ordered(IEnumerable<BranchMove> moves) =>
        [.. moves
            .OrderBy(move => move.EffectiveDate)
            .ThenByDescending(move => move.Kind == BranchMoveKind.Initial)
            .ThenBy(move => move.RequestedAt ?? move.CreatedAt)];

    // What actually happened to their postings. Refused and withdrawn moves are left
    // out: an employee reading their own record should not find a transfer somebody
    // asked for on their behalf and was refused.
    public static IReadOnlyList<BranchMove> History(IEnumerable<BranchMove> moves) =>
        Ordered(moves.Where(move => move.Status == BranchMoveStatus.Approved));

    public static bool CanWithdraw(BranchMoveStatus status) =>
        status == BranchMoveStatus.PendingApproval;

    // Approved, dated today or earlier in the company's own zone, and not yet written
    // onto the employee. A move is applied on its date rather than on its decision, so
    // this is the question the sweep asks every hour.
    public static bool IsDue(BranchMove move, DateOnly today) =>
        move.Status == BranchMoveStatus.Approved
        && move.AppliedAt is null
        && move.EffectiveDate <= today;

    public static BranchMoveStatus StatusFor(ApprovalStatus status) => status switch
    {
        ApprovalStatus.Approved => BranchMoveStatus.Approved,
        ApprovalStatus.Rejected => BranchMoveStatus.Rejected,

        // A cancelled chain is a withdrawn request. The engine has one word for
        // "nobody is deciding this any more"; this module has two, and the one that
        // fits is the one that does not blame an approver.
        ApprovalStatus.Cancelled => BranchMoveStatus.Withdrawn,

        _ => BranchMoveStatus.PendingApproval,
    };
}
