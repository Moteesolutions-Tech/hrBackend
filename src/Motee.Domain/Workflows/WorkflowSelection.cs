using Motee.Domain.Organisation;

namespace Motee.Domain.Workflows;

// The facts a run's conditional work is judged against, as far as the record knows them.
//
// Conditional tasks are not decoration: the seeded onboarding flow enrols everybody in
// benefits *except* contractors, and ships equipment to a home address only for a remote
// worker. A run started with no facts at all enrols contractors in benefits.
public static class WorkflowFacts
{
    public static IReadOnlyList<WorkflowCondition> For(EmploymentType? employmentType) =>
        employmentType switch
        {
            // Engaged rather than employed, however the company words it. Benefits and
            // the equipment policy both turn on this.
            EmploymentType.Contract or EmploymentType.Freelance =>
                [WorkflowCondition.Contractor],

            EmploymentType.Remote => [WorkflowCondition.RemoteWorker],

            // VisaHolder and CompanyCar are the other two the seeds use, and neither is
            // anywhere on an employee or a vacancy. Left unset rather than guessed: a
            // false visa check is a compliance task raised against somebody who does not
            // need one, which is worse than the task being missing.
            _ => [],
        };
}

// Which workflow a lifecycle event runs.
//
// Workflows carry a scope and an employment type, and until events started runs there
// was nothing to read them: every run was begun by hand against a workflow somebody had
// just picked off a list. A company that wrote "Engineering onboarding" alongside the
// standard one had no way for the product to decide which applied to a new engineer.
//
// Pure, and given the candidates rather than a query, because the interesting part is
// the ordering and that is worth testing without a database.
public static class WorkflowSelection
{
    // Most specific first: department and type, department, type, company-wide.
    //
    // A workflow scoped to another department, or written for another employment type,
    // is not a less specific match that could be settled for — it is the wrong
    // workflow, and running Engineering's checklist for a Sales hire because
    // Engineering's is the only one written would be worse than running none.
    // employmentTypes is every name the subject's kind of employment goes by, because
    // the two sides of this comparison were written by different screens: a workflow
    // stores whatever the builder's dropdown had as its value — the configured type's
    // id — while an employee carries the built-in kind. Comparing one string to the
    // other matches nothing, which would have made every employment-type workflow
    // silently inert.
    public static Workflow? Best(
        IReadOnlyList<Workflow> candidates,
        WorkflowTriggerEvent on,
        Guid? departmentId,
        IReadOnlyCollection<string> employmentTypes,
        DateOnly today) =>
        candidates
            .Where(workflow => Eligible(workflow, on, departmentId, employmentTypes, today))
            .OrderByDescending(workflow => Specificity(workflow, departmentId, employmentTypes))

            // Two at the same level is a configuration a company can reach, so it needs
            // a settled answer rather than whichever row came back first: the same hire
            // onboarded on two days would otherwise run two different checklists. Null
            // means "from the beginning", so it is the oldest.
            .ThenByDescending(workflow => workflow.EffectiveFrom ?? DateOnly.MinValue)
            .ThenByDescending(workflow => workflow.UpdatedAt)
            .ThenBy(workflow => workflow.Id)
            .FirstOrDefault();

    private static bool Eligible(
        Workflow workflow,
        WorkflowTriggerEvent on,
        Guid? departmentId,
        IReadOnlyCollection<string> employmentTypes,
        DateOnly today) =>
        workflow.TriggerEvent == on

        // An event does not start a workflow somebody is meant to click. That is the
        // whole meaning of the trigger mode.
        && workflow.TriggerMode == WorkflowTriggerMode.Automatic
        && WorkflowRules.IsRunnable(workflow, today)
        && (workflow.ScopeKind != WorkflowScopeKind.Department
            || (departmentId is Guid department && workflow.ScopeDepartmentId == department))
        && (string.IsNullOrWhiteSpace(workflow.EmploymentType)
            || Matches(workflow.EmploymentType, employmentTypes));

    private static int Specificity(
        Workflow workflow,
        Guid? departmentId,
        IReadOnlyCollection<string> employmentTypes)
    {
        bool department = workflow.ScopeKind == WorkflowScopeKind.Department
            && departmentId is not null;

        bool type = !string.IsNullOrWhiteSpace(workflow.EmploymentType)
            && Matches(workflow.EmploymentType, employmentTypes);

        // Department outranks employment type, so a department's own workflow is
        // preferred over one written for permanent staff company-wide.
        return (department ? 2 : 0) + (type ? 1 : 0);
    }

    private static bool Matches(string wanted, IReadOnlyCollection<string> employmentTypes) =>
        employmentTypes.Any(name => string.Equals(
            Normalise(wanted), Normalise(name), StringComparison.Ordinal));

    // "Full-time", "FullTime" and "full_time" are one answer written by three screens,
    // so the separators go and the case with them. Anything else — an id, a name a
    // company invented — compares as itself.
    private static string Normalise(string value) =>
        string.Concat(value.Where(char.IsLetterOrDigit)).ToLowerInvariant();
}
