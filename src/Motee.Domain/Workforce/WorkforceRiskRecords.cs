using Motee.Domain.Common;
using Motee.Domain.Workflows;

namespace Motee.Domain.Workforce;

// What HR has done about a detected risk.
//
// The detection is never stored; this is. One row per risk id per company, written the
// first time somebody acts on it, so a company that has looked at nothing has no rows —
// and a risk that stops firing keeps its row, because deleting it would erase the very
// outcome the register exists to record.

public enum RiskOutcome
{
    Resolved,
    PartlyResolved,

    // Closed and it did not work. Reopens on the next detection whatever the evidence
    // says, because a risk somebody closed as unresolved has not been dealt with.
    NotResolved,
}

// Where a risk has got to. Derived from its record and its action plan, never stored:
// a stored status is one edit away from disagreeing with the rows it summarises.
public enum RiskStatus
{
    // Detected, nobody has acted.
    New,

    // Seen, and the recommendation is being worked on.
    Acknowledged,

    // An action plan is running.
    InAction,

    // Every action is done; somebody authorised still has to record the outcome.
    AwaitingClosure,

    Closed,
    Dismissed,

    // Closed or dismissed, then detected again with different evidence.
    Reopened,
}

public enum RiskEventAction
{
    Acknowledged,
    RecommendationEdited,
    RecommendationApproved,
    ActionPlanCreated,
    ReminderSent,
    Escalated,
    Closed,
    Dismissed,
    Reopened,
}

public class WorkforceRiskRecord : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    // The detection's deterministic id, "{ruleId}:{scopeId}". A string rather than a
    // foreign key because there is nothing to point at: the risk itself is computed.
    public required string RiskId { get; set; }

    // Carried alongside so the register can be filtered by rule without unpacking the
    // snapshot, and so a company that switches a rule off can still find its history.
    public required string RuleId { get; set; }

    // The detection as it stood when somebody first acted on it. Kept for the audit
    // trail, and read back when the rule stops firing so the row still says what it was
    // about.
    public required DetectedRisk Snapshot { get; set; }

    // HR's own wording, where they amended the suggestion. Null means the engine's.
    public string? Recommendation { get; set; }

    public Guid? RecommendationApprovedByUserId { get; set; }

    public DateTimeOffset? RecommendationApprovedAt { get; set; }

    // Plans started for this risk, counting from one. A reopened risk gets a fresh
    // numbered plan rather than reusing the one that did not work.
    public int Attempt { get; set; }

    public Guid? DismissedByUserId { get; set; }

    public DateTimeOffset? DismissedAt { get; set; }

    public string? DismissReason { get; set; }

    public Guid? ClosedByUserId { get; set; }

    public DateTimeOffset? ClosedAt { get; set; }

    public RiskOutcome? Outcome { get; set; }

    public string? ClosureEvidence { get; set; }

    // The metric when it was closed, for the before-and-after report.
    public decimal? MetricAtClose { get; set; }

    // The detection's fingerprint at closure. When a later detection disagrees, the
    // problem has come back in a new form and the risk reopens.
    public string? ClosureFingerprint { get; set; }

    // Times it came back after being closed or dismissed.
    public int RecurrenceCount { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

// One line of the risk's history. Append-only: nothing edits or deletes these.
public class WorkforceRiskEvent : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid RecordId { get; set; }

    public RiskEventAction Action { get; set; }

    public string? Note { get; set; }

    public Guid? ByUserId { get; set; }

    // Copied, because a history that reads "deleted user" a year later explains nothing.
    public required string ByName { get; set; }

    public DateTimeOffset At { get; set; }
}

