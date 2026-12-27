using Microsoft.EntityFrameworkCore;
using Motee.Application.Workflows;
using Motee.Domain.Employees;
using Motee.Domain.Offboarding;
using Motee.Domain.Workflows;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Offboarding;

// Starts the company's own offboarding workflow when an exit is approved.
//
// It used to fire the moment a resignation was recorded, which meant a refused or
// withdrawn exit left a trail of clearance tasks behind it for somebody who was staying.
// Approval is the point at which the work is real.
//
// Shared because there are two routes to the same decision — the module's own approve
// button and the last step of an approval chain — and a workflow that started on only one
// of them would give companies with a chain no exit tasks at all.
internal sealed class ExitWorkflow(
    MoteeDbContext dbContext,
    IWorkflowTrigger workflows)
{
    public async Task FireAsync(
        OffboardingRecord record,
        CancellationToken cancellationToken = default)
    {
        Employee? employee = await dbContext.Employees
            .AsNoTracking()
            .FirstOrDefaultAsync(
                candidate => candidate.Id == record.EmployeeId, cancellationToken);

        // The subject of the run is the employee, so there is nothing to start without
        // one. Not an error: the record's own foreign key makes this all but impossible,
        // and falling over here would undo a decision that has already been saved.
        if (employee is null)
        {
            return;
        }

        // The exit work: clearance, final pay, access revoked, the handover written down.
        // The clearance checklist on the record is a fixed list the module owns; this is
        // the company's own offboarding workflow.
        //
        // The record is the subject rather than the person, so somebody rehired and later
        // leaving again gets their own run instead of the first exit's.
        await workflows.FireAsync(
            new FireWorkflowRequest
            {
                On = WorkflowTriggerEvent.OffboardingInitiated,
                SubjectKind = RunSubjectKind.OffboardingRecord,
                SubjectId = record.Id,
                SubjectName = $"{employee.FirstName} {employee.LastName}".Trim(),

                // Counted from their last day, which is what every offboarding offset is
                // written against — "revoke access on the day", "final pay within five".
                // Every due date therefore stays where it was; only the moment the run
                // starts has moved.
                AnchorOn = record.LastWorkingDate,
                DepartmentId = employee.DepartmentId,
                EmploymentType = employee.EmploymentType,
                Context = WorkflowFacts.For(employee.EmploymentType),
            },
            cancellationToken);
    }
}
