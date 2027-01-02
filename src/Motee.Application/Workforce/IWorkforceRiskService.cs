using Motee.Domain.Authorization;
using Motee.Domain.Branches;
using Motee.Domain.Workflows;
using Motee.Domain.Workforce;

namespace Motee.Application.Workforce;

// Workforce Risk & Action Management: the register, and what HR does about each row.
//
// Reads are a detection run merged with the stored records, so a caller never has to ask
// twice and the two can never disagree. Writes are the small set of decisions HR takes:
// acknowledge it, amend the recommendation, plan the work, close it with evidence, or
// dismiss it with a reason.
//
// Every read is narrowed to what the caller reaches. A branch manager's register is the
// risks at their branch, computed over their own people — not the company's filtered
// down, which would leak a headcount through a percentage.
public interface IWorkforceRiskService
{
    Task<RiskRegisterResult> RegisterAsync(
        RiskRegisterQuery query,
        Viewer viewer,
        CancellationToken cancellationToken = default);

    // One risk with its full history. Answers for a risk the rules no longer fire, as
    // long as somebody acted on it: that record is the outcome the register exists for.
    Task<RiskEntryResult> GetAsync(
        string riskId,
        Viewer viewer,
        CancellationToken cancellationToken = default);

    // Seen, and being worked on. Writes the record if this is the first thing anybody
    // has done about it.
    Task<RiskEntryResult> AcknowledgeAsync(
        string riskId,
        RiskNoteRequest request,
        Viewer viewer,
        CancellationToken cancellationToken = default);

    // HR's own wording in place of the engine's, and optionally a sign-off on it.
    Task<RiskEntryResult> RecommendAsync(
        string riskId,
        RiskRecommendationRequest request,
        Viewer viewer,
        CancellationToken cancellationToken = default);

    // The action plan. A risk that has come back gets a fresh numbered plan rather than
    // reusing the one that did not work.
    Task<RiskEntryResult> PlanAsync(
        string riskId,
        RiskPlanRequest request,
        Viewer viewer,
        CancellationToken cancellationToken = default);

    Task<RiskEntryResult> UpdateTaskAsync(
        string riskId,
        Guid taskId,
        RiskTaskRequest request,
        Viewer viewer,
        CancellationToken cancellationToken = default);

    // A step's own holder marking it done, or putting it back.
    //
    // Separate from UpdateTaskAsync, and authorised differently on purpose. That one asks
    // "can you see this risk", which is the right question for HR working the register and
    // the wrong one for the person who was handed a step: the risk screen sits behind
    // organization.workforce-lens, and a collaborator on a branch's action plan has no
    // reason to hold it. This one asks only "is this step yours", so it takes no viewer
    // and resolves the caller itself.
    //
    // Deliberately narrow. A holder may say they have finished, or that they have not
    // after all. They may not reassign it, re-date it, or skip it — skipping is a judgement
    // that the work is not worth doing, which belongs to whoever owns the risk.
    Task<RiskStepResult> CompleteOwnStepAsync(
        Guid taskId,
        bool done,
        string? note = null,
        CancellationToken cancellationToken = default);

    // Nudge whoever the step is waiting on.
    //
    // Two prompts behind one call, because they differ only in who hears: a reminder goes
    // to the owner, an escalation to the verifier who was named to sign the step off.
    // Both are recorded on the risk's history — the client shows "reminder sent" and
    // "escalated" as events, and a reminder nobody can see having been sent is one HR
    // sends twice.
    Task<RiskEntryResult> RemindAsync(
        string riskId,
        Guid taskId,
        RiskReminderRequest request,
        Viewer viewer,
        CancellationToken cancellationToken = default);

    // The outcome and the evidence for it. Both required: a closure with no evidence is
    // the claim the client asked us to stop accepting.
    Task<RiskEntryResult> CloseAsync(
        string riskId,
        RiskClosureRequest request,
        Viewer viewer,
        CancellationToken cancellationToken = default);

    // Not a risk here, with a reason. Still detected, still listed, no longer chased.
    Task<RiskEntryResult> DismissAsync(
        string riskId,
        RiskDismissRequest request,
        Viewer viewer,
        CancellationToken cancellationToken = default);

    // Back on the register by hand, without waiting for the evidence to change.
    Task<RiskEntryResult> ReopenAsync(
        string riskId,
        RiskNoteRequest request,
        Viewer viewer,
        CancellationToken cancellationToken = default);

