using Motee.Domain.Organisation;
using Motee.Domain.Workflows;

namespace Motee.Application.Workflows;

// Lifecycle events starting the work they imply.
//
// Workflows have always carried a TriggerEvent and the seeds have always set one, but
// nothing read it: IWorkflowRunService.StartAsync had a single caller, the controller
// behind POST /workflow-runs. So no onboarding, preboarding or offboarding task existed
// unless somebody remembered to start the run by hand — and the client's own listener
// stands aside when signed in, on the understanding that the server does this.
//
// A module calls FireAsync at the moment the event happens. Nothing here throws and
// nothing here fails a caller: hiring somebody must not be refused because their
// company has archived its onboarding workflow.
public interface IWorkflowTrigger
{
    Task<WorkflowTriggerResult> FireAsync(
        FireWorkflowRequest request,
        CancellationToken cancellationToken = default);

    // What would run, without running it. Lets a screen say "this hire will run
    // Engineering Onboarding" before anybody commits to the hire.
    Task<WorkflowMatchDto> MatchAsync(
        WorkflowTriggerEvent on,
        Guid? departmentId,
        EmploymentType? employmentType,
        CancellationToken cancellationToken = default);
}

public sealed record FireWorkflowRequest
{
    public required WorkflowTriggerEvent On { get; init; }

    public required RunSubjectKind SubjectKind { get; init; }

    public required Guid SubjectId { get; init; }

    // Null takes the subject's own name.
    public string? SubjectName { get; init; }

    // What the task day offsets are counted from: the start date for a joiner, the
    // leaving date for a leaver, today for a vacancy. Null means today.
    public DateOnly? AnchorOn { get; init; }

    // Which workflow applies, where a company has written more than one.
    public Guid? DepartmentId { get; init; }

    // The built-in kind, as the employee or the vacancy carries it. Resolved against
    // the company's configured types on the way in, because the workflow builder's
    // dropdown stores the configured type's id rather than the kind.
    public EmploymentType? EmploymentType { get; init; }

    // The facts conditional work is judged against — shipping a laptop to a remote
    // worker, immigration checks for a visa holder.
    public IReadOnlyList<WorkflowCondition>? Context { get; init; }
}

public sealed record WorkflowTriggerResult
{
    // The run, when one started now.
    public Guid? RunId { get; init; }

    // The workflow's own offset put it in the future, so a job holds it.
    public bool Deferred { get; init; }

    // Why there are no tasks yet, in words a record can carry and a screen can show.
    // Set for a workflow waiting on its own offset as well as for one that does not
    // exist: both leave an empty checklist, and the difference is only legible if it
    // is written down.
    public string? Reason { get; init; }

    public bool Started => RunId is not null || Deferred;

    public static WorkflowTriggerResult Ran(Guid runId) => new() { RunId = runId };

    public static WorkflowTriggerResult Waiting(string reason) =>
        new() { Deferred = true, Reason = reason };

    public static WorkflowTriggerResult Nothing(string reason) => new() { Reason = reason };
}

public sealed record WorkflowMatchDto
{
    public Guid? WorkflowId { get; init; }

    public string? Title { get; init; }

    // Why nothing matched. Null when something did.
    public string? Reason { get; init; }
}

// A run whose workflow asked to start some time after the event.
//
// Separate from FireWorkflowRequest because the workflow has already been chosen: a
// job that resolved again on waking could pick a different one, and the company would
// get a checklist decided by when the queue happened to be busy.
public sealed record DeferredRunStart
{
    public required Guid TenantId { get; init; }

    public required Guid WorkflowId { get; init; }

    public required RunSubjectKind SubjectKind { get; init; }

    public required Guid SubjectId { get; init; }

    public string? SubjectName { get; init; }

    public DateOnly? AnchorOn { get; init; }

    public IReadOnlyList<WorkflowCondition> Context { get; init; } = [];

    public required WorkflowTriggerEvent Trigger { get; init; }
}

public interface IWorkflowStartQueue
{
    void Schedule(DeferredRunStart start, TimeSpan delay);
}

// What the queued job calls when the delay is up. Its own interface so Hangfire can
// resolve it from the container on a worker that belongs to no tenant.
public interface IWorkflowStarter
{
    Task StartAsync(DeferredRunStart start, CancellationToken cancellationToken = default);
}
