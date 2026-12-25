namespace Motee.Domain.Workflows;

// Who a task relative to the run's subject belongs to, given the three facts the
// database can answer: who the run is about, who they report to, and who heads their
// department.
//
// Pure, and apart from the service, because the rule it states is the one the approval
// engine already states for its own positional steps (ApproverResolution.LineManagerAsync)
// and the two had better agree about what "their manager" means.
//
// When nobody resolves, the task is unassigned and carries the reason. It must not fall
// back to a holder of some access level: work that silently lands on an arbitrary desk
// is how a joiner's own form ends up assigned to somebody in another department, which
// is the behaviour this replaces. An unassigned task with "no line manager recorded" on
// it is a prompt to fix the record; a task quietly given to the wrong person is not.
//
// The owner does not stand in here as they do for approvals (R11). A task is held by an
// employee and the owner deliberately holds no employee record, so there is no row to
// write. HR reassigning it is the way through, and the reason says what to fix.
public static class RelativeAssignee
{
    public static bool IsRelative(AssigneeKind kind) =>
        kind is AssigneeKind.Subject
            or AssigneeKind.SubjectLineManager
            or AssigneeKind.SubjectDepartmentHead;

    public static bool IsRelative(ReviewerKind kind) =>
        kind is ReviewerKind.SubjectLineManager or ReviewerKind.SubjectDepartmentHead;

    public static AssigneeKind AsAssignee(ReviewerKind kind) => kind switch
    {
        ReviewerKind.SubjectLineManager => AssigneeKind.SubjectLineManager,
        ReviewerKind.SubjectDepartmentHead => AssigneeKind.SubjectDepartmentHead,
        ReviewerKind.Employee => AssigneeKind.Employee,
        _ => AssigneeKind.AccessLevel,
    };

    // Null EmployeeId with a Reason is the unassigned case. Both null means the kind
    // is not a relative one and the caller resolves it their own way.
    public static (Guid? EmployeeId, string? Reason) Resolve(
        AssigneeKind kind,
        Guid? subjectEmployeeId,
        Guid? managerId,
        Guid? departmentHeadId)
    {
        if (!IsRelative(kind))
        {
            return (null, null);
        }

        if (subjectEmployeeId is not Guid subject)
        {
            // A run about a vacancy, or a candidate who has not been made an employee
            // yet. Nothing is wrong with the workflow; there is simply nobody for this
            // run to be relative to.
            return (null, "This run is not about a person.");
        }

        return kind switch
        {
            AssigneeKind.Subject => (subject, null),

            AssigneeKind.SubjectLineManager => managerId switch
            {
                null => (null, "No line manager is recorded for this employee."),

                // Their own work to check, which is no check at all. The same refusal
                // the approval engine gives, for the same reason.
                Guid manager when manager == subject =>
                    (null, "This employee is recorded as their own manager."),

                Guid manager => (manager, null),
            },

            AssigneeKind.SubjectDepartmentHead => departmentHeadId switch
            {
                null => (null, "No head is recorded for this department."),
                Guid head when head == subject =>
                    (null, "This employee heads their own department."),
                Guid head => (head, null),
            },

            _ => (null, null),
        };
    }
}