    Task<RiskSettingsDto> SettingsAsync(CancellationToken cancellationToken = default);

    Task<RiskSettingsResult> SaveSettingsAsync(
        RiskSettingsRequest request,
        CancellationToken cancellationToken = default);
}

public enum RiskRefusal
{
    None,

    // No such risk: the rules do not produce it and nobody has ever acted on it.
    NotFound,

    // Out of this caller's reach.
    NotAllowed,

    AlreadyClosed,
    AlreadyDismissed,

    // Reopening something that was never closed or dismissed.
    NotClosed,

    // A plan is already running. Finish or cancel it before starting another.
    PlanAlreadyRunning,

    // Closing a risk whose plan still has steps nobody has settled. The client's own
    // dialog has always said the result is verified before the risk can be closed.
    PlanUnfinished,

    // The same person named to own a step and to verify it. Verification by the person
    // who did the work is not verification.
    OwnerIsVerifier,

    // The person the risk is about, named to own or verify a step of it. They are the
    // subject of the finding; they cannot also be the one who reports it dealt with.
    SubjectCannotAct,

    NoTasks,
    TooManyTasks,
    TaskNotFound,

    // A reason is required to dismiss, and evidence to close.
    ReasonRequired,
    EvidenceRequired,

    // The person named on a task is not somebody this caller can assign work to.
    AssigneeNotFound,

    // Same, for the verifier named to sign a step off.
    ReviewerNotFound,

    // Escalating a step that nobody was named to verify. There is no second person to
    // escalate to, and sending it to the owner again under the word "escalated" is a
    // record of something that did not happen.
    NoReviewer,

    // Nudging a step that is finished, skipped, or belongs to a plan already cancelled.
    TaskNotRunning,

    // Nudging a step nobody holds. "Unassigned" is a state the plan allows, on purpose —
    // but there is nobody to tell.
    TaskUnassigned,

    // Marking somebody else's step done. Not NotAllowed, which is about reach: this is
    // about holding, and the two are answered from different places.
    TaskNotYours,

    // A threshold outside what the rule can mean: a negative warning window, a staffing
    // floor above a hundred per cent.
    InvalidThreshold,

    // Somebody else has changed it since this caller read it.
    StaleVersion,
}

public sealed record RiskRegisterQuery
{
    // The window the indicators are measured over. Trends compare it with the period
    // immediately before.
    public FigurePeriod Period { get; init; } = FigurePeriod.Last30Days;

    // Empty means every branch the caller reaches.
    public IReadOnlyList<Guid> BranchIds { get; init; } = [];

    public RiskKind? Kind { get; init; }

    public RiskCategory? Category { get; init; }

    public RiskStatus? Status { get; init; }

    public string? RuleId { get; init; }

    // Everything still needing somebody to do something: not closed, not dismissed.
    public bool OpenOnly { get; init; }
}

public sealed record RiskEvidenceDto
{
    public required string Label { get; init; }

    public required string Value { get; init; }
}

public sealed record RiskEventDto
{
    public required RiskEventAction Action { get; init; }

    public string? Note { get; init; }

    public required string By { get; init; }

    public required DateTimeOffset At { get; init; }
}

public sealed record RiskTaskDto
{
    public required Guid Id { get; init; }

    public required int Sequence { get; init; }

    public required string Title { get; init; }

    public string? Description { get; init; }

    public required WorkflowTaskPriority Priority { get; init; }

    public required RunTaskState State { get; init; }

    // The stored state plus the two derived ones, which is what a screen shows.
    public required RunTaskStatus Status { get; init; }

    public Guid? AssigneeEmployeeId { get; init; }

    public required string AssigneeName { get; init; }

    public Guid? ReviewerEmployeeId { get; init; }

    public string? ReviewerName { get; init; }

    public required DateOnly DueOn { get; init; }

    public int? EscalateAfterDays { get; init; }

    public required int DaysOverdue { get; init; }

    public required bool Escalated { get; init; }

    public DateTimeOffset? CompletedAt { get; init; }

    public string? Note { get; init; }

    public required string RowVersion { get; init; }
}

public sealed record RiskPlanTallyDto
{
    public required int Tasks { get; init; }

    public required int Completed { get; init; }

    public required int Skipped { get; init; }

    public required int Overdue { get; init; }

    public required int PercentComplete { get; init; }
}

public sealed record RiskPlanDto
{
    public required Guid Id { get; init; }

