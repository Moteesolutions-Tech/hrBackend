using Microsoft.EntityFrameworkCore;
using Motee.Application.Approvals;
using Motee.Application.Workflows;
using Motee.Domain.Approvals;
using Motee.Domain.Recruitment;
using Motee.Domain.Workflows;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Recruitment;

// Keeps a vacancy's status in step with the chain signing off its role.
//
// Without this a submitted vacancy would sit at PendingApproval for ever, and since
// publishing refuses that state, approving the chain would change nothing anybody could
// see — the approver would click approve and the recruiter would still be unable to
// advertise the role.
internal sealed class VacancyApprovalObserver(
    MoteeDbContext dbContext,
    IWorkflowTrigger workflows,
    TimeProvider timeProvider) : IApprovalObserver
{
    // The same string VacancyService passes to StartAsync. A constant on both sides
    // rather than a literal, so the two cannot drift apart and leave decisions reaching
    // nobody.
    public string SubjectType => VacancySubject.Type;

    public async Task OnSettledAsync(
        ApprovalDto approval,
        CancellationToken cancellationToken = default)
    {
        Vacancy? vacancy = await dbContext.Vacancies
            .FirstOrDefaultAsync(
                candidate => candidate.Id == approval.SubjectId, cancellationToken);

        // Another tenant's vacancy, or one already deleted. Not an error: the engine
        // notifies on subject type, and a mismatch here means there is simply nothing of
        // ours to update.
        if (vacancy is null)
        {
            return;
        }

        // Only a vacancy still waiting is ours to move. One somebody has already
        // published, held or closed has moved on, and a late decision must not drag it
        // backwards — an approval arriving after a vacancy was filled would otherwise
        // reopen it for advertising.
        if (vacancy.Status != VacancyStatus.PendingApproval)
        {
            return;
        }

        VacancyStatus? settled = StatusFor(approval.Status);

        // Still in flight: an intermediate step approved, or returned for changes.
        if (settled is not VacancyStatus decided)
        {
            return;
        }

        vacancy.Status = decided;
        vacancy.UpdatedAt = timeProvider.GetUtcNow();

        await dbContext.SaveChangesAsync(cancellationToken);

        // Signed off, so the hiring work begins. The other two ways a vacancy reaches
        // Approved — conversion from an authorised workforce request, and a company with
        // no vacancy chain — are handled in VacancyService where they happen.
        if (decided == VacancyStatus.Approved)
        {
            await workflows.FireAsync(
                new FireWorkflowRequest
                {
                    On = WorkflowTriggerEvent.RecruitmentInitiated,
                    SubjectKind = RunSubjectKind.Vacancy,
                    SubjectId = vacancy.Id,
                    SubjectName = vacancy.PositionTitle,
                    DepartmentId = vacancy.DepartmentId,
                    EmploymentType = vacancy.EmploymentType,
                    Context = WorkflowFacts.For(vacancy.EmploymentType),
                },
                cancellationToken);
        }
    }

    // Refused sends it back to Draft rather than to a state of its own. The point of a
    // refusal here is that somebody rewrites the role and tries again, and a dedicated
    // "rejected" status would be a dead end nothing could leave — the chain's own
    // history is where the refusal and its reason are recorded.
    private static VacancyStatus? StatusFor(ApprovalStatus status) => status switch
    {
        ApprovalStatus.Approved => VacancyStatus.Approved,
        ApprovalStatus.Rejected => VacancyStatus.Draft,
        ApprovalStatus.Cancelled => VacancyStatus.Draft,
        _ => null,
    };
}

public static class VacancySubject
{
    // Stored on every approval instance raised against a vacancy, which is why it keeps
    // the old word even though the entity is being renamed to Vacancy. Changing this
    // string would orphan the chains already running against it.
    public const string Type = "job_requisition";
}