// A risk's nth action plan.
//
// Not a WorkflowRun. A run is an instance of a template, and a risk plan is composed for
// the risk in front of somebody — there is no workflow to version it against, and
// inventing one template per risk would fill a company's builder with rows nobody wrote.
// The shape below is the run's where it matters, so the same screen can render either.
public class WorkforceRiskPlan : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid RecordId { get; set; }

    // 1 for the first plan, 2 for the one started after it came back.
    public int Attempt { get; set; }

    public required string Title { get; set; }

    // The day due dates were measured from.
    public DateOnly AnchorOn { get; set; }

    public Guid? CreatedByUserId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    // Cancelling is a decision somebody took, so it is recorded. Active and completed
    // are read off the tasks.
    public DateTimeOffset? CancelledAt { get; set; }

    public Guid? CancelledByUserId { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

public class WorkforceRiskTask : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid PlanId { get; set; }

    public int Sequence { get; set; }

    public required string Title { get; set; }

    public string? Description { get; set; }

    public WorkflowTaskPriority Priority { get; set; } = WorkflowTaskPriority.Normal;

    public RunTaskState State { get; set; } = RunTaskState.NotStarted;

    public Guid? AssigneeEmployeeId { get; set; }

    // A name, or "Unassigned". Said plainly on the task, because work going nowhere
    // silently is how a plan stalls without anybody noticing.
    public required string AssigneeName { get; set; }

    // Who signs the step off — the client's "verifier", and the person an escalation
    // goes to. Separate from whoever closes the risk, which is an Administer decision:
    // the verifier checks that one step was actually done.
    public Guid? ReviewerEmployeeId { get; set; }

    public string? ReviewerName { get; set; }

    public DateOnly DueOn { get; set; }

    // Days past due before the plan is escalated. Null never escalates, however late:
    // somebody chose not to set one.
    public int? EscalateAfterDays { get; set; }

    public DateTimeOffset? CompletedAt { get; set; }

    public Guid? CompletedByUserId { get; set; }

    public string? Note { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

// A company's own thresholds.
//
// One row per company, absent until somebody changes something — a missing row means the
// defaults, which is not the same as a row full of zeroes.
public class WorkforceRiskSettings : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    // Read with the row, written with it, never filtered on. One value object rather
    // than six columns, because the thresholds only mean anything together.
    public RiskRuleSettings Thresholds { get; set; } = RiskRuleSettings.Default;

    public Guid? UpdatedByUserId { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

public static class RiskRegister
{
    // The most tasks one plan may carry. A plan is a handful of steps; a hundred-step
    // plan is a workflow, and the builder is where that belongs.
    public const int MostTasks = 20;

    public const int LongestNote = 2000;

    public static bool IsOpen(RiskStatus status) =>
        status is not (RiskStatus.Closed or RiskStatus.Dismissed);

    public static bool IsSettled(RunTaskState state) =>
        state is RunTaskState.Completed or RunTaskState.Skipped;

    // The people a risk is about, who may not be named to own or verify a step of its
    // plan. Separation of duties: the subject of a finding cannot also be the one who
    // reports it dealt with.
    //
    // Employee scope only, which is the line the client's own dialog draws — see
    // action-plan-dialog.tsx. A branch risk's Ids are branch ids, and the people named
    // behind one are not treated as its subjects: asking somebody at that branch to chase
    // a document of theirs is ordinary work, and refusing it would refuse plans the screen
    // itself offers.
    public static IReadOnlyList<Guid> SubjectsOf(RiskAffected affected) =>
        affected.Scope == RiskScope.Employee ? affected.Ids : [];

    public static RunState StateOf(
        IReadOnlyList<WorkforceRiskTask> tasks,
        DateTimeOffset? cancelledAt)
    {
        if (cancelledAt is not null)
        {
            return RunState.Cancelled;
        }

        // An empty plan is not a finished plan. Nothing can create one, and reporting a
        // plan with no steps as complete would move the risk to awaiting closure on the
        // strength of no work at all.
        return tasks.Count > 0 && tasks.All(task => IsSettled(task.State))
            ? RunState.Completed
            : RunState.Active;
    }

    public static RunTaskStatus StatusOf(WorkforceRiskTask task, DateOnly today)
    {
        if (task.State == RunTaskState.Completed)
        {
            return RunTaskStatus.Completed;
        }

        if (task.State == RunTaskState.Skipped)
        {
            return RunTaskStatus.Skipped;
        }

        if (task.State == RunTaskState.AwaitingApproval)
        {
            return RunTaskStatus.AwaitingApproval;
        }

        if (task.DueOn < today)
        {
            return RunTaskStatus.Overdue;
        }

        return task.State == RunTaskState.InProgress
            ? RunTaskStatus.InProgress
            : RunTaskStatus.NotStarted;
    }

    public static int DaysOverdue(WorkforceRiskTask task, DateOnly today) =>
        IsSettled(task.State) || task.DueOn >= today
            ? 0
            : today.DayNumber - task.DueOn.DayNumber;

    public static bool HasEscalated(WorkforceRiskTask task, DateOnly today) =>
        task.EscalateAfterDays is int grace && DaysOverdue(task, today) > grace;

    // The task that owns the outcome: the first one in the plan. The register shows its
    // owner and its date as the risk's, which is what the frontend's leadTask does.
    public static WorkforceRiskTask? LeadTask(IEnumerable<WorkforceRiskTask> tasks) =>
        tasks.OrderBy(task => task.Sequence).FirstOrDefault();

    // Where a risk has got to.
    //
    // A port of deriveStatus in src/lib/workforce-risk/register.ts. `detected` is today's
    // detection where the rule still fires, and null where it has gone quiet.
    public static RiskStatus Derive(
        DetectedRisk? detected,
        WorkforceRiskRecord? record,
        RunState? plan,
        int events)
    {
        if (record is null)
        {
            return RiskStatus.New;
        }

        if (record.ClosedAt is not null)
        {
            if (record.Outcome == RiskOutcome.NotResolved)
            {
                return RiskStatus.Reopened;
            }

            return detected is not null
                && !string.Equals(
                    detected.Fingerprint, record.ClosureFingerprint, StringComparison.Ordinal)
                ? RiskStatus.Reopened
                : RiskStatus.Closed;
        }

        if (record.DismissedAt is not null)
        {
            return detected is not null
                && !string.Equals(
                    detected.Fingerprint, record.Snapshot.Fingerprint, StringComparison.Ordinal)
                ? RiskStatus.Reopened
                : RiskStatus.Dismissed;
        }

        if (plan == RunState.Completed)
        {
            return RiskStatus.AwaitingClosure;
        }

        if (plan == RunState.Active)
        {
            return RiskStatus.InAction;
        }

        // Came back, and nobody has started the next plan yet.
        if (record.RecurrenceCount > 0)
        {
            return RiskStatus.Reopened;
        }

        return events > 0 ? RiskStatus.Acknowledged : RiskStatus.New;
    }
}
