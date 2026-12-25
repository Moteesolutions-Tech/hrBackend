using Microsoft.EntityFrameworkCore;
using Motee.Application.Audit;
using Motee.Application.Onboarding;
using Motee.Domain.Approvals;
using Motee.Domain.Audit;
using Motee.Domain.Employees;
using Motee.Domain.Onboarding;
using Motee.Domain.Workflows;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Onboarding;

internal sealed class OnboardingCompletion(
    MoteeDbContext dbContext,
    IAuditTrail audit,
    TimeProvider timeProvider) : IOnboardingCompletion
{
    public async Task<bool> TryCompleteForEmployeeAsync(
        Guid employeeId,
        CancellationToken cancellationToken = default)
    {
        Guid? recordId = await dbContext.OnboardingRecords
            .AsNoTracking()
            .Where(record => record.EmployeeId == employeeId)
            .Select(record => (Guid?)record.Id)
            .FirstOrDefaultAsync(cancellationToken);

        return recordId is Guid id && await TryCompleteAsync(id, cancellationToken);
    }

    public async Task<bool> TryCompleteAsync(
        Guid recordId,
        CancellationToken cancellationToken = default)
    {
        OnboardingRecord? record = await dbContext.OnboardingRecords
            .FirstOrDefaultAsync(item => item.Id == recordId, cancellationToken);

        // Nothing of ours: another tenant's record, or a run whose subject is not an
        // onboarding at all. Both reach this through callers that notify on kind, so
        // neither is an error.
        if (record is null || OnboardingLifecycle.IsFinal(record.Stage))
        {
            return false;
        }

        if (!OnboardingLifecycle.CanComplete(
                await GatesAsync(record, cancellationToken)))
        {
            return false;
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        record.Stage = OnboardingStage.Completed;
        record.CompletedAt = now;
        record.UpdatedAt = now;

        // Written because nobody pressed anything. The change-tracking trail records that
        // the row moved; this records why it moved with no actor behind it, which is the
        // question somebody asks when a record completes itself overnight.
        audit.Record(
            AuditAction.Approve,
            "onboarding",
            "Onboarding completed automatically: the pack, the review and every required "
                + "task are settled.",
            record.Id,
            nameof(OnboardingRecord));

        await dbContext.SaveChangesAsync(cancellationToken);

        return true;
    }

    // The same three questions the list asks, read for one record.
    //
    // The columns are listed twice — here and in the list projection — and the rule they
    // feed is not: both hand these facts to OnboardingLifecycle.Gates. The alternative
    // was one of them calling the other, which for a page of fifty means fifty round
    // trips, and the acceptance criterion for the list is that it is one.
    private async Task<OnboardingGates> GatesAsync(
        OnboardingRecord record,
        CancellationToken cancellationToken)
    {
        OnboardingMethod method = await dbContext.Employees
            .AsNoTracking()
            .Where(employee => employee.Id == record.EmployeeId)
            .Select(employee => employee.OnboardingMethod)
            .FirstOrDefaultAsync(cancellationToken);

        bool? reviewApproved = record.ApprovalInstanceId is Guid instanceId
            ? await dbContext.ApprovalInstances
                .AsNoTracking()
                .AnyAsync(
                    instance => instance.Id == instanceId
                        && instance.Status == ApprovalStatus.Approved,
                    cancellationToken)
            : null;

        return OnboardingLifecycle.Gates(
            record.Submission,
            method,
            reviewApproved,
            await OutstandingAsync(record.Id, cancellationToken));
    }

    // Required work on this record's run that is neither done nor ruled out. Required is
    // critical and high — see RunProgress.IsRequired — and the priorities are listed here
    // rather than asked one row at a time so the count stays a single statement.
    private async Task<int> OutstandingAsync(
        Guid recordId,
        CancellationToken cancellationToken) =>
        await dbContext.RunTasks
            .AsNoTracking()
            .CountAsync(
                task => dbContext.WorkflowRuns.Any(run =>
                        run.Id == task.RunId
                        && run.SubjectKind == RunSubjectKind.OnboardingRecord
                        && run.SubjectId == recordId
                        && run.CancelledAt == null)
                    && (task.Priority == WorkflowTaskPriority.Critical
                        || task.Priority == WorkflowTaskPriority.High)
                    && task.State != RunTaskState.Completed
                    && task.State != RunTaskState.Skipped,
                cancellationToken);
}
