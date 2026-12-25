using Motee.Application.Approvals;
using Motee.Application.Onboarding;
using Motee.Domain.Approvals;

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
internal sealed class OnboardingApprovalObserver(IOnboardingCompletion completion)
    : IApprovalObserver
{
    public string SubjectType => OnboardingSubject.Type;

    public async Task OnSettledAsync(
        ApprovalDto approval,
        CancellationToken cancellationToken = default)
    {
        // Rejected and returned decisions are deliberately ignored. A returned pack goes
        // back to the joiner as a draft, which the engine's own notification covers, and
        // neither is a reason to touch the stage.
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
