using Microsoft.EntityFrameworkCore;
using Motee.Application.Approvals;
using Motee.Domain.Approvals;
using Motee.Domain.Expenses;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Expenses;

// Keeps a claim's status in step with the chain deciding it.
//
// The lifecycle says approving and rejecting "belong to the approval engine — the claim
// follows the chain rather than deciding for itself", and nothing was making it follow.
// Every claim stayed Submitted however its chain settled: never Approved, so finance
// could never mark it paid, and never Rejected, so a refusal reached the filer as
// silence. Reimburse is the one move left to a person, because paying is a thing
// somebody does rather than a decision somebody takes.
internal sealed class ExpenseApprovalObserver(
    MoteeDbContext dbContext,
    ExpenseNotices notices,
    TimeProvider timeProvider) : IApprovalObserver
{
    // The same string ExpenseClaimService passes to StartAsync. A constant on both sides
    // rather than a literal, so the two cannot drift apart and leave decisions reaching
    // nobody.
    public string SubjectType => ExpenseSubject.Type;

    public async Task OnSettledAsync(
        ApprovalDto approval,
        CancellationToken cancellationToken = default)
    {
        ExpenseClaim? claim = await dbContext.ExpenseClaims
            .FirstOrDefaultAsync(candidate => candidate.Id == approval.SubjectId, cancellationToken);

        // Another tenant's claim, or one already deleted. Not an error: the engine
        // notifies on subject type, and a mismatch here means there is simply nothing of
        // ours to update.
        if (claim is null)
        {
            return;
        }

        // Only a claim that is still out for review. A withdrawn or returned claim is a
        // draft again and the module cancelled its chain on the way out; a decision
        // arriving afterwards must not drag it back out of the filer's hands.
        if (claim.Status != ExpenseStatus.Submitted)
        {
            return;
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        ExpenseDecision decision;

        switch (approval.Status)
        {
            // No decided-on stamp of its own: the claim deliberately keeps no copy of
            // where the review stands, and the dates and the approver's words are read
            // off the chain, which is the one place they cannot disagree.
            case ApprovalStatus.Approved:
                claim.Status = ExpenseStatus.Approved;
                decision = ExpenseDecision.Approved;
                break;

            case ApprovalStatus.Rejected:
                claim.Status = ExpenseStatus.Rejected;
                decision = ExpenseDecision.Rejected;
                break;

            // A chain sent back for changes puts the claim back in front of the person
            // who filed it — the same place ReturnAsync leaves it, flagged for the same
            // reason, so both routes to "fix this and send it again" read alike.
            case ApprovalStatus.Returned:
                claim.Status = ExpenseStatus.Draft;
                claim.Returned = true;
                claim.ReturnedReason = Decision(approval)
                    ?? "Sent back for changes.";
                claim.SubmittedAt = null;
                decision = ExpenseDecision.Returned;
                break;

            // Draft and InProgress mean nobody has finished deciding. Cancelled is ours:
            // the module cancels the chain when a claim is withdrawn or returned, and
            // acting on it here would undo the move that caused it.
            default:
                return;
        }

        claim.UpdatedAt = now;

        await dbContext.SaveChangesAsync(cancellationToken);

        // The filer, who until now heard nothing at either end: the engine told the
        // approver there was something to decide, this class moved the claim when they
        // decided it, and the person owed the money was never in the conversation.
        //
        // The approver's own words travel with a rejection or a return, because that is
        // what the filer is entitled to be told — and for a return it is the only thing
        // that says what to change.
        await notices.OnDecidedAsync(claim, decision, Decision(approval), cancellationToken);
    }

    // The approver's own words, which is what the filer is entitled to be told. The step
    // that settled it: a rejection or a return ends the chain at whichever step said so,
    // an approval at the last one, so both are simply the newest decision.
    private static string? Decision(ApprovalDto approval)
    {
        string? note = approval.Steps
            .Where(step => step.DecidedAt is not null
                && step.Status is ApprovalStepStatus.Rejected or ApprovalStepStatus.Returned)
            .OrderByDescending(step => step.DecidedAt)
            .ThenByDescending(step => step.Sequence)
            .Select(step => step.Note)
            .FirstOrDefault();

        return string.IsNullOrWhiteSpace(note) ? null : note.Trim();
    }
}

public static class ExpenseSubject
{
    // Stored on every approval instance raised against a claim. Changing it would orphan
    // the chains already running.
    public const string Type = "expense_claim";
}
