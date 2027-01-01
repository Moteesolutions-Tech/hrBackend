using Motee.Domain.Approvals;

namespace Motee.Application.Approvals;

// Turns "the line manager" into a person, for one subject.
//
// Separate from the approval service because it is the piece most likely to grow: phase
// 2 adds ROLE:{id}, phase 3 adds on-leave fallbacks, and neither should mean opening the
// file that decides what a rejection does.
public interface IApproverResolution
{
    // required says whether the chain insists on this step. It changes who is looked for,
    // not just what happens when nobody is found: the owner stands in for a step the
    // chain cannot do without, and a step the chain marked optional is left to be
    // skipped. Handing an optional step to the owner was how a new company ended up with
    // the owner approving every holiday — the step was marked skippable and never got
    // skipped.
    // fallback is the step's answer to "what if whoever this lands on is away", which is
    // asked only of a step that landed on a named person: a role step lands on a queue,
    // and a queue does not go on holiday.
    Task<ResolvedApprover> ResolveAsync(
        ApproverResolver resolver,
        Guid? subjectEmployeeId,
        Guid? roleId = null,
        bool required = true,
        StepFallback? fallback = null,
        CancellationToken cancellationToken = default);

    // Whether this user may act on a step answered by a role. Asked at decision time
    // rather than at submission, because that is the point the answer has to be true —
    // somebody who joined HR this morning should be able to clear this morning's queue.
    //
    // subjectEmployeeId is who the request is about, and it is excluded from the queue:
    // holding the level does not make you the second pair of eyes on your own request.
    Task<bool> HoldsRoleAsync(
        Guid userId,
        Guid roleId,
        Guid? subjectEmployeeId = null,
        CancellationToken cancellationToken = default);

    // Everyone who could act on a role step right now, the subject of the request left
    // out, and the owner standing in where that leaves nobody.
    //
    // Exposed because "how many people can act on this" is a different question from "may
    // this person act", and the engine needs it: a step only one person can answer, when
    // that person has already approved an earlier one, is a step there is nothing left to
    // ask about.
    Task<IReadOnlyList<Guid>> HoldersAsync(
        Guid roleId,
        Guid? subjectEmployeeId = null,
        CancellationToken cancellationToken = default);

    // Whether this person may decide a step on a request about themselves, because there
    // is genuinely nobody else.
    //
    // The narrow exception to "nobody approves their own". A one-person company has an
    // owner and no second pair of eyes anywhere, and refusing them their own expense
    // claim leaves the company unable to approve anything at all. It answers true only
    // for the active owner, and for a role step only when no eligible holder but them
    // exists — so an owner who shares a level with somebody still has to ask them.
    Task<bool> IsLastResortAsync(
        Guid userId,
        Guid? roleId,
        CancellationToken cancellationToken = default);

    // Whether this account can still act at this company at all.
    //
    // Asked of a step that already landed on a named person, because that is the one
    // kind of step re-resolution otherwise leaves alone. A role step needs no such
    // question — its holders are read fresh on every decision, so somebody who leaves
    // drops out of it by itself — but a named approver stays named after they have gone.
    Task<bool> CanStillActAsync(
        Guid userId,
        CancellationToken cancellationToken = default);
}

// Who a step landed on, or why it landed on nobody.
//
// "Nobody" is a real answer and has to be carried rather than thrown: an employee with no
// manager recorded is ordinary, and the chain has to decide what to do about it based on
// whether the step was required.
public sealed record ResolvedApprover
{
    public Guid? EmployeeId { get; init; }

    // The account that can actually act. An employee without one cannot approve
    // anything, so a step resolved to them is unactionable even though somebody was
    // found — which is a different problem from finding nobody, and says so.
    public Guid? UserId { get; init; }

    public string? Name { get; init; }

    // Set instead of UserId when a role answers the step. The two are mutually
    // exclusive: a step lands either on one person or on a queue, never on both.
    public Guid? RoleId { get; init; }

    // Set when a delegation redirected this away from whoever it first resolved to. The
    // person above is the delegate; this says who it would have been.
    public StepDelegation? Delegation { get; init; }

    public required bool Found { get; init; }

    // Why not, in words a person can act on: "no manager is recorded for this employee".
    // Written into the step so an approval stuck at a skip explains itself without
    // anyone reading code.
    public string? Reason { get; init; }

    public static ResolvedApprover To(Guid employeeId, Guid? userId, string name) => new()
    {
        Found = true,
        EmployeeId = employeeId,
        UserId = userId,
        Name = name,
    };

    // An account with no employee record behind it — the company owner, standing in
    // for a position nobody fills. Deciding a step reads the account, so this is
    // enough to act on; it is the employee half that does not exist.
    public static ResolvedApprover ToUser(Guid userId, string name) => new()
    {
        Found = true,
        UserId = userId,
        Name = name,
    };

    // A queue rather than a person. Name is the access level's, so a screen can say
    // "with HR Admin" the same way it says "with Ada Okafor".
    public static ResolvedApprover ToRole(Guid roleId, string name) => new()
    {
        Found = true,
        RoleId = roleId,
        Name = name,
    };

    public static ResolvedApprover Nobody(string reason) => new()
    {
        Found = false,
        Reason = reason,
    };
}