    public required int Attempt { get; init; }

    public required string Title { get; init; }

    public required DateOnly AnchorOn { get; init; }

    public required RunState State { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? CancelledAt { get; init; }

    public required IReadOnlyList<RiskTaskDto> Tasks { get; init; }

    public required RiskPlanTallyDto Tally { get; init; }

    public required string RowVersion { get; init; }
}

public sealed record RiskDismissalDto
{
    public required string By { get; init; }

    public required DateTimeOffset At { get; init; }

    public required string Reason { get; init; }
}

public sealed record RiskClosureDto
{
    public required string By { get; init; }

    public required DateTimeOffset At { get; init; }

    public required RiskOutcome Outcome { get; init; }

    public required string Evidence { get; init; }

    // The figure the risk opened on, carried here so the pair is self-contained.
    //
    // Read from the stored snapshot rather than from the entry's risk, which is today's
    // detection whenever the rule still fires: a risk closed while still firing would
    // otherwise compare its closing figure against today's rather than against the one
    // that raised it, and report nothing gained from six weeks of work.
    public decimal? MetricAtOpen { get; init; }

    public decimal? MetricAtClose { get; init; }
}

// One row of the register: the risk, what HR has done, and where it stands.
public sealed record RiskEntryDto
{
    // "{tenantId}::{riskId}", as the frontend keys its own store.
    public required string Key { get; init; }

    public required string RiskId { get; init; }

    public required DetectedRisk Risk { get; init; }

    public required RiskStatus Status { get; init; }

    // Whether the rule still fires today. False for a risk kept only by its record.
    public required bool Detected { get; init; }

    // The recommendation in force: HR's amendment where there is one.
    public required string Recommendation { get; init; }

    public string? RecommendationApprovedBy { get; init; }

    public DateTimeOffset? RecommendationApprovedAt { get; init; }

    public RiskPlanDto? Plan { get; init; }

    // Earlier attempts, newest last. Tasks left off: a finished plan is read on its own.
    public IReadOnlyList<RiskPlanDto> PastPlans { get; init; } = [];

    // The lead task's owner and date, which is what the register's columns show.
    public string? Owner { get; init; }

    public DateOnly? DueDate { get; init; }

    public required bool Overdue { get; init; }

    public required bool Escalated { get; init; }

    public required int RecurrenceCount { get; init; }

    public RiskDismissalDto? Dismissed { get; init; }

    public RiskClosureDto? Closure { get; init; }

    public IReadOnlyList<RiskEventDto> History { get; init; } = [];

    // Null until somebody has acted on it, because until then there is no row to guard.
    public string? RowVersion { get; init; }
}

public sealed record RiskImprovementDto
{
    public required string RiskId { get; init; }

    public required string Title { get; init; }

    public required string MetricLabel { get; init; }

    public required decimal Before { get; init; }

    public required decimal After { get; init; }
}

public sealed record RiskSummaryDto
{
    public required int Open { get; init; }

    public required IReadOnlyDictionary<RiskKind, int> OpenByKind { get; init; }

    public required int InAction { get; init; }

    public required int OverdueActions { get; init; }

    public required int AwaitingClosure { get; init; }

    public required int Closed { get; init; }

    // Mean days from the first thing anybody did about a risk to its closure. Null when
    // nothing has been closed yet, which is not nought days.
    public decimal? MeanDaysToResolve { get; init; }

    public required int Recurring { get; init; }

    // Closed risks whose measured value moved the right way, for the client's
    // "improvements achieved" figure. A before and after, never a claim.
    public required IReadOnlyList<RiskImprovementDto> Improvements { get; init; }
}

public sealed record RiskRegisterDto
{
    public required DateOnly AsOf { get; init; }

    public required DateOnly PeriodStart { get; init; }

    public required IReadOnlyList<RiskEntryDto> Entries { get; init; }

    public required RiskSummaryDto Summary { get; init; }

    // The rule catalogue and the thresholds in force, so the settings screen and the
    // register are one call rather than three.
    public required IReadOnlyList<RiskRuleDefinition> Rules { get; init; }

    public required RiskRuleSettings Settings { get; init; }
}

public sealed record RiskSettingsDto
{
    public required RiskRuleSettings Thresholds { get; init; }

    public required IReadOnlyList<RiskRuleDefinition> Rules { get; init; }

    public DateTimeOffset? UpdatedAt { get; init; }

