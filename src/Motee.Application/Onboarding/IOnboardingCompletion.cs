namespace Motee.Application.Onboarding;

// Completing a joiner's onboarding when the last thing it was waiting for happens.
//
// Deliberately a separate, narrow interface rather than a method on IOnboardingService.
// The two callers that matter are the workflow run service, when a task settles, and the
// approval observer, when the review decides — and the run service is reached from
// onboarding, so onboarding asking it back would be a circle. This depends on nothing
// but the records themselves.
//
// It exists because of the acceptance criterion: approving the last required task
// completes the onboarding without a further click. Before, somebody had to notice, open
// the record and press a button — so a joiner who had finished everything stayed on the
// pipeline until a human swept it, which on a busy week is for ever.
public interface IOnboardingCompletion
{
    // Completes the record if all three gates pass, and does nothing at all otherwise.
    //
    // Idempotent and quiet: a record already completed, already closed early, or still
    // waiting on something comes back false. Callers fire this after an event that could
    // have been the last one, and none of them should have to know which.
    Task<bool> TryCompleteAsync(Guid recordId, CancellationToken cancellationToken = default);

    // For callers holding an employee rather than a record — submission comes in by
    // employee, because that is who the joiner is.
    Task<bool> TryCompleteForEmployeeAsync(
        Guid employeeId,
        CancellationToken cancellationToken = default);
}
