using Microsoft.EntityFrameworkCore;
using Motee.Application.Approvals;
using Motee.Domain.Compensation;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Compensation;

// Keeps a salary change in step with the chain deciding it.
//
// The change is written before the chain starts and carries PendingApproval until
// somebody decides. Nothing else flips that status: the module has no approve or
// reject endpoint of its own, deliberately, so there is exactly one path by which a
// salary becomes real and it runs through the approval engine.
internal sealed class SalaryApprovalObserver(
    MoteeDbContext dbContext,
    TimeProvider timeProvider) : IApprovalObserver
{
    public string SubjectType => Domain.Compensation.Compensation.SubjectType;

    public async Task OnSettledAsync(
        ApprovalDto approval,
        CancellationToken cancellationToken = default)
    {
        SalaryChange? change = await dbContext.SalaryChanges
            .FirstOrDefaultAsync(
                candidate => candidate.Id == approval.SubjectId, cancellationToken);

        // Another tenant's change, or one already deleted. Not an error: the engine
        // notifies on subject type, and a mismatch here means there is simply nothing
        // of ours to update.
        if (change is null)
        {
            return;
        }

        SalaryChangeStatus settled =
            Domain.Compensation.Compensation.StatusFor(approval.Status);

        // Still in flight — an intermediate step approved, or returned for changes.
        if (settled == SalaryChangeStatus.PendingApproval || change.Status == settled)
        {
            return;
        }

        // A withdrawn change stays withdrawn. WithdrawAsync cancels the chain, which
        // settles the instance and calls straight back in here; without this the
        // cancellation would overwrite the withdrawal with itself, and a late decision
        // on an abandoned chain would resurrect a request nobody believes in.
        if (change.Status != SalaryChangeStatus.PendingApproval)
        {
            return;
        }

        change.Status = settled;
        change.DecidedAt = timeProvider.GetUtcNow();
        change.UpdatedAt = change.DecidedAt.Value;

        // Whoever acted last. Read off the step that settled it rather than from the
        // instance, which carries no decider of its own.
        //
        // Null for a role step, which is a queue: the engine resolves it to the level
        // rather than to a person, and the one who clicked is in the history. Left
        // null rather than guessed, because naming the wrong approver on a pay
        // decision is worse than naming none.
        change.DecidedByUserId = approval.Steps
            .Where(step => step.DecidedAt is not null)
            .OrderByDescending(step => step.DecidedAt)
            .Select(step => step.ResolvedUserId)
            .FirstOrDefault() ?? change.DecidedByUserId;

        await dbContext.SaveChangesAsync(cancellationToken);
    }
}
