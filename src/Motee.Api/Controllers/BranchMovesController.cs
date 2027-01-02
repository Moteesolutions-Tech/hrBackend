using Asp.Versioning;
using Microsoft.AspNetCore.Mvc;
using Motee.Api.Authorization;
using Motee.Api.Contracts;
using Motee.Api.Http;
using Motee.Application.Organisation;
using Motee.Domain.Authorization;

namespace Motee.Api.Controllers;

// Where somebody works, and the chain that changes it.
//
// Gated on organization.employees rather than a key of its own: a branch posting is a
// fact about the employee record, and anybody who may read or edit that record is the
// same person who reads and raises these.
//
// There is no approve or reject endpoint here, which is the point. An employee's branch
// changes along exactly one path — the chain, then the effective date — so the answer to
// "who moved them" is always the chain's history.
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/employees/{employeeId:guid}/branch-moves")]
public class BranchMovesController(IBranchMoveService moves) : ApiControllerBase
{
    private const string Module = "organization.employees";

    private const string NotReachable = "That employee was not found.";

    // The whole posting history, oldest first. Somebody reading their own record gets
    // approved moves only.
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<BranchMoveDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> List(
        Guid employeeId,
        CancellationToken cancellationToken) =>
        await moves.ForAsync(employeeId, Caller(), cancellationToken)
            is IReadOnlyList<BranchMoveDto> history
            ? Ok(history)
            : Failure<IReadOnlyList<BranchMoveDto>>(MoteeStatusCodes.NotFound, NotReachable);

    // Starts the chain. Nobody moves until it is approved and the effective date arrives —
    // two separate things, and a transfer agreed in advance is the ordinary case.
    [HttpPost]
    [ProducesResponseType<BranchMoveDto>(StatusCodes.Status201Created)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> RequestMove(
        Guid employeeId,
        BranchMoveRequest request,
        CancellationToken cancellationToken)
    {
        BranchMoveResult result = await moves.RequestAsync(
            employeeId, request, Caller(), cancellationToken);

        return result.Succeeded
            ? CreatedEnvelope(result.Move!, "Branch move sent for approval.")
            // The approval engine's own sentence when it sent one: it names the
            // requirement that was not met, which the category cannot.
            : Failure<BranchMoveDto>(
                StatusFor(result.Outcome),
                result.FailureReason ?? MessageFor(result.Outcome));
    }

    [HttpPost("{moveId:guid}/withdraw")]
    [ProducesResponseType<BranchMoveDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Withdraw(
        Guid employeeId,
        Guid moveId,
        CancellationToken cancellationToken)
    {
        BranchMoveResult result = await moves.WithdrawAsync(
            employeeId, moveId, Caller(), cancellationToken);

        return result.Succeeded
            ? Ok(result.Move!, "Branch move withdrawn.")
            // The approval engine's own sentence when it sent one: it names the
            // requirement that was not met, which the category cannot.
            : Failure<BranchMoveDto>(
                StatusFor(result.Outcome),
                result.FailureReason ?? MessageFor(result.Outcome));
    }

    private static string StatusFor(BranchMoveOutcome outcome) => outcome switch
    {
        BranchMoveOutcome.NoEmployeeRecord
            or BranchMoveOutcome.NotFound
            or BranchMoveOutcome.BranchNotFound
            or BranchMoveOutcome.ManagerNotFound => MoteeStatusCodes.NotFound,

        // Not a bad request: the request is fine and the record is not ready for it.
        BranchMoveOutcome.AlreadyPending
            or BranchMoveOutcome.NotPending
            or BranchMoveOutcome.NoCurrentBranch => MoteeStatusCodes.Conflict,

        BranchMoveOutcome.SignatureRequired => MoteeStatusCodes.SignatureRequired,

        _ => MoteeStatusCodes.InvalidRequest,
    };

    private static string MessageFor(BranchMoveOutcome outcome) => outcome switch
    {
        BranchMoveOutcome.NoEmployeeRecord => NotReachable,

        BranchMoveOutcome.NotFound => "That branch move was not found.",

        BranchMoveOutcome.AlreadyPending =>
            "A branch move for this employee is already waiting for a decision.",

        BranchMoveOutcome.NotPending =>
            "That branch move has already been decided and cannot be withdrawn.",

        BranchMoveOutcome.ReasonRequired => "A branch move needs a reason.",

        BranchMoveOutcome.BranchNotFound => "That branch was not found.",

        BranchMoveOutcome.SameBranch => "They are already in this branch.",

        BranchMoveOutcome.NoCurrentBranch =>
            "This employee has no branch yet. Set their first posting on their profile, "
            + "then they can be moved from it.",

        BranchMoveOutcome.ManagerNotFound => "That manager was not found.",

        BranchMoveOutcome.ManagerIsSelf => "Somebody cannot report to themselves.",

        BranchMoveOutcome.EffectiveBeforeCurrent =>
            "A move cannot start before the posting it replaces.",

        BranchMoveOutcome.NoApprovalChain =>
            "No approval chain is set up for branch moves, so there is nobody to decide "
            + "this one.",

        BranchMoveOutcome.SignatureRequired =>
            "This branch move has to be signed before it can be sent for approval.",

        _ => "That branch move could not be recorded.",
    };
}
