using Microsoft.EntityFrameworkCore;
using Motee.Application.Approvals;
using Motee.Domain.Organisation;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Organisation;

// Keeps a branch move in step with the chain deciding it.
//
// Settling the chain records the decision. For a transfer agreed in advance the employee
// record is written by the sweep once the effective date arrives in the company's own
// day, which is weeks later.
//
// A move that is already due is applied here and now, through the same writer the sweep
// uses. It used to wait for the next hourly pass, so HR approved a transfer effective
// today and the employee stayed where they were for up to an hour - which reads as the
// approval having done nothing. Calling BranchMovePosting rather than repeating its loop
// keeps the rule that exactly one piece of code moves an employee between branches.
internal sealed class BranchMoveApprovalObserver(
    MoteeDbContext dbContext,
    BranchMovePosting posting,
    Common.TenantDay tenantDay,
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
        // instance, which carries no decider of its own.
        //
        // The decider, not the resolution. A role step resolves to an access level and
        // leaves ResolvedUserId null, and every seeded chain is role steps — so reading
        // the resolution left the register showing a decided move that nobody decided.
        move.DecidedByUserId = approval.Steps
            .Where(step => step.DecidedAt is not null)
            .OrderByDescending(step => step.DecidedAt)
            .ThenByDescending(step => step.Sequence)
            .Select(step => step.DecidedByUserId ?? step.ResolvedUserId)
            .FirstOrDefault() ?? move.DecidedByUserId;

        await dbContext.SaveChangesAsync(cancellationToken);

        // Saved first, because the writer reads Approved rows out of the database rather
        // than being handed this one.
        if (settled == BranchMoveStatus.Approved)
        {
            await posting.ApplyDueAsync(
                await tenantDay.TodayAsync(cancellationToken), cancellationToken);
        }
    }
}
