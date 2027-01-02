using Microsoft.EntityFrameworkCore;
using Motee.Application.Branches;
using Motee.Application.Common;
using Motee.Application.Sickness;
using Motee.Application.Tenancy;
using Motee.Application.Workforce;
using Motee.Domain.Authorization;
using Motee.Domain.Branches;
using Motee.Domain.Common;
using Motee.Domain.Documents;
using Motee.Domain.Employees;
using Motee.Domain.Organisation;
using Motee.Domain.Sickness;
using Motee.Domain.Tenants;
using Motee.Domain.Workflows;
using Motee.Domain.Workforce;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Workforce;

internal sealed class WorkforceRiskService(
    MoteeDbContext dbContext,
    Authorization.EmployeeReach reach,
    IBranchFiguresService figures,
    ISicknessService sickness,
    ICurrentTenant currentTenant,
    ICurrentEmployee currentEmployee,
    IRequestContext requestContext,
    TimeProvider timeProvider,
    WorkforceRiskNotices notices) : IWorkforceRiskService
{
    public async Task<RiskRegisterResult> RegisterAsync(
        RiskRegisterQuery query,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        Run run = await DetectAsync(query, viewer, cancellationToken);

        IReadOnlyList<RiskEntryDto> entries = await MergeAsync(run, cancellationToken);

        IEnumerable<RiskEntryDto> filtered = entries.Where(entry =>
            (query.Kind is not RiskKind kind || entry.Risk.Kind == kind)
            && (query.Category is not RiskCategory category || entry.Risk.Category == category)
            && (query.Status is not RiskStatus status || entry.Status == status)
            && (query.RuleId is not string rule
                || string.Equals(entry.Risk.RuleId, rule, StringComparison.Ordinal))
            && (!query.OpenOnly || RiskRegister.IsOpen(entry.Status)));

        return RiskRegisterResult.Ok(new RiskRegisterDto
        {
            AsOf = run.Today,
            PeriodStart = run.Range.Start,
            Entries = [.. Order(filtered)],

            // Summarised over the whole register rather than the filtered view: a screen
            // showing only compliance risks still reports how many are open in total,
            // which is what the client's dashboard figure means.
            Summary = Summarise(entries),
            Rules = RiskRules.All,
            Settings = run.Settings,
        });
    }

    public async Task<RiskEntryResult> GetAsync(
        string riskId,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        Found found = await FindAsync(riskId, viewer, cancellationToken);

        return found.Entry is null
            ? RiskEntryResult.Failed(found.Refusal)
            : RiskEntryResult.Ok(found.Entry);
    }

    public async Task<RiskEntryResult> AcknowledgeAsync(
        string riskId,
        RiskNoteRequest request,
        Viewer viewer,
        CancellationToken cancellationToken = default) =>
        await WriteAsync(
            riskId,
            request.RowVersion,
            viewer,
            decision =>
            {
                Log(
                    decision.Record,
                    RiskEventAction.Acknowledged,
                    Trimmed(request.Note),
                    decision.Actor);

                return RiskRefusal.None;
            },
            cancellationToken);

    public async Task<RiskEntryResult> RecommendAsync(
        string riskId,
        RiskRecommendationRequest request,
        Viewer viewer,
        CancellationToken cancellationToken = default) =>
        await WriteAsync(
            riskId,
            request.RowVersion,
            viewer,
            decision =>
            {
                WorkforceRiskRecord record = decision.Record;
                string? wording = Trimmed(request.Recommendation);

                // Null puts the engine's suggestion back. Recorded as an edit either way:
                // reverting to the suggestion is a decision somebody took.
                if (!string.Equals(wording, record.Recommendation, StringComparison.Ordinal))
                {
                    record.Recommendation = wording;
                    Log(record, RiskEventAction.RecommendationEdited, wording, decision.Actor);

                    // An amended recommendation is no longer the one that was signed off.
                    record.RecommendationApprovedByUserId = null;
                    record.RecommendationApprovedAt = null;
                }

                if (request.Approve)
                {
                    record.RecommendationApprovedByUserId = CurrentUser();
                    record.RecommendationApprovedAt = timeProvider.GetUtcNow();
                    Log(record, RiskEventAction.RecommendationApproved, null, decision.Actor);
                }

                return RiskRefusal.None;
            },
            cancellationToken);

    public async Task<RiskEntryResult> PlanAsync(
        string riskId,
        RiskPlanRequest request,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        if (request.Tasks.Count == 0)
        {
            return RiskEntryResult.Failed(RiskRefusal.NoTasks);
        }

        if (request.Tasks.Count > RiskRegister.MostTasks)
        {
            return RiskEntryResult.Failed(RiskRefusal.TooManyTasks);
        }

        // Per step, not across the plan. The client's own plan has the verifier signing
        // step one off and then holding a "verify the result" step of their own, so a rule
        // that refused one person appearing in both roles anywhere would refuse every plan
        // the screen sends.
        if (request.Tasks.Any(task =>
            task.AssigneeEmployeeId is Guid owner
                && task.ReviewerEmployeeId == owner))
        {
            return RiskEntryResult.Failed(RiskRefusal.OwnerIsVerifier);
        }

        HashSet<Guid> assignees =
            [.. request.Tasks.Select(task => task.AssigneeEmployeeId).OfType<Guid>()];

        HashSet<Guid> reviewers =
            [.. request.Tasks.Select(task => task.ReviewerEmployeeId).OfType<Guid>()];

        Dictionary<Guid, string> named = await NamesAsync(assignees, viewer, cancellationToken);

        if (named.Count != assignees.Count)
        {
            return RiskEntryResult.Failed(RiskRefusal.AssigneeNotFound);
        }

        // Checked the same way and refused separately. Naming somebody out of reach as
        // the verifier is the same quiet way of confirming a name as naming them as the
        // owner, and telling HR "assignee not found" about the verifier field sends them
        // looking at the wrong half of the form.
        Dictionary<Guid, string> verifiers = await NamesAsync(
            reviewers, viewer, cancellationToken);

        if (verifiers.Count != reviewers.Count)
        {
            return RiskEntryResult.Failed(RiskRefusal.ReviewerNotFound);
        }

        DateOnly today = await TodayAsync(cancellationToken);

        List<WorkforceRiskTask> created = [];
        string? planned = null;

        RiskEntryResult result = await WriteAsync(
            riskId,
            request.RowVersion,
            viewer,
            decision =>
            {
                WorkforceRiskRecord record = decision.Record;

                // Only one plan runs at a time. Two open plans for one risk is two
                // answers to "what is being done about this", and the register would
                // have to pick one.
                if (decision.PlanState == RunState.Active)
                {
                    return RiskRefusal.PlanAlreadyRunning;
                }

                RiskStatus status = decision.Status;

                if (status == RiskStatus.Closed)
                {
                    return RiskRefusal.AlreadyClosed;
                }

                if (status == RiskStatus.Dismissed)
                {
                    return RiskRefusal.AlreadyDismissed;
                }

                // Checked here rather than above because it needs the detection, which
                // WriteAsync is what resolves. Falls back to the stored snapshot where the
                // rule has gone quiet, so a risk being planned again names the same people
                // it was always about.
                IReadOnlyList<Guid> subjects = RiskRegister.SubjectsOf(
                    decision.Snapshot.Affected);

                if (subjects.Count > 0
                    && request.Tasks.Any(task =>
                        (task.AssigneeEmployeeId is Guid owner && subjects.Contains(owner))
                        || (task.ReviewerEmployeeId is Guid checker
                            && subjects.Contains(checker))))
                {
                    return RiskRefusal.SubjectCannotAct;
                }

                // It came back. Starting a plan is the act of taking it on again, so the
                // closure is cleared here rather than making somebody reopen it first
                // and then plan it.
                if (status == RiskStatus.Reopened
                    && (record.ClosedAt is not null || record.DismissedAt is not null))
                {
                    Clear(record);
                    Log(record, RiskEventAction.Reopened, null, decision.Actor);
                }

                record.Attempt += 1;

                WorkforceRiskPlan plan = new()
                {
                    Id = Guid.NewGuid(),
                    TenantId = record.TenantId,
                    RecordId = record.Id,
                    Attempt = record.Attempt,
                    Title = Trimmed(request.Title) ?? decision.Snapshot.Title,
                    AnchorOn = today,
                    CreatedByUserId = CurrentUser(),
                    CreatedAt = timeProvider.GetUtcNow(),
                    UpdatedAt = timeProvider.GetUtcNow(),
                };

                dbContext.WorkforceRiskPlans.Add(plan);
                planned = plan.Title;

                int sequence = 0;

                foreach (RiskTaskInput input in request.Tasks)
                {
                    sequence += 1;

                    WorkforceRiskTask step = new()
                    {
                        Id = Guid.NewGuid(),
                        TenantId = record.TenantId,
                        PlanId = plan.Id,
                        Sequence = sequence,
                        Title = Trimmed(input.Title) ?? $"Step {sequence}",
                        Description = Trimmed(input.Description),
                        Priority = input.Priority,
                        State = RunTaskState.NotStarted,
                        AssigneeEmployeeId = input.AssigneeEmployeeId,
                        AssigneeName = input.AssigneeEmployeeId is Guid who
                            ? named[who]
                            : "Unassigned",
                        ReviewerEmployeeId = input.ReviewerEmployeeId,
                        ReviewerName = input.ReviewerEmployeeId is Guid verifier
                            ? verifiers[verifier]
                            : null,

                        // The engine's own suggestion where the form sent no date, so a
                        // plan created from the recommended action inherits the urgency
                        // the rule judged rather than defaulting to today.
                        DueOn = input.DueOn
                            ?? today.AddDays(decision.Snapshot.SuggestedDueDays),
                        EscalateAfterDays = input.EscalateAfterDays,
                        UpdatedAt = timeProvider.GetUtcNow(),
                    };

                    dbContext.WorkforceRiskTasks.Add(step);
                    created.Add(step);
                }

                Log(
                    record,
                    RiskEventAction.ActionPlanCreated,
                    Trimmed(request.Note),
                    decision.Actor);

                return RiskRefusal.None;
            },
            cancellationToken);

        // After the save, and only on success. A refused plan clears the change tracker,
        // which leaves these steps detached — telling people about work that was never
        // written is the one outcome worse than telling them nothing.
        if (result.Succeeded)
        {
            await notices.OnPlanAsync(
                riskId,
                planned ?? request.Title ?? "Workforce risk",
                created,
                cancellationToken);
        }

        return result;
    }

    public async Task<RiskEntryResult> UpdateTaskAsync(
        string riskId,
        Guid taskId,
        RiskTaskRequest request,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        Dictionary<Guid, string> named = request.AssigneeEmployeeId is Guid who
            ? await NamesAsync([who], viewer, cancellationToken)
            : [];

        if (request.AssigneeEmployeeId is Guid asked && !named.ContainsKey(asked))
        {
            return RiskEntryResult.Failed(RiskRefusal.AssigneeNotFound);
        }

        Dictionary<Guid, string> verifiers = request.ReviewerEmployeeId is Guid verifier
            ? await NamesAsync([verifier], viewer, cancellationToken)
            : [];

        if (request.ReviewerEmployeeId is Guid wanted && !verifiers.ContainsKey(wanted))
        {
            return RiskEntryResult.Failed(RiskRefusal.ReviewerNotFound);
        }

        Found found = await FindAsync(riskId, viewer, cancellationToken);

        if (found.Entry is null)
        {
            return RiskEntryResult.Failed(found.Refusal);
        }

        if (found.Record is not WorkforceRiskRecord record)
        {
            return RiskEntryResult.Failed(RiskRefusal.TaskNotFound);
        }

        WorkforceRiskTask? task = await dbContext.WorkforceRiskTasks
            .Where(candidate => candidate.Id == taskId
                && dbContext.WorkforceRiskPlans.Any(plan =>
                    plan.Id == candidate.PlanId && plan.RecordId == record.Id))
            .FirstOrDefaultAsync(cancellationToken);

        if (task is null)
        {
            return RiskEntryResult.Failed(RiskRefusal.TaskNotFound);
        }

        if (RowVersions.Stale(request.RowVersion, RowVersions.Of(dbContext, task)))
        {
            return RiskEntryResult.Failed(RiskRefusal.StaleVersion);
        }

        // The same two rules the plan is created under. A rule enforced only at creation
        // is not enforced: the step can be reassigned afterwards, and this is the route
        // that does it.
        //
        // Judged on who the step would end up with rather than on the request alone, so
        // naming a verifier who is already its owner is refused even though the request
        // says nothing about the owner.
        if (request.AssigneeEmployeeId is not null || request.ReviewerEmployeeId is not null)
        {
            Guid? owner = request.AssigneeEmployeeId ?? task.AssigneeEmployeeId;
            Guid? checker = request.ReviewerEmployeeId ?? task.ReviewerEmployeeId;

            if (owner is not null && owner == checker)
            {
                return RiskEntryResult.Failed(RiskRefusal.OwnerIsVerifier);
            }
        }

        // Only the people this request names. A step that already carried the subject —
        // written before this rule existed — can still be corrected by reassigning it,
        // which refusing every edit to that row would prevent.
        IReadOnlyList<Guid> subjects = RiskRegister.SubjectsOf(record.Snapshot.Affected);

        if (subjects.Count > 0
            && (subjects.Contains(request.AssigneeEmployeeId ?? Guid.Empty)
                || subjects.Contains(request.ReviewerEmployeeId ?? Guid.Empty)))
        {
            return RiskEntryResult.Failed(RiskRefusal.SubjectCannotAct);
        }

        if (request.AssigneeEmployeeId is Guid assignee)
        {
            task.AssigneeEmployeeId = assignee;
            task.AssigneeName = named[assignee];
        }

        if (request.ReviewerEmployeeId is Guid reviewer)
        {
            task.ReviewerEmployeeId = reviewer;
            task.ReviewerName = verifiers[reviewer];
        }

        if (request.DueOn is DateOnly due)
        {
            task.DueOn = due;
        }

        if (Trimmed(request.Note) is string note)
        {
            task.Note = note;
        }

        if (request.State is RunTaskState state && state != task.State)
        {
            task.State = state;
            task.CompletedAt = state == RunTaskState.Completed
                ? timeProvider.GetUtcNow()
                : null;
            task.CompletedByUserId = state == RunTaskState.Completed ? CurrentUser() : null;
        }

        task.UpdatedAt = timeProvider.GetUtcNow();

        await dbContext.SaveChangesAsync(cancellationToken);

        // Reassigned, re-dated, finished or skipped — the bell and the task list are
        // brought into line with however the step now stands.
        await notices.OnTaskAsync(
            riskId, found.Entry.Risk.Title, task, cancellationToken);

        Found again = await FindAsync(riskId, viewer, cancellationToken);

        return again.Entry is null
            ? RiskEntryResult.Failed(again.Refusal)
            : RiskEntryResult.Ok(again.Entry);
    }

    public async Task<RiskStepResult> CompleteOwnStepAsync(
        Guid taskId,
        bool done,
        string? note = null,
        CancellationToken cancellationToken = default)
    {
        if (await currentEmployee.IdAsync(cancellationToken) is not Guid me)
        {
            return RiskStepResult.Failed(RiskRefusal.TaskNotYours);
        }

        WorkforceRiskTask? step = await dbContext.WorkforceRiskTasks
            .FirstOrDefaultAsync(task => task.Id == taskId, cancellationToken);

        if (step is null)
        {
            return RiskStepResult.Failed(RiskRefusal.TaskNotFound);
        }

        if (step.AssigneeEmployeeId != me)
        {
            return RiskStepResult.Failed(RiskRefusal.TaskNotYours);
        }

        WorkforceRiskPlan? plan = await dbContext.WorkforceRiskPlans
            .FirstOrDefaultAsync(candidate => candidate.Id == step.PlanId, cancellationToken);

        WorkforceRiskRecord? record = plan is null
            ? null
            : await dbContext.WorkforceRiskRecords
                .FirstOrDefaultAsync(
                    candidate => candidate.Id == plan.RecordId, cancellationToken);

        if (plan is null || record is null)
        {
            return RiskStepResult.Failed(RiskRefusal.TaskNotFound);
        }

        // A step on a cancelled plan, or on a risk somebody has since closed, is not work
        // any more. Accepting it would record a completion against a plan that stopped.
        if (plan.CancelledAt is not null
            || record.ClosedAt is not null
            || record.DismissedAt is not null)
        {
            return RiskStepResult.Failed(RiskRefusal.TaskNotRunning);
        }

        // Skipped is not a state a holder can set or clear. It says the work was not worth
        // doing, which is the risk owner's judgement, and letting the holder undo it would
        // put work back on their own list that HR had taken off it.
        if (step.State == RunTaskState.Skipped)
        {
            return RiskStepResult.Failed(RiskRefusal.TaskNotRunning);
        }

        step.State = done ? RunTaskState.Completed : RunTaskState.InProgress;
        step.CompletedAt = done ? timeProvider.GetUtcNow() : null;
        step.CompletedByUserId = done ? CurrentUser() : null;

        if (Trimmed(note) is string said)
        {
            step.Note = said;
        }

        step.UpdatedAt = timeProvider.GetUtcNow();
        record.UpdatedAt = timeProvider.GetUtcNow();

        await dbContext.SaveChangesAsync(cancellationToken);

        await notices.OnTaskAsync(record.RiskId, record.Snapshot.Title, step, cancellationToken);

        return RiskStepResult.Ok();
    }

    public async Task<RiskEntryResult> RemindAsync(
        string riskId,
        Guid taskId,
        RiskReminderRequest request,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        Found found = await FindAsync(riskId, viewer, cancellationToken);

        if (found.Entry is null)
        {
            return RiskEntryResult.Failed(found.Refusal);
        }

        if (found.Record is not WorkforceRiskRecord record)
        {
            return RiskEntryResult.Failed(RiskRefusal.TaskNotFound);
        }

        WorkforceRiskPlan? plan = await dbContext.WorkforceRiskPlans
            .FirstOrDefaultAsync(
                candidate => candidate.RecordId == record.Id
                    && dbContext.WorkforceRiskTasks.Any(task =>
                        task.Id == taskId && task.PlanId == candidate.Id),
                cancellationToken);

        WorkforceRiskTask? step = plan is null
            ? null
            : await dbContext.WorkforceRiskTasks
                .FirstOrDefaultAsync(task => task.Id == taskId, cancellationToken);

        if (plan is null || step is null)
        {
            return RiskEntryResult.Failed(RiskRefusal.TaskNotFound);
        }

        if (RowVersions.Stale(request.RowVersion, RowVersions.Of(dbContext, step)))
        {
            return RiskEntryResult.Failed(RiskRefusal.StaleVersion);
        }

        // Nudging finished work is how a register teaches people to ignore it.
        if (plan.CancelledAt is not null || RiskRegister.IsSettled(step.State))
        {
            return RiskEntryResult.Failed(RiskRefusal.TaskNotRunning);
        }

        if (request.Escalate && step.ReviewerEmployeeId is null)
        {
            return RiskEntryResult.Failed(RiskRefusal.NoReviewer);
        }

        if (!request.Escalate && step.AssigneeEmployeeId is null)
        {
            return RiskEntryResult.Failed(RiskRefusal.TaskUnassigned);
        }

        string? note = Trimmed(request.Note);

        Log(
            record,
            request.Escalate ? RiskEventAction.Escalated : RiskEventAction.ReminderSent,

            // Who it went to, on the record. "A reminder was sent" without a recipient is
            // a line nobody can act on three weeks later.
            note ?? $"To {(request.Escalate ? step.ReviewerName : step.AssigneeName)}",
            await ActorAsync(cancellationToken));

        record.UpdatedAt = timeProvider.GetUtcNow();

        await dbContext.SaveChangesAsync(cancellationToken);

        await notices.OnReminderAsync(
            riskId,
            found.Entry.Risk.Title,
            step,
            request.Escalate,
            note,
            cancellationToken);

        Found again = await FindAsync(riskId, viewer, cancellationToken);

        return again.Entry is null
            ? RiskEntryResult.Failed(again.Refusal)
            : RiskEntryResult.Ok(again.Entry);
    }

    public async Task<RiskEntryResult> CloseAsync(
        string riskId,
        RiskClosureRequest request,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        string? evidence = Trimmed(request.Evidence);

        // A closure with no evidence is the claim the client asked us to stop accepting:
        // "we dealt with it" is not a record of anything.
        if (evidence is null)
        {
            return RiskEntryResult.Failed(RiskRefusal.EvidenceRequired);
        }

        List<WorkforceRiskTask> stranded = [];

        RiskEntryResult result = await WriteAsync(
            riskId,
            request.RowVersion,
            viewer,
            decision =>
            {
                WorkforceRiskRecord record = decision.Record;

                if (record.ClosedAt is not null)
                {
                    return RiskRefusal.AlreadyClosed;
                }

                // The plan has to be finished first.
                //
                // Closing used to cancel whatever was running on its way out, so the work
                // was both unfinished and called off and the register reported the risk
                // resolved. The client's dialog has said "the result is verified before the
                // risk can be closed" from the start, and only the dialog checked it.
                //
                // Unless the rules no longer detect it: the problem went away before
                // anybody got round to the paperwork, which is the case this most often
                // meets. Holding the closure open until somebody ticks off steps for a risk
                // that has cleared itself is asking for a tidy-up of records nobody reads,
                // and it is the one state where cancelling the rest of the plan is right.
                //
                // Dismissing is deliberately not gated. "This is not a risk here" is a
                // judgement about the finding itself, and making somebody finish a plan
                // before they may say the plan was unnecessary is the wrong way round.
                if (decision.PlanState == RunState.Active && decision.Detected is not null)
                {
                    return RiskRefusal.PlanUnfinished;
                }

                record.ClosedByUserId = CurrentUser();
                record.ClosedAt = timeProvider.GetUtcNow();
                record.Outcome = request.Outcome;
                record.ClosureEvidence = evidence;

                // Measured at closure, not copied from the snapshot.
                //
                // decision.Snapshot falls back to the stored detection when the rule no
                // longer fires — which is the case that matters. A problem fixed before
                // anybody got round to closing the risk is absent from today's detection,
                // so the snapshot hands back the figure the risk *opened* with, before
                // equals after, and the register reports no improvement for the one risk
                // that was actually resolved. Measured is read whether or not the rule
                // still fires, so a cleared risk closes on its cleared figure.
                record.MetricAtClose = decision.Measured?.Value ?? decision.Snapshot.Metric?.Value;

                // Null where nothing fires, deliberately. The fingerprint answers "has the
                // evidence moved since we closed this"; copying the opening fingerprint
                // onto a cleared risk answers it wrongly, and the same problem returning
                // unchanged would read as still closed rather than as a recurrence.
                record.ClosureFingerprint = decision.Detected?.Fingerprint;

                // A dismissal that is then closed properly is no longer a dismissal.
                record.DismissedAt = null;
                record.DismissedByUserId = null;
                record.DismissReason = null;

                stranded.AddRange(CancelPlan(decision));
                Log(record, RiskEventAction.Closed, evidence, decision.Actor);

                return RiskRefusal.None;
            },
            cancellationToken);

        if (result.Succeeded)
        {
            await notices.OnPlanEndedAsync(stranded, cancellationToken);
        }

        return result;
    }

    public async Task<RiskEntryResult> DismissAsync(
        string riskId,
        RiskDismissRequest request,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        string? reason = Trimmed(request.Reason);

        if (reason is null)
        {
            return RiskEntryResult.Failed(RiskRefusal.ReasonRequired);
        }

        List<WorkforceRiskTask> stranded = [];

        RiskEntryResult result = await WriteAsync(
            riskId,
            request.RowVersion,
            viewer,
            decision =>
            {
                WorkforceRiskRecord record = decision.Record;

                if (record.ClosedAt is not null)
                {
                    return RiskRefusal.AlreadyClosed;
                }

                if (record.DismissedAt is not null)
                {
                    return RiskRefusal.AlreadyDismissed;
                }

                record.DismissedByUserId = CurrentUser();
                record.DismissedAt = timeProvider.GetUtcNow();
                record.DismissReason = reason;

                stranded.AddRange(CancelPlan(decision));
                Log(record, RiskEventAction.Dismissed, reason, decision.Actor);

                return RiskRefusal.None;
            },
            cancellationToken);

        if (result.Succeeded)
        {
            await notices.OnPlanEndedAsync(stranded, cancellationToken);
        }

        return result;
    }

    public async Task<RiskEntryResult> ReopenAsync(
        string riskId,
        RiskNoteRequest request,
        Viewer viewer,
        CancellationToken cancellationToken = default) =>
        await WriteAsync(
            riskId,
            request.RowVersion,
            viewer,
            decision =>
            {
                WorkforceRiskRecord record = decision.Record;

                if (record.ClosedAt is null && record.DismissedAt is null)
                {
                    return RiskRefusal.NotClosed;
                }

                Clear(record);
                Log(record, RiskEventAction.Reopened, Trimmed(request.Note), decision.Actor);

                return RiskRefusal.None;
            },
            cancellationToken);

    public async Task<RiskSettingsDto> SettingsAsync(CancellationToken cancellationToken = default)
    {
        // Projected, so xmin comes back with the row: this read never materialises a
        // tracked entity and the version is a shadow property.
        var stored = await dbContext.WorkforceRiskSettings
            .AsNoTracking()
            .Select(settings => new
            {
                settings.Thresholds,
                settings.UpdatedAt,
                Version = EF.Property<uint>(settings, "xmin"),
            })
            .FirstOrDefaultAsync(cancellationToken);

        return new RiskSettingsDto
        {
            Thresholds = stored?.Thresholds ?? RiskRuleSettings.Default,
            Rules = RiskRules.All,
            UpdatedAt = stored?.UpdatedAt,
            RowVersion = stored is null ? null : RowVersions.Format(stored.Version),
        };
    }

    public async Task<RiskSettingsResult> SaveSettingsAsync(
        RiskSettingsRequest request,
        CancellationToken cancellationToken = default)
    {
        RiskRuleSettings asked = request.Thresholds;

        // Bounds rather than silent clamping. A staffing floor of 400% or a negative
        // warning window is a form somebody filled in wrongly, and quietly correcting it
        // means the settings screen shows something nobody typed.
        if (asked.RtwWarningDays is < 0 or > 365
            || asked.ProbationWarningDays is < 0 or > 180
            || asked.SicknessRiseThreshold < 0m
            || asked.AttendanceFallThreshold < 0m
            || asked.UnderstaffedBelowPct is < 0m or > 100m
            || asked.DisabledRules.Any(rule => RiskRules.Find(rule) is null))
        {
            return RiskSettingsResult.Failed(RiskRefusal.InvalidThreshold);
        }

        WorkforceRiskSettings? stored = await dbContext.WorkforceRiskSettings
            .FirstOrDefaultAsync(cancellationToken);

        if (stored is not null
            && RowVersions.Stale(request.RowVersion, RowVersions.Of(dbContext, stored)))
        {
            return RiskSettingsResult.Failed(RiskRefusal.StaleVersion);
        }

        if (stored is null)
        {
            stored = new WorkforceRiskSettings
            {
                Id = Guid.NewGuid(),
                TenantId = currentTenant.TenantId ?? Guid.Empty,
            };

            dbContext.WorkforceRiskSettings.Add(stored);
        }

        // Replaced, not mutated: the jsonb comparer compares by serialising, and a
        // mutation in place leaves it seeing no change and the save doing nothing.
        stored.Thresholds = asked with
        {
            DisabledRules = [.. asked.DisabledRules.Distinct(StringComparer.Ordinal)],
        };

        stored.UpdatedByUserId = CurrentUser();
        stored.UpdatedAt = timeProvider.GetUtcNow();

        await dbContext.SaveChangesAsync(cancellationToken);

        return RiskSettingsResult.Ok(await SettingsAsync(cancellationToken));
    }

    // ── Detection ───────────────────────────────────────────────────────────

    private async Task<Run> DetectAsync(
        RiskRegisterQuery query,
        Viewer viewer,
        CancellationToken cancellationToken)
    {
        DateOnly today = await TodayAsync(cancellationToken);
        FigureRange range = BranchFigurePeriods.Of(query.Period, today);
        FigureRange previous = BranchFigurePeriods.Previous(range);

        RiskRuleSettings settings =
            (await dbContext.WorkforceRiskSettings
                .AsNoTracking()
                .FirstOrDefaultAsync(cancellationToken))?.Thresholds
            ?? RiskRuleSettings.Default;

        IReadOnlyList<Guid> reachable = await figures.ReachableAsync(viewer, cancellationToken);

        List<Guid> branchIds = query.BranchIds.Count == 0
            ? [.. reachable]
            : [.. reachable.Where(query.BranchIds.Contains)];

        List<RiskBranch> branches = await dbContext.Branches
            .AsNoTracking()
            .Where(branch => branchIds.Contains(branch.Id))
            .Select(branch => new RiskBranch
            {
                Id = branch.Id,
                Name = branch.Name,
                HeadcountTarget = branch.HeadcountTarget,

                // Off the whole register rather than through the caller's reach, for the
                // same reason the staffing indicator is. See B25.
                Posted = dbContext.Employees.Count(employee =>
                    employee.BranchId == branch.Id
                    && EmployeeLifecycle.InPost.Contains(employee.Status)),
            })
            .ToListAsync(cancellationToken);

        List<RiskSubject> people = await PeopleAsync(viewer, branchIds, cancellationToken);

        RiskDetectionInput input = new()
        {
            AsOf = today,
            Country = await CountryAsync(cancellationToken),
            Settings = settings,
            People = people,
            Branches = branches,
            Compliance = await ComplianceAsync(people, cancellationToken),
            Bradford = await BradfordAsync(viewer, cancellationToken),
            Figures = await FiguresAsync(branchIds, range, previous, viewer, cancellationToken),
            Targets = await TargetsAsync(cancellationToken),
        };

        return new Run
        {
            Today = today,
            Range = range,
            Settings = settings,
            BranchIds = branchIds,
            People = [.. people.Select(person => person.Id)],
            Risks = WorkforceRiskDetection.Detect(input),
            Measurements = WorkforceRiskDetection.Measure(input),
        };
    }

    private async Task<List<RiskSubject>> PeopleAsync(
        Viewer viewer,
        IReadOnlyList<Guid> branchIds,
        CancellationToken cancellationToken)
    {
        // Leavers are out. Their records stay; chasing a lapsed document on somebody who
        // left in March is noise, and the frontend's own engine drops them too.
        var rows = await reach.Of(viewer)
            .AsNoTracking()
            .Where(employee => EmployeeLifecycle.InPost.Contains(employee.Status)
                && (employee.BranchId == null || branchIds.Contains(employee.BranchId.Value)))
            .Select(employee => new
            {
                employee.Id,
                employee.FirstName,
                employee.LastName,
                employee.BranchId,
                employee.DepartmentId,
                employee.StartDate,
                employee.Status,
                employee.EmploymentType,
            })
            .ToListAsync(cancellationToken);

        List<Guid> ids = [.. rows.Select(row => row.Id)];

        Dictionary<Guid, string> departments = await dbContext.Departments
            .AsNoTracking()
            .ToDictionaryAsync(
                department => department.Id,
                department => department.Name,
                cancellationToken);

        // The probation length per employment type, read once rather than per person.
        Dictionary<EmploymentType, int> months = await ProbationMonthsAsync(cancellationToken);

        Dictionary<Guid, DateOnly> extended = ids.Count == 0
            ? []
            : (await dbContext.ProbationExtensions
                .AsNoTracking()
                .Where(extension => ids.Contains(extension.EmployeeId))
                .Select(extension => new { extension.EmployeeId, extension.NewEndDate })
                .ToListAsync(cancellationToken))
                .GroupBy(extension => extension.EmployeeId)
                .ToDictionary(
                    group => group.Key,
                    group => group.Max(extension => extension.NewEndDate));

        return
        [
            .. rows.Select(row => new RiskSubject
            {
                Id = row.Id,
                Name = $"{row.FirstName} {row.LastName}",
                BranchId = row.BranchId,
                DepartmentName = row.DepartmentId is Guid department
                    ? departments.GetValueOrDefault(department)
                    : null,
                ProbationEndDate = Probation.EndOf(
                    row.StartDate,
                    row.EmploymentType is EmploymentType type
                        ? months.GetValueOrDefault(type)
                        : 0,
                    extended.TryGetValue(row.Id, out DateOnly end) ? end : null),
                AwaitingProbationDecision = row.Status == EmployeeStatus.Probation,
            }),
        ];
    }

    private async Task<Dictionary<EmploymentType, int>> ProbationMonthsAsync(
        CancellationToken cancellationToken) =>
        (await dbContext.EmploymentTypeConfigs
            .AsNoTracking()
            .Where(config => config.IsActive)
            .OrderBy(config => config.Name)
            .Where(config => config.Kind != null)
            .Select(config => new { Kind = config.Kind!.Value, config.ProbationMonths })
            .ToListAsync(cancellationToken))
            .GroupBy(config => config.Kind)
            .ToDictionary(group => group.Key, group => group.First().ProbationMonths);

    // What is on each person's file and whether it is in order.
    //
    // The same two sources the compliance indicator sums — documents shared onto a file,
    // and background checks — but kept apart here, because the rules need to know which
    // is which: a right-to-work check is a legal obligation and a lapsed parking permit
    // is not.
    private async Task<IReadOnlyList<RiskComplianceItem>> ComplianceAsync(
        IReadOnlyList<RiskSubject> people,
        CancellationToken cancellationToken)
    {
        List<Guid> ids = [.. people.Select(person => person.Id)];

        if (ids.Count == 0)
        {
            return [];
        }

        var shares = await dbContext.DocumentShares
            .AsNoTracking()
            .Where(share => ids.Contains(share.EmployeeId))
            .Join(
                dbContext.HrDocuments.AsNoTracking().Where(document => !document.IsArchived
                    && document.TrashedAt == null),
                share => share.DocumentId,
                document => document.Id,
                (share, document) => new
                {
                    share.EmployeeId,
                    document.Name,
                    document.ReviewStatus,
                    document.ExpiryDate,
                })
            .ToListAsync(cancellationToken);

        var checks = await dbContext.EmployeeBackgroundChecks
            .AsNoTracking()
            .Where(check => ids.Contains(check.EmployeeId))
            .Select(check => new
            {
                check.EmployeeId,
                check.Kind,
                check.Status,
                check.ExpiresOn,
            })
            .ToListAsync(cancellationToken);

        return
        [
            .. shares.Select(share => new RiskComplianceItem
            {
                EmployeeId = share.EmployeeId,
                Label = Label(share.Name),
                Kind = RiskComplianceKind.Document,
                State = share.ReviewStatus switch
                {
                    DocumentReviewStatus.Rejected => RiskComplianceState.Rejected,
                    DocumentReviewStatus.AwaitingReview => RiskComplianceState.Pending,
                    _ => RiskComplianceState.InOrder,
                },
                ExpiresOn = share.ExpiryDate,
            }),
            .. checks.Select(check => new RiskComplianceItem
            {
                EmployeeId = check.EmployeeId,
                Label = CheckLabel(check.Kind),
                Kind = check.Kind == BackgroundCheckKind.RightToWork
                    ? RiskComplianceKind.RightToWork
                    : RiskComplianceKind.BackgroundCheck,
                State = check.Status switch
                {
                    BackgroundCheckStatus.Cleared => RiskComplianceState.InOrder,
                    BackgroundCheckStatus.Flagged => RiskComplianceState.Rejected,
                    BackgroundCheckStatus.Expired => RiskComplianceState.Expired,

                    // Abandoned, because the role changed or the person withdrew. Not a
                    // gap in anybody's file and not something to chase.
                    BackgroundCheckStatus.Withdrawn => RiskComplianceState.InOrder,
                    _ => RiskComplianceState.Pending,
                },
                ExpiresOn = check.ExpiresOn,
            }),
        ];
    }

    private async Task<IReadOnlyList<RiskBradfordRow>> BradfordAsync(
        Viewer viewer,
        CancellationToken cancellationToken)
    {
        // Only people the bands say need a conversation. Everybody else is monitoring,
        // and a register full of monitoring rows buries the handful that matter.
        IReadOnlyList<BradfordRowDto> board = await sickness.BradfordBoardAsync(
            new BradfordBoardQuery
            {
                AtLeast = BradfordAction.ManagerReview,
                Limit = 500,
            },
            viewer,
            cancellationToken);

        return
        [
            .. board.Select(row => new RiskBradfordRow
            {
                EmployeeId = row.EmployeeId,
                Score = row.Score,
                Spells = row.Spells,
                Days = row.Days,
                Action = row.Action,
            }),
        ];
    }

    private async Task<IReadOnlyList<RiskBranchFigures>> FiguresAsync(
        IReadOnlyList<Guid> branchIds,
        FigureRange range,
        FigureRange previous,
        Viewer viewer,
        CancellationToken cancellationToken)
    {
        if (branchIds.Count == 0)
        {
            return [];
        }

        BranchFiguresResult result = await figures.FiguresAsync(
            new BranchFiguresRequest
            {
                BranchIds = branchIds,
                Ranges =
                [
                    new FigureRangeRequest { Start = previous.Start, End = previous.End },
                    new FigureRangeRequest { Start = range.Start, End = range.End },
                ],
            },
            viewer,
            cancellationToken);

        if (!result.Succeeded || result.Figures is null)
        {
            return [];
        }

        // Matched on the start date rather than on position, so a change to how the
        // figures service orders its answer cannot silently swap this period with last.
        BranchFigurePeriodDto? now = result.Figures.Ranges
            .FirstOrDefault(period => period.Start == range.Start);

        BranchFigurePeriodDto? before = result.Figures.Ranges
            .FirstOrDefault(period => period.Start == previous.Start);

        if (now is null)
        {
            return [];
        }

        Dictionary<Guid, IReadOnlyDictionary<BranchKpi, decimal?>> was = before is null
            ? []
            : before.Branches
                .Where(row => row.BranchId is not null)
                .ToDictionary(row => row.BranchId!.Value, row => row.Values);

        return
        [
            .. now.Branches
                .Where(row => row.BranchId is not null)
                .Select(row => new RiskBranchFigures
                {
                    BranchId = row.BranchId!.Value,
                    Values = row.Values,
                    Previous = was.TryGetValue(
                        row.BranchId!.Value,
                        out IReadOnlyDictionary<BranchKpi, decimal?>? earlier)
                        ? earlier
                        : new Dictionary<BranchKpi, decimal?>(),
                }),
        ];
    }

    private async Task<IReadOnlyDictionary<BranchKpi, decimal>> TargetsAsync(
        CancellationToken cancellationToken)
    {
        Dictionary<BranchKpi, decimal>? saved = await dbContext.BranchPerformanceSettings
            .AsNoTracking()
            .Select(settings => settings.Targets)
            .FirstOrDefaultAsync(cancellationToken);

        Dictionary<BranchKpi, decimal> targets = new(BranchFigures.DefaultTargets());

        foreach ((BranchKpi kpi, decimal target) in saved ?? [])
        {
            targets[kpi] = target;
        }

        return targets;
    }

    // ── Merging detections with records ─────────────────────────────────────

    private async Task<IReadOnlyList<RiskEntryDto>> MergeAsync(
        Run run,
        CancellationToken cancellationToken)
    {
        Dictionary<string, DetectedRisk> detected = run.Risks
            .ToDictionary(risk => risk.Id, StringComparer.Ordinal);

        // Row versions are selected in the query, not read off the entity afterwards.
        // These reads never materialise a tracked entity, and xmin is a shadow property:
        // with AsNoTracking there is no entry to read it from.
        Dictionary<Guid, string> versions = [];

        var recordRows = await dbContext.WorkforceRiskRecords
            .AsNoTracking()
            .Select(record => new
            {
                Record = record,
                Version = EF.Property<uint>(record, "xmin"),
            })
            .ToListAsync(cancellationToken);

        List<WorkforceRiskRecord> records = [];

        foreach (var row in recordRows)
        {
            records.Add(row.Record);
            versions[row.Record.Id] = RowVersions.Format(row.Version);
        }

        List<Guid> recordIds = [.. records.Select(record => record.Id)];

        var planRows = recordIds.Count == 0
            ? []
            : await dbContext.WorkforceRiskPlans
                .AsNoTracking()
                .Where(plan => recordIds.Contains(plan.RecordId))
                .Select(plan => new
                {
                    Plan = plan,
                    Version = EF.Property<uint>(plan, "xmin"),
                })
                .ToListAsync(cancellationToken);

        foreach (var row in planRows)
        {
            versions[row.Plan.Id] = RowVersions.Format(row.Version);
        }

        Dictionary<Guid, List<WorkforceRiskPlan>> plans = planRows
            .GroupBy(row => row.Plan.RecordId)
            .ToDictionary(
                group => group.Key,
                group => group.Select(row => row.Plan).OrderBy(plan => plan.Attempt).ToList());

        List<Guid> planIds =
            [.. plans.Values.SelectMany(list => list).Select(plan => plan.Id)];

        var taskRows = planIds.Count == 0
            ? []
            : await dbContext.WorkforceRiskTasks
                .AsNoTracking()
                .Where(task => planIds.Contains(task.PlanId))
                .Select(task => new
                {
                    Task = task,
                    Version = EF.Property<uint>(task, "xmin"),
                })
                .ToListAsync(cancellationToken);

        foreach (var row in taskRows)
        {
            versions[row.Task.Id] = RowVersions.Format(row.Version);
        }

        Dictionary<Guid, List<WorkforceRiskTask>> tasks = taskRows
            .GroupBy(row => row.Task.PlanId)
            .ToDictionary(
                group => group.Key,
                group => group.Select(row => row.Task).OrderBy(task => task.Sequence).ToList());

        Dictionary<Guid, List<WorkforceRiskEvent>> events = recordIds.Count == 0
            ? []
            : (await dbContext.WorkforceRiskEvents
                .AsNoTracking()
                .Where(entry => recordIds.Contains(entry.RecordId))
                .ToListAsync(cancellationToken))
                .GroupBy(entry => entry.RecordId)
                .ToDictionary(group => group.Key, group => group.OrderBy(e => e.At).ToList());

        Dictionary<Guid, string> actors = await ActorsAsync(records, events, cancellationToken);

        Dictionary<string, WorkforceRiskRecord> byRiskId =
            records.ToDictionary(record => record.RiskId, StringComparer.Ordinal);

        List<RiskEntryDto> entries = [];

        foreach (DetectedRisk risk in run.Risks)
        {
            entries.Add(Entry(
                risk,
                risk,
                byRiskId.GetValueOrDefault(risk.Id),
                plans,
                tasks,
                events,
                actors,
                versions,
                run.Today));
        }

        // A risk HR acted on stays in the register after its rule stops firing: dropping
        // it would erase the very outcome the client wants recorded. Out of the caller's
        // reach is a different matter — that one is not theirs to see at all.
        foreach (WorkforceRiskRecord record in records)
        {
            if (detected.ContainsKey(record.RiskId) || !Reaches(record.Snapshot, run))
            {
                continue;
            }

            entries.Add(Entry(
                record.Snapshot,
                null,
                record,
                plans,
                tasks,
                events,
                actors,
                versions,
                run.Today));
        }

        return entries;
    }

    // Whether a kept-only record is this caller's business. Judged off the snapshot,
    // which is all there is once the rule has gone quiet.
    private static bool Reaches(DetectedRisk snapshot, Run run) =>
        snapshot.Affected.Scope switch
        {
            RiskScope.Employee => snapshot.Affected.Ids.All(run.People.Contains),
            RiskScope.Branch => snapshot.Affected.Ids.All(run.BranchIds.Contains),
            _ => true,
        };

    private RiskEntryDto Entry(
        DetectedRisk risk,
        DetectedRisk? detected,
        WorkforceRiskRecord? record,
        IReadOnlyDictionary<Guid, List<WorkforceRiskPlan>> plans,
        IReadOnlyDictionary<Guid, List<WorkforceRiskTask>> tasks,
        IReadOnlyDictionary<Guid, List<WorkforceRiskEvent>> events,
        IReadOnlyDictionary<Guid, string> actors,
        IReadOnlyDictionary<Guid, string> versions,
        DateOnly today)
    {
        List<WorkforceRiskPlan> history = record is null
            ? []
            : plans.GetValueOrDefault(record.Id) ?? [];

        WorkforceRiskPlan? current = history.Count == 0 ? null : history[^1];

        List<WorkforceRiskTask> currentTasks = current is null
            ? []
            : tasks.GetValueOrDefault(current.Id) ?? [];

        RunState? state = current is null
            ? null
            : RiskRegister.StateOf(currentTasks, current.CancelledAt);

        WorkforceRiskTask? lead = RiskRegister.LeadTask(currentTasks);

        List<WorkforceRiskEvent> log = record is null
            ? []
            : events.GetValueOrDefault(record.Id) ?? [];

        return new RiskEntryDto
        {
            Key = $"{currentTenant.TenantId}::{risk.Id}",
            RiskId = risk.Id,
            Risk = risk,
            Status = RiskRegister.Derive(detected, record, state, log.Count),
            Detected = detected is not null,
            Recommendation = record?.Recommendation ?? risk.RecommendedAction,
            RecommendationApprovedBy = record?.RecommendationApprovedByUserId is Guid approver
                ? actors.GetValueOrDefault(approver)
                : null,
            RecommendationApprovedAt = record?.RecommendationApprovedAt,
            Plan = current is null ? null : Plan(current, currentTasks, versions, today),
            PastPlans =
            [
                .. history
                    .Where(plan => current is null || plan.Id != current.Id)
                    .Select(plan => Plan(
                        plan, tasks.GetValueOrDefault(plan.Id) ?? [], versions, today)),
            ],
            Owner = lead?.AssigneeName,
            DueDate = lead?.DueOn,
            Overdue = lead is not null
                && RiskRegister.StatusOf(lead, today) == RunTaskStatus.Overdue,
            Escalated = lead is not null && RiskRegister.HasEscalated(lead, today),
            RecurrenceCount = record?.RecurrenceCount ?? 0,
            Dismissed = record?.DismissedAt is DateTimeOffset dismissedAt
                ? new RiskDismissalDto
                {
                    By = Name(actors, record.DismissedByUserId),
                    At = dismissedAt,
                    Reason = record.DismissReason ?? string.Empty,
                }
                : null,
            Closure = record?.ClosedAt is DateTimeOffset closedAt
                ? new RiskClosureDto
                {
                    By = Name(actors, record.ClosedByUserId),
                    At = closedAt,
                    Outcome = record.Outcome ?? RiskOutcome.Resolved,
                    Evidence = record.ClosureEvidence ?? string.Empty,
                    MetricAtOpen = record.Snapshot.Metric?.Value,
                    MetricAtClose = record.MetricAtClose,
                }
                : null,
            History =
            [
                .. log.Select(entry => new RiskEventDto
                {
                    Action = entry.Action,
                    Note = entry.Note,
                    By = entry.ByName,
                    At = entry.At,
                }),
            ],
            RowVersion = record is null ? null : versions.GetValueOrDefault(record.Id),
        };
    }

    private static RiskPlanDto Plan(
        WorkforceRiskPlan plan,
        IReadOnlyList<WorkforceRiskTask> tasks,
        IReadOnlyDictionary<Guid, string> versions,
        DateOnly today)
    {
        int settled = tasks.Count(task => RiskRegister.IsSettled(task.State));

        return new RiskPlanDto
        {
            Id = plan.Id,
            Attempt = plan.Attempt,
            Title = plan.Title,
            AnchorOn = plan.AnchorOn,
            State = RiskRegister.StateOf(tasks, plan.CancelledAt),
            CreatedAt = plan.CreatedAt,
            CancelledAt = plan.CancelledAt,
            Tasks =
            [
                .. tasks.Select(task => new RiskTaskDto
                {
                    Id = task.Id,
                    Sequence = task.Sequence,
                    Title = task.Title,
                    Description = task.Description,
                    Priority = task.Priority,
                    State = task.State,
                    Status = RiskRegister.StatusOf(task, today),
                    AssigneeEmployeeId = task.AssigneeEmployeeId,
                    AssigneeName = task.AssigneeName,
                    DueOn = task.DueOn,
                    EscalateAfterDays = task.EscalateAfterDays,
                    DaysOverdue = RiskRegister.DaysOverdue(task, today),
                    ReviewerEmployeeId = task.ReviewerEmployeeId,
                    ReviewerName = task.ReviewerName,
                    Escalated = RiskRegister.HasEscalated(task, today),
                    CompletedAt = task.CompletedAt,
                    Note = task.Note,
                    RowVersion = versions.GetValueOrDefault(task.Id, string.Empty),
                }),
            ],
            Tally = new RiskPlanTallyDto
            {
                Tasks = tasks.Count,
                Completed = tasks.Count(task => task.State == RunTaskState.Completed),
                Skipped = tasks.Count(task => task.State == RunTaskState.Skipped),
                Overdue = tasks.Count(task =>
                    RiskRegister.StatusOf(task, today) == RunTaskStatus.Overdue),
                PercentComplete = tasks.Count == 0
                    ? 0
                    : (int)Math.Round(
                        settled / (decimal)tasks.Count * 100m, MidpointRounding.AwayFromZero),
            },
            RowVersion = versions.GetValueOrDefault(plan.Id, string.Empty),
        };
    }

    private static RiskSummaryDto Summarise(IReadOnlyList<RiskEntryDto> entries)
    {
        List<RiskEntryDto> open = [.. entries.Where(entry => RiskRegister.IsOpen(entry.Status))];
        List<RiskEntryDto> closed = [.. entries.Where(entry => entry.Closure is not null)];

        List<decimal> durations =
        [
            .. closed
                .Select(entry => entry.History.Count > 0 && entry.Closure is not null
                    ? (decimal?)(entry.Closure.At - entry.History[0].At).TotalDays
                    : null)
                .OfType<decimal>(),
        ];

        List<RiskImprovementDto> improvements = [];

        foreach (RiskEntryDto entry in closed)
        {
            // Both ends from the closure, never from today's detection. The label and the
            // target describe the measure rather than measure anything, so they still come
            // off the risk.
            if (entry.Risk.Metric is not RiskMetric metric
                || entry.Closure?.MetricAtOpen is not decimal before
                || entry.Closure?.MetricAtClose is not decimal after)
            {
                continue;
            }

            // A target below the starting value means lower is better — overdue tasks,
            // sickness, outstanding documents.
            bool lowerIsBetter = metric.Target is decimal target && target < before;
            bool better = lowerIsBetter ? after < before : after > before;

            if (better)
            {
                improvements.Add(new RiskImprovementDto
                {
                    RiskId = entry.RiskId,
                    Title = entry.Risk.Title,
                    MetricLabel = metric.Label,
                    Before = before,
                    After = after,
                });
            }
        }

        return new RiskSummaryDto
        {
            Open = open.Count,
            OpenByKind = new Dictionary<RiskKind, int>
            {
                [RiskKind.ExistingProblem] =
                    open.Count(entry => entry.Risk.Kind == RiskKind.ExistingProblem),
                [RiskKind.EmergingRisk] =
                    open.Count(entry => entry.Risk.Kind == RiskKind.EmergingRisk),
                [RiskKind.Improvement] =
                    open.Count(entry => entry.Risk.Kind == RiskKind.Improvement),
            },
            InAction = entries.Count(entry => entry.Status == RiskStatus.InAction),
            OverdueActions = entries.Count(entry =>
                entry.Status == RiskStatus.InAction && entry.Overdue),
            AwaitingClosure = entries.Count(entry => entry.Status == RiskStatus.AwaitingClosure),
            Closed = entries.Count(entry => entry.Status == RiskStatus.Closed),
            MeanDaysToResolve = durations.Count == 0
                ? null
                : Math.Round(durations.Sum() / durations.Count, 1, MidpointRounding.AwayFromZero),
            Recurring = entries.Count(entry => entry.RecurrenceCount > 0),
            Improvements = improvements,
        };
    }

    // Open work first, then whatever is late, then by priority — the frontend's own
    // ordering, so the two registers read the same way.
    private static IEnumerable<RiskEntryDto> Order(IEnumerable<RiskEntryDto> entries) =>
        entries
            .OrderByDescending(entry => RiskRegister.IsOpen(entry.Status))
            .ThenByDescending(entry => entry.Overdue)
            .ThenBy(entry => RiskRules.Rank(entry.Risk.Priority))
            .ThenBy(entry => RiskRules.Rank(entry.Risk.Kind))
            .ThenBy(entry => entry.Risk.Title, StringComparer.Ordinal)
            .ThenBy(entry => entry.RiskId, StringComparer.Ordinal);

    // ── Writes ──────────────────────────────────────────────────────────────

    // Every write takes the same shape: find the risk, make sure it is this caller's to
    // act on, write the record if this is the first thing anybody has done about it, run
    // the decision, save, and answer with the row as it now stands.
    private async Task<RiskEntryResult> WriteAsync(
        string riskId,
        string? rowVersion,
        Viewer viewer,
        Func<Decision, RiskRefusal> decide,
        CancellationToken cancellationToken)
    {
        Run run = await DetectAsync(new RiskRegisterQuery(), viewer, cancellationToken);

        DetectedRisk? detected = run.Risks
            .FirstOrDefault(risk => string.Equals(risk.Id, riskId, StringComparison.Ordinal));

        WorkforceRiskRecord? record = await dbContext.WorkforceRiskRecords
            .FirstOrDefaultAsync(
                candidate => candidate.RiskId == riskId, cancellationToken);

        if (detected is null && record is null)
        {
            return RiskEntryResult.Failed(RiskRefusal.NotFound);
        }

        if (detected is null && record is not null && !Reaches(record.Snapshot, run))
        {
            return RiskEntryResult.Failed(RiskRefusal.NotAllowed);
        }

        if (record is not null
            && RowVersions.Stale(rowVersion, RowVersions.Of(dbContext, record)))
        {
            return RiskEntryResult.Failed(RiskRefusal.StaleVersion);
        }

        if (record is null)
        {
            record = new WorkforceRiskRecord
            {
                Id = Guid.NewGuid(),
                TenantId = currentTenant.TenantId ?? Guid.Empty,
                RiskId = riskId,
                RuleId = detected!.RuleId,
                Snapshot = detected,
                CreatedAt = timeProvider.GetUtcNow(),
                UpdatedAt = timeProvider.GetUtcNow(),
            };

            dbContext.WorkforceRiskRecords.Add(record);
        }

        // The plan in force, loaded here and tracked, so a decision can read its state
        // and cancel it without a synchronous query from inside the callback.
        WorkforceRiskPlan? plan = await dbContext.WorkforceRiskPlans
            .Where(candidate => candidate.RecordId == record.Id)
            .OrderByDescending(candidate => candidate.Attempt)
            .FirstOrDefaultAsync(cancellationToken);

        List<WorkforceRiskTask> tasks = plan is null
            ? []
            : await dbContext.WorkforceRiskTasks
                .Where(task => task.PlanId == plan.Id)
                .OrderBy(task => task.Sequence)
                .ToListAsync(cancellationToken);

        RiskRefusal refusal = decide(new Decision
        {
            Record = record,
            Detected = detected,
            Plan = plan,
            Tasks = tasks,
            PlanState = plan is null ? null : RiskRegister.StateOf(tasks, plan.CancelledAt),
            Actor = await ActorAsync(cancellationToken),
            Measured = run.Measurements.TryGetValue(riskId, out RiskMetric? measured)
                ? measured
                : null,
        });

        if (refusal != RiskRefusal.None)
        {
            // Nothing is saved, including the record this call would have written. A
            // refused action must not leave a row behind saying somebody acted.
            dbContext.ChangeTracker.Clear();

            return RiskEntryResult.Failed(refusal);
        }

        record.UpdatedAt = timeProvider.GetUtcNow();

        await dbContext.SaveChangesAsync(cancellationToken);

        Found found = await FindAsync(riskId, viewer, cancellationToken);

        return found.Entry is null
            ? RiskEntryResult.Failed(found.Refusal)
            : RiskEntryResult.Ok(found.Entry);
    }

    private async Task<Found> FindAsync(
        string riskId,
        Viewer viewer,
        CancellationToken cancellationToken)
    {
        Run run = await DetectAsync(new RiskRegisterQuery(), viewer, cancellationToken);

        IReadOnlyList<RiskEntryDto> entries = await MergeAsync(run, cancellationToken);

        RiskEntryDto? entry = entries
            .FirstOrDefault(row => string.Equals(row.RiskId, riskId, StringComparison.Ordinal));

        if (entry is null)
        {
            return new Found { Refusal = RiskRefusal.NotFound };
        }

        WorkforceRiskRecord? record = await dbContext.WorkforceRiskRecords
            .FirstOrDefaultAsync(candidate => candidate.RiskId == riskId, cancellationToken);

        return new Found { Refusal = RiskRefusal.None, Entry = entry, Record = record };
    }

    private void Log(
        WorkforceRiskRecord record,
        RiskEventAction action,
        string? note,
        string actor) =>
        dbContext.WorkforceRiskEvents.Add(new WorkforceRiskEvent
        {
            Id = Guid.NewGuid(),
            TenantId = record.TenantId,
            RecordId = record.Id,
            Action = action,
            Note = note,
            ByUserId = CurrentUser(),

            // Copied, not joined. A history that reads "deleted user" a year later
            // explains nothing, and these rows outlive accounts.
            ByName = actor,
            At = timeProvider.GetUtcNow(),
        });

    private async Task<string> ActorAsync(CancellationToken cancellationToken)
    {
        if (CurrentUser() is not Guid userId)
        {
            return "Somebody";
        }

        string? name = await dbContext.Users
            .AsNoTracking()
            .Where(user => user.Id == userId)
            .Select(user => user.FirstName + " " + user.LastName)
            .FirstOrDefaultAsync(cancellationToken);

        return string.IsNullOrWhiteSpace(name) ? "Somebody" : name.Trim();
    }

    // Back onto the register. The closure and the dismissal both go; the recurrence
    // count does not, because it is the history of how often this has happened.
    private static void Clear(WorkforceRiskRecord record)
    {
        record.RecurrenceCount += 1;
        record.ClosedAt = null;
        record.ClosedByUserId = null;
        record.Outcome = null;
        record.ClosureEvidence = null;
        record.ClosureFingerprint = null;
        record.DismissedAt = null;
        record.DismissedByUserId = null;
        record.DismissReason = null;
    }

    // Recording an outcome ends the work. A plan left running behind a closed risk would
    // block the next one and would sit in somebody's list for ever, so the unfinished
    // steps are cancelled — which is the honest word for what happened to them.
    // Returns the steps the cancellation stranded, so the caller can take back their
    // notices and their task rows once the save has gone through. Empty when there was no
    // running plan to cancel.
    private IReadOnlyList<WorkforceRiskTask> CancelPlan(Decision decision)
    {
        if (decision.Plan is not WorkforceRiskPlan plan
            || decision.PlanState != RunState.Active)
        {
            return [];
        }

        plan.CancelledAt = timeProvider.GetUtcNow();
        plan.CancelledByUserId = CurrentUser();
        plan.UpdatedAt = timeProvider.GetUtcNow();

        return decision.Tasks;
    }

    // ── Lookups ─────────────────────────────────────────────────────────────

    // Everybody who may be given a step of the plan: people this caller reaches and who
    // are in post. Assigning work to somebody out of reach would be a quiet way to find
    // out a name that is not yours to know.
    private async Task<Dictionary<Guid, string>> NamesAsync(
        IReadOnlyCollection<Guid> ids,
        Viewer viewer,
        CancellationToken cancellationToken) =>
        ids.Count == 0
            ? []
            : await reach.Of(viewer)
                .AsNoTracking()
                .Where(employee => ids.Contains(employee.Id)
                    && EmployeeLifecycle.InPost.Contains(employee.Status))
                .ToDictionaryAsync(
                    employee => employee.Id,
                    employee => employee.FirstName + " " + employee.LastName,
                    cancellationToken);

    private async Task<Dictionary<Guid, string>> ActorsAsync(
        IReadOnlyList<WorkforceRiskRecord> records,
        IReadOnlyDictionary<Guid, List<WorkforceRiskEvent>> events,
        CancellationToken cancellationToken)
    {
        List<Guid> ids =
        [
            .. records
                .SelectMany(record => new[]
                {
                    record.ClosedByUserId,
                    record.DismissedByUserId,
                    record.RecommendationApprovedByUserId,
                })
                .Concat(events.Values.SelectMany(list => list.Select(entry => entry.ByUserId)))
                .OfType<Guid>()
                .Distinct(),
        ];

        return ids.Count == 0
            ? []
            : await dbContext.Users
                .AsNoTracking()
                .Where(user => ids.Contains(user.Id))
                .ToDictionaryAsync(
                    user => user.Id,
                    user => user.FirstName + " " + user.LastName,
                    cancellationToken);
    }

    private static string Name(IReadOnlyDictionary<Guid, string> actors, Guid? userId) =>
        userId is Guid id ? actors.GetValueOrDefault(id, "Somebody") : "Somebody";

    private Guid? CurrentUser() =>
        Guid.TryParse(requestContext.UserId, out Guid userId) ? userId : null;

    private static string? Trimmed(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    // Bundle documents read "Arjun Taylor — Passport"; the person is named elsewhere on
    // the risk, so the evidence shows the document rather than repeating them.
    private static string Label(string name)
    {
        string[] parts = name.Split(" — ");

        return parts.Length > 1 ? string.Join(" — ", parts[1..]) : name;
    }

    private static string CheckLabel(BackgroundCheckKind kind) => kind switch
    {
        BackgroundCheckKind.DbsBasic => "DBS check (basic)",
        BackgroundCheckKind.DbsStandard => "DBS check (standard)",
        BackgroundCheckKind.DbsEnhanced => "DBS check (enhanced)",
        BackgroundCheckKind.RightToWork => "Right-to-work check",
        BackgroundCheckKind.Reference => "Reference",
        BackgroundCheckKind.IdentityVerification => "Identity verification",
        BackgroundCheckKind.CreditCheck => "Credit check",
        BackgroundCheckKind.PoliceReport => "Police report",
        BackgroundCheckKind.MedicalScreening => "Medical screening",
        BackgroundCheckKind.QualificationCheck => "Qualification check",
        _ => "Background check",
    };

    private async Task<string?> CountryAsync(CancellationToken cancellationToken)
    {
        if (currentTenant.TenantId is not Guid tenantId)
        {
            return null;
        }

        CountryCode code = await dbContext.Tenants
            .AsNoTracking()
            .Where(tenant => tenant.Id == tenantId)
            .Select(tenant => tenant.CountryCode)
            .FirstOrDefaultAsync(cancellationToken);

        return code.Value;
    }

    // The company's own date. Whether a probation ended turns over at midnight where
    // they work, not at midnight UTC.
    private async Task<DateOnly> TodayAsync(CancellationToken cancellationToken)
    {
        if (currentTenant.TenantId is not Guid tenantId)
        {
            return TenantClock.DayOf(timeProvider.GetUtcNow(), null);
        }

        TenantSettings? settings = await dbContext.Tenants
            .AsNoTracking()
            .Where(tenant => tenant.Id == tenantId)
            .Select(tenant => tenant.Settings)
            .FirstOrDefaultAsync(cancellationToken);

        return TenantClock.DayOf(timeProvider.GetUtcNow(), settings?.TimeZoneId);
    }

    private sealed record Run
    {
        public required DateOnly Today { get; init; }

        public required FigureRange Range { get; init; }

        public required RiskRuleSettings Settings { get; init; }

        public required IReadOnlyList<Guid> BranchIds { get; init; }

        public required IReadOnlyList<Guid> People { get; init; }

        public required IReadOnlyList<DetectedRisk> Risks { get; init; }

        // Every measurable rule's current figure, firing or not. Risks tells you what is
        // wrong; this tells you where a number stands, which is what a closure records.
        public required IReadOnlyDictionary<string, RiskMetric> Measurements { get; init; }
    }

    // Everything one decision needs: the record it writes to, today's detection where
    // the rule still fires, the plan in force, and who is acting.
    private sealed record Decision
    {
        public required WorkforceRiskRecord Record { get; init; }

        public DetectedRisk? Detected { get; init; }

        public WorkforceRiskPlan? Plan { get; init; }

        public IReadOnlyList<WorkforceRiskTask> Tasks { get; init; } = [];

        public RunState? PlanState { get; init; }

        public required string Actor { get; init; }

        // This rule's figure as it stands now, read whether or not the rule still fires.
        // Null only where the rule has no figure to read — right to work, probation.
        public RiskMetric? Measured { get; init; }

        // The detection where there is one, and otherwise what was kept.
        public DetectedRisk Snapshot => Detected ?? Record.Snapshot;

        public RiskStatus Status =>
            RiskRegister.Derive(Detected, Record, PlanState, 1);
    }

    private sealed record Found
    {
        public required RiskRefusal Refusal { get; init; }

        public RiskEntryDto? Entry { get; init; }

        public WorkforceRiskRecord? Record { get; init; }
    }
}
