using Microsoft.EntityFrameworkCore;
using Motee.Application.Approvals;
using Motee.Domain.Approvals;
using Motee.Domain.Offboarding;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Offboarding;

// Keeps an exit in step with the chain deciding it.
//
// Without this the chain was a screen full of settings that nothing read: the module's
// own approve and disapprove endpoints moved the record directly, and an exit whose chain
// had already been answered sat Pending for ever waiting for somebody to press a button
// the frontend had hidden.
internal sealed class OffboardingApprovalObserver(
    MoteeDbContext dbContext,
    ExitWorkflow exitWorkflow,
    TimeProvider timeProvider) : IApprovalObserver
{
    // The same string OffboardingService passes to StartAsync. A constant on both sides
    // rather than a literal, so the two cannot drift apart and leave decisions reaching
    // nobody.
    public string SubjectType => OffboardingSubject.Type;

    public async Task OnSettledAsync(
        ApprovalDto approval,
        CancellationToken cancellationToken = default)
    {
        OffboardingRecord? record = await dbContext.OffboardingRecords
            .FirstOrDefaultAsync(
                candidate => candidate.Id == approval.SubjectId, cancellationToken);

        // Another tenant's exit, or one already deleted. Not an error: the engine
        // notifies on subject type, and a mismatch here means there is simply nothing of
        // ours to update.
        if (record is null)
        {
            return;
        }

        OffboardingAction? action = approval.Status switch
        {
            ApprovalStatus.Approved => OffboardingAction.Approve,
            ApprovalStatus.Rejected => OffboardingAction.Disapprove,

            // Draft, InProgress and Returned all mean nobody has finished deciding. A
            // returned exit goes back to HR to amend, which the engine's own notification
            // covers, and is not a reason to touch the record.
            //
            // Cancelled is ours: the module cancels the chain when an exit is withdrawn
            // or deleted, and acting on it here would disapprove a record that has
            // already moved on, or one that no longer exists.
            _ => null,
        };

        if (action is not OffboardingAction.Approve and not OffboardingAction.Disapprove)
        {
            return;
        }

        // Measured against the lifecycle rather than assumed. A chain that settles after
        // HR has already taken the record somewhere else — completed, withdrawn — must
        // not drag it backwards, and the lifecycle is the one place that says which moves
        // are legitimate.
        if (OffboardingLifecycle.Next(record.Status, action.Value) is not OffboardingStatus next)
        {
            return;
        }

        record.Status = next;
        record.UpdatedAt = timeProvider.GetUtcNow();
        record.DecidedAt = approval.Steps
            .Where(step => step.DecidedAt is not null)
            .Max(step => step.DecidedAt) ?? record.UpdatedAt;

        // Who actually answered, not whoever happened to be making the request that
        // settled the chain — on a role step those are different people.
        record.DecidedByUserId =
            Decider(approval) is ApprovalStepDto decider
                ? decider.DecidedByUserId ?? decider.ResolvedUserId
                : null;

        // The approver's own words, which is what the leaver is entitled to be told. On
        // an approval there is usually nothing to say, and an empty reason is better than
        // one invented here.
        record.DecisionReason = Trimmed(Decider(approval)?.Note);

        // A chain that turns an exit down leaves the person in post, and their own row
        // has to say so — the module's own disapprove path does the same. Access is
        // never cut while a chain is still deciding, so there is nothing to reopen.
        if (action == OffboardingAction.Disapprove)
        {
            OffboardingLifecycle.BackInPost(
                await dbContext.Employees.FirstOrDefaultAsync(
                    candidate => candidate.Id == record.EmployeeId, cancellationToken),
                record.UpdatedAt);
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        // Saved first, so a workflow run cannot exist against a decision that failed to
        // land. The same call the module's own approve path makes.
        if (action == OffboardingAction.Approve)
        {
            await exitWorkflow.FireAsync(record, cancellationToken);
        }
    }

    // The step that settled it: the last one anybody answered. A rejection ends the chain
    // at whichever step refused, and an approval ends it at the last required step, so
    // both are the newest decision rather than a fixed position.
    private static ApprovalStepDto? Decider(ApprovalDto approval) =>
        approval.Steps
            .Where(step => step.DecidedAt is not null
                && step.Status is ApprovalStepStatus.Approved or ApprovalStepStatus.Rejected)
            .OrderByDescending(step => step.DecidedAt)
            .ThenByDescending(step => step.Sequence)
            .FirstOrDefault();

    private static string? Trimmed(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

public static class OffboardingSubject
{
    // Stored on every approval instance raised against an exit. Changing it would orphan
    // the chains already running.
    public const string Type = "offboarding";
}