    public string? RowVersion { get; init; }
}

// ── Requests ────────────────────────────────────────────────────────────────

public sealed record RiskNoteRequest
{
    public string? Note { get; init; }

    public string? RowVersion { get; init; }
}

public sealed record RiskRecommendationRequest
{
    // Null or empty clears HR's amendment and puts the engine's suggestion back.
    public string? Recommendation { get; init; }

    // Sign it off in the same call, so approving an unchanged suggestion is one request.
    public bool Approve { get; init; }

    public string? RowVersion { get; init; }
}

public sealed record RiskTaskInput
{
    public required string Title { get; init; }

    public string? Description { get; init; }

    public WorkflowTaskPriority Priority { get; init; } = WorkflowTaskPriority.Normal;

    public Guid? AssigneeEmployeeId { get; init; }

    // Who signs this step off. The client's action-plan dialog asks for one verifier on
    // the lead step and leaves the support steps without.
    public Guid? ReviewerEmployeeId { get; init; }

    public DateOnly? DueOn { get; init; }

    public int? EscalateAfterDays { get; init; }
}

public sealed record RiskReminderRequest
{
    // False nudges the owner, true the verifier. A plan step with no verifier cannot be
    // escalated, which is refused rather than quietly sent to the owner twice.
    public bool Escalate { get; init; }

    public string? Note { get; init; }

    public string? RowVersion { get; init; }
}

public sealed record RiskPlanRequest
{
    public string? Title { get; init; }

    public IReadOnlyList<RiskTaskInput> Tasks { get; init; } = [];

    public string? Note { get; init; }

    public string? RowVersion { get; init; }
}

public sealed record RiskTaskRequest
{
    public RunTaskState? State { get; init; }

    public Guid? AssigneeEmployeeId { get; init; }

    public Guid? ReviewerEmployeeId { get; init; }

    public DateOnly? DueOn { get; init; }

    public string? Note { get; init; }

    public string? RowVersion { get; init; }
}

public sealed record RiskClosureRequest
{
    public required RiskOutcome Outcome { get; init; }

    public string? Evidence { get; init; }

    public string? RowVersion { get; init; }
}

public sealed record RiskDismissRequest
{
    public string? Reason { get; init; }

    public string? RowVersion { get; init; }
}

public sealed record RiskSettingsRequest
{
    public required RiskRuleSettings Thresholds { get; init; }

    public string? RowVersion { get; init; }
}

// ── Results ─────────────────────────────────────────────────────────────────

public sealed record RiskRegisterResult
{
    public required RiskRefusal Refusal { get; init; }

    public RiskRegisterDto? Register { get; init; }

    public bool Succeeded => Refusal == RiskRefusal.None;

    public static RiskRegisterResult Failed(RiskRefusal refusal) => new() { Refusal = refusal };

    public static RiskRegisterResult Ok(RiskRegisterDto register) =>
        new() { Refusal = RiskRefusal.None, Register = register };
}

public sealed record RiskEntryResult
{
    public required RiskRefusal Refusal { get; init; }

    public RiskEntryDto? Entry { get; init; }

    public bool Succeeded => Refusal == RiskRefusal.None;

    public static RiskEntryResult Failed(RiskRefusal refusal) => new() { Refusal = refusal };

    public static RiskEntryResult Ok(RiskEntryDto entry) =>
        new() { Refusal = RiskRefusal.None, Entry = entry };
}

// What came of a holder marking their own step.
//
// Carries no entry: the caller cannot necessarily read the risk, which is the whole reason
// this call exists, so handing back the register row would leak exactly what the narrow
// authorisation is there to withhold.
public sealed record RiskStepResult
{
    public required RiskRefusal Refusal { get; init; }

    public bool Succeeded => Refusal == RiskRefusal.None;

    public static RiskStepResult Failed(RiskRefusal refusal) => new() { Refusal = refusal };

    public static RiskStepResult Ok() => new() { Refusal = RiskRefusal.None };
}

public sealed record RiskSettingsResult
{
    public required RiskRefusal Refusal { get; init; }

    public RiskSettingsDto? Settings { get; init; }

    public bool Succeeded => Refusal == RiskRefusal.None;

    public static RiskSettingsResult Failed(RiskRefusal refusal) => new() { Refusal = refusal };

    public static RiskSettingsResult Ok(RiskSettingsDto settings) =>
        new() { Refusal = RiskRefusal.None, Settings = settings };
}
