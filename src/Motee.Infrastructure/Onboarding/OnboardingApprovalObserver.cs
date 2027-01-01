using Microsoft.EntityFrameworkCore;
using Motee.Application.Approvals;
using Motee.Application.Onboarding;
using Motee.Domain.Approvals;
using Motee.Domain.Onboarding;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Onboarding;

// Finishes a joiner's onboarding when the chain reviewing their pack approves it.
//
// Without this the approver's decision changed nothing anybody could see: the review
// read Approved and the record sat where it was until somebody opened it and pressed
// complete. On a busy week nobody does, so a joiner who had done everything asked of
// them stayed on the pipeline looking unfinished.
//
// Only the last gate completes the record, and this is only one of three — a pack
// approved while required tasks are still open stays open, and the task that settles
// them completes it instead.
internal sealed class OnboardingApprovalObserver(
    IOnboardingCompletion completion,
    MoteeDbContext dbContext,
    TimeProvider timeProvider) : IApprovalObserver
{
    public string SubjectType => OnboardingSubject.Type;

    public async Task OnSettledAsync(
        ApprovalDto approval,
        CancellationToken cancellationToken = default)
    {
        // A returned pack goes back to the joiner as a draft. The observer used to say
        // so and do nothing about it: OnboardingLifecycle.OnReturned existed and was
        // never called, so the record stayed Submitted, CanSubmit refused it, and the
        // only route to the form was the one-time invitation link - which accepting had
        // already consumed. The joiner got 409 and rang HR.
        //
        // Rejected is left where it is. That is a decision not to take somebody on,
        // not a request for corrections, and reopening the form would invite them to
        // fill it in again.
        if (approval.Status == ApprovalStatus.Returned)
        {
            OnboardingRecord? record = await dbContext.OnboardingRecords
                .FirstOrDefaultAsync(
                    item => item.Id == approval.SubjectId, cancellationToken);

            if (record is not null)
            {
                record.Submission = OnboardingLifecycle.OnReturned();

                // The declaration goes with it. It was signed against what was filed
                // then, and a signature standing over edits made afterwards is not a
                // declaration anybody made.
                record.Declaration = null;
                record.SubmittedAt = null;
                record.UpdatedAt = timeProvider.GetUtcNow();

                await dbContext.SaveChangesAsync(cancellationToken);
            }

            return;
        }

        // Nothing else moves the stage. A rejection is not a reason to touch it.
        if (approval.Status != ApprovalStatus.Approved)
        {
            return;
        }

        await completion.TryCompleteAsync(approval.SubjectId, cancellationToken);
    }
}

public static class OnboardingSubject
{
    // Stored on every approval instance raised against a joiner's pack. Changing it
    // would orphan the chains already running.
    public const string Type = "onboarding";
}
