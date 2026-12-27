using Microsoft.EntityFrameworkCore;
using Motee.Application.Approvals;
using Motee.Domain.Organisation;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Organisation;

// Keeps a branch move in step with the chain deciding it.
//
// Settling the chain does not move anybody. It only records the decision; the employee
// record is written by the sweep once the effective date arrives in the company's own
// day, which for a transfer agreed in advance is weeks later. A move whose date has
// already passed is picked up by the next hourly pass rather than applied here, so there
// is exactly one piece of code that moves an employee between branches.
internal sealed class BranchMoveApprovalObserver(
    MoteeDbContext dbContext,
    TimeProvider timeProvider) : IApprovalObserver
{
    public string SubjectType => BranchMoves.SubjectType;

    public async Task OnSettledAsync(
        ApprovalDto approval,
        CancellationToken cancellationToken = default)
    {
        BranchMove? move = await dbContext.BranchMoves
            .FirstOrDefaultAsync(
                candidate => candidate.Id == approval.SubjectId, cancellationToken);

        // Another tenant's move, or one already deleted. Not an error: the engine
        // notifies on subject type, and a mismatch here means there is simply nothing of
        // ours to update.
        if (move is null)
        {
            return;
        }

        BranchMoveStatus settled = BranchMoves.StatusFor(approval.Status);

        // Still in flight — an intermediate step approved, or returned for changes.
        if (settled == BranchMoveStatus.PendingApproval || move.Status == settled)
        {
            return;
        }

        // A withdrawn move stays withdrawn. WithdrawAsync cancels the chain, which settles
        // the instance and calls straight back in here; without this the cancellation
        // would overwrite the withdrawal with itself, and a late decision on an abandoned
        // chain would resurrect a transfer nobody believes in.
        if (move.Status != BranchMoveStatus.PendingApproval)
        {
            return;
        }

        move.Status = settled;
        move.DecidedAt = timeProvider.GetUtcNow();
        move.UpdatedAt = move.DecidedAt.Value;

        // Whoever acted last, read off the step that settled it rather than from the
        // instance, which carries no decider of its own. Null for a role step, which is a
        // queue the engine resolves to a level rather than to a person — left null rather
        // than guessed.
        move.DecidedByUserId = approval.Steps
            .Where(step => step.DecidedAt is not null)
            .OrderByDescending(step => step.DecidedAt)
            .Select(step => step.ResolvedUserId)
            .FirstOrDefault() ?? move.DecidedByUserId;

        await dbContext.SaveChangesAsync(cancellationToken);
    }
}
