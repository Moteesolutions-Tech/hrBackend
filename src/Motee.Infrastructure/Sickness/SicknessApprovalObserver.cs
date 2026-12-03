using Microsoft.EntityFrameworkCore;
using Motee.Application.Approvals;
using Motee.Domain.Approvals;
using Motee.Domain.Sickness;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Sickness;

// Keeps a reported absence's status in step with the chain deciding it.
//
// Until this existed, the sickness approval chain HR could configure was a screen full
// of settings that nothing read: the module's own approve and reject endpoints flipped
// the status directly and the chain was never consulted. An absence would sit
// AwaitingApproval for ever while the chain it belonged to had already been decided.
internal sealed class SicknessApprovalObserver(
    MoteeDbContext dbContext,
    TimeProvider timeProvider) : IApprovalObserver
{
    // The same string SicknessService passes to StartAsync. A constant on both sides
    // rather than a literal, so the two cannot drift apart and leave decisions silently
    // reaching nobody.
    public string SubjectType => SicknessSubject.Type;

    public async Task OnSettledAsync(
        ApprovalDto approval,
        CancellationToken cancellationToken = default)
    {
        SicknessRecord? record = await dbContext.SicknessRecords
            .FirstOrDefaultAsync(
                candidate => candidate.Id == approval.SubjectId, cancellationToken);

        // Another tenant's absence, or one already deleted. Not an error: the engine
        // notifies on subject type, and a mismatch here means there is simply nothing
        // of ours to update.
        if (record is null)
        {
            return;
        }

        SicknessApprovalStatus settled = StatusFor(approval.Status);

        // Still in flight — an intermediate step approved, or returned for changes.
        if (settled == SicknessApprovalStatus.AwaitingApproval
            || record.ApprovalStatus == settled)
        {
            return;
        }

        // A cancelled absence stays cancelled. Somebody who logged an absence in error
        // and withdrew it has not un-withdrawn it, and letting a late decision overwrite
        // that would resurrect a record nobody believes in.
        if (record.ApprovalStatus == SicknessApprovalStatus.Cancelled)
        {
            return;
        }

        record.ApprovalStatus = settled;
        record.UpdatedAt = timeProvider.GetUtcNow();

        // Nobody owes a return-to-work for an absence that did not happen. The same rule
        // the module's own decide path applies, kept in step here because a chain
        // deciding it has to leave the record in the same shape.
        if (settled is SicknessApprovalStatus.Rejected or SicknessApprovalStatus.Cancelled)
        {
            record.RtwStatus = RtwStatus.NotDue;
        }

        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private static SicknessApprovalStatus StatusFor(ApprovalStatus status) => status switch
    {
        ApprovalStatus.Approved => SicknessApprovalStatus.Approved,
        ApprovalStatus.Rejected => SicknessApprovalStatus.Rejected,
        ApprovalStatus.Cancelled => SicknessApprovalStatus.Cancelled,

        // Draft, InProgress and Returned all mean nobody has finished deciding.
        _ => SicknessApprovalStatus.AwaitingApproval,
    };
}

public static class SicknessSubject
{
    public const string Type = "sickness_absence";
}
