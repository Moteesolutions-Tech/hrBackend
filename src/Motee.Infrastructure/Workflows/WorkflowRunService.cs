using Microsoft.EntityFrameworkCore;
using Motee.Application.Common;
using Motee.Application.Tenancy;
using Motee.Application.Workflows;
using Motee.Domain.Workflows;
using Motee.Infrastructure.Common;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Workflows;

// Workflows that are running.
//
// Nothing here writes a blocked flag or a run status: both are read off the
// task rows on the way out. The client keeps them in the rows and re-derives
// them with a cascade after every change, which is a figure that goes stale and
// a step every future call site has to remember.
internal sealed class WorkflowRunService(
    MoteeDbContext dbContext,
    ICurrentTenant currentTenant,
    ICurrentEmployee currentEmployee,
    IRequestContext requestContext,

    // The narrow interface, not IOnboardingService: onboarding starts runs through the
    // trigger, so depending on the whole service here would be a circle.
    Application.Onboarding.IOnboardingCompletion onboarding,
    TimeProvider timeProvider) : IWorkflowRunService
{
    private readonly TenantCalendar _calendar = new(dbContext, currentTenant, timeProvider);

    public async Task<PagedResult<RunRowDto>> ListAsync(
        RunQuery query,
        CancellationToken cancellationToken = default)
    {
        IQueryable<WorkflowRun> runs = dbContext.WorkflowRuns.AsNoTracking();

        if (query.WorkflowId is Guid workflowId)
        {
            runs = runs.Where(run => run.WorkflowId == workflowId);
        }

        if (query.SubjectKind is RunSubjectKind subjectKind)
        {
            runs = runs.Where(run => run.SubjectKind == subjectKind);
        }

        if (query.SubjectId is Guid subjectId)
        {
            runs = runs.Where(run => run.SubjectId == subjectId);
        }

        if (query.AssigneeEmployeeId is Guid assignee)
        {
            runs = runs.Where(run => dbContext.RunTasks.Any(task =>
                task.RunId == run.Id && task.AssigneeEmployeeId == assignee));
        }

        // Cancelled is a column; finished is a question about the work, so it
        // is asked of the tasks rather than of a stored status.
        if (query.State is RunState state)
        {
            runs = state switch
            {
                RunState.Cancelled => runs.Where(run => run.CancelledAt != null),

                RunState.Completed => runs.Where(run =>
                    run.CancelledAt == null
                    && !dbContext.RunTasks.Any(task =>
                        task.RunId == run.Id
                        && task.State != RunTaskState.Completed
                        && task.State != RunTaskState.Skipped)),

                _ => runs.Where(run =>
                    run.CancelledAt == null
                    && dbContext.RunTasks.Any(task =>
                        task.RunId == run.Id
                        && task.State != RunTaskState.Completed
                        && task.State != RunTaskState.Skipped)),
            };
        }

        if (query.OverdueOnly == true)
        {
            DateOnly today = await _calendar.TodayAsync(cancellationToken);

            runs = runs.Where(run =>
                run.CancelledAt == null
                && dbContext.RunTasks.Any(task =>
                    task.RunId == run.Id
                    && task.State != RunTaskState.Completed
                    && task.State != RunTaskState.Skipped
                    && task.State != RunTaskState.AwaitingApproval
                    && task.DueOn < today));
        }

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            string pattern = $"%{Escaped(query.Search.Trim())}%";

            runs = runs.Where(run =>
                EF.Functions.ILike(run.SubjectName, pattern, "\\")
                || EF.Functions.ILike(run.WorkflowTitle, pattern, "\\"));
        }

        int total = await runs.CountAsync(cancellationToken);

        List<WorkflowRun> page = await runs
            .OrderByDescending(run => run.StartedAt)
            .Skip(query.Skip)
            .Take(query.PageSize)
            .ToListAsync(cancellationToken);

        return new PagedResult<RunRowDto>
        {
            Items = await RowsAsync(page, cancellationToken),
            Page = query.Page,
            PageSize = query.PageSize,
            TotalItems = total,
        };
    }

    public async Task<RunDto?> GetAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        WorkflowRun? run = await dbContext.WorkflowRuns
            .AsNoTracking()
            .FirstOrDefaultAsync(row => row.Id == id, cancellationToken);

        return run is null ? null : await DescribeAsync(run, cancellationToken);
    }

    public async Task<MyWorkDto> MyWorkAsync(CancellationToken cancellationToken = default)
    {
        Guid? me = await currentEmployee.IdAsync(cancellationToken);

        if (me is not Guid employeeId)
        {
            return new MyWorkDto { Todo = [], Review = [], Others = [] };
        }

        DateOnly today = await _calendar.TodayAsync(cancellationToken);

        // Only runs still going: finished and cancelled work is not somebody's
        // to do.
        List<WorkflowRun> runs = await dbContext.WorkflowRuns
            .AsNoTracking()
            .Where(run => run.CancelledAt == null)
            .ToListAsync(cancellationToken);

        List<Guid> runIds = [.. runs.Select(run => run.Id)];

        List<RunTask> tasks = await dbContext.RunTasks
            .AsNoTracking()
            .Where(task => runIds.Contains(task.RunId))
            .ToListAsync(cancellationToken);

        Dictionary<Guid, WorkflowRun> byId = [];

        foreach (WorkflowRun run in runs)
        {
            byId[run.Id] = run;
        }

        List<WorkItemDto> todo = [];
        List<WorkItemDto> review = [];
        List<WorkItemDto> queue = [];
        List<WorkItemDto> others = [];

        // Which department each run is scoped to, so a queue is offered to the holders
        // it was meant for rather than to every holder in the company.
        Dictionary<Guid, Guid?> scopes = await ScopesAsync(runs, cancellationToken);

        // Asked once per access level and scope, not once per task.
        Dictionary<(Guid Level, Guid? Scope), bool> holds = [];

        foreach (RunTask task in tasks)
        {
            if (RunProgress.IsSettled(task.State))
            {
                continue;
            }

            if (byId.GetValueOrDefault(task.RunId) is not WorkflowRun run)
            {
                continue;
            }

            IReadOnlyList<RunTask> siblings =
                [.. tasks.Where(other => other.RunId == task.RunId)];

            WorkItemDto item = Item(run, task, siblings, today);
            Guid? scope = scopes.GetValueOrDefault(run.Id);

            // Work handed in is the reviewer's, not the doer's. It leaves the
            // list of whoever did it rather than sitting there looking
            // outstanding, which is the whole point of having a reviewer.
            if (task.State == RunTaskState.AwaitingApproval)
            {
                bool mineToSignOff = task.ReviewerEmployeeId == employeeId
                    || (task.HasReviewer
                        && task.ReviewerEmployeeId is null
                        && task.ReviewerAccessLevelId is Guid reviewLevel

                        // Not the person who did it: signing off your own work is the
                        // one thing a reviewer exists to prevent.
                        && task.AssigneeEmployeeId != employeeId
                        && await HoldsAsync(
                            holds, employeeId, reviewLevel, scope, cancellationToken));

                if (mineToSignOff)
                {
                    review.Add(item);
                }
                else if (task.AssigneeEmployeeId == employeeId)
                {
                    // Theirs to watch rather than to do: they can see it is
                    // waiting without being told to act on it.
                    others.Add(item);
                }

                continue;
            }

            if (task.AssigneeEmployeeId == employeeId)
            {
                todo.Add(item);
            }
            else if (RunProgress.IsQueued(task)
                && await HoldsAsync(
                    holds, employeeId, task.AssigneeAccessLevelId!.Value, scope,
                    cancellationToken))
            {
                // Nobody's yet, and theirs to take. Kept apart from Todo because it is
                // not an instruction: somebody else may well pick it up first, and a
                // queue of twenty in a to-do list reads as twenty things owed.
                queue.Add(item);
            }
            else if (await IsInvolvedAsync(
                holds, siblings, employeeId, scope, cancellationToken))
            {
                // Somebody else's step on a run this person is also on, so a
                // line manager can see what is holding their hire up.
                others.Add(item);
            }
        }

        return new MyWorkDto
        {
            EmployeeId = employeeId,
            Todo = Ordered(todo),
            Review = Ordered(review),
            Queue = Ordered(queue),
            Others = Ordered(others),
        };
    }

    public async Task<RunResult> StartAsync(
        StartRunRequest request,
        CancellationToken cancellationToken = default)
    {
        Workflow? workflow = await dbContext.Workflows
            .AsNoTracking()
            .FirstOrDefaultAsync(row => row.Id == request.WorkflowId, cancellationToken);

        if (workflow is null)
        {
            return RunResult.Failed(WorkflowOutcome.NotFound);
        }

        DateOnly today = await _calendar.TodayAsync(cancellationToken);

        // The status exists so a half-written workflow is not live, and the
        // effective date so a version written for next quarter does not fire
        // today. The client's listener checks neither.
        if (!WorkflowRules.IsRunnable(workflow, today))
        {
            return RunResult.Refused(
                WorkflowRefusal.NotRunnable,
                workflow.Status == WorkflowStatus.Active
                    ? $"This workflow does not take effect until {workflow.EffectiveFrom:d MMMM yyyy}."
                    : "Only an active workflow can be started.");
        }

        // Starting the same workflow for the same subject twice hands back the
        // run already there, so a trigger that fires twice does not duplicate
        // somebody's work.
        WorkflowRun? existing = await dbContext.WorkflowRuns
            .AsNoTracking()
            .FirstOrDefaultAsync(
                row => row.WorkflowId == request.WorkflowId
                    && row.SubjectKind == request.SubjectKind
                    && row.SubjectId == request.SubjectId,
                cancellationToken);

        if (existing is not null)
        {
            return RunResult.Ok(await DescribeAsync(existing, cancellationToken));
        }

        List<WorkflowTask> template = await dbContext.WorkflowTasks
            .AsNoTracking()
            .Where(task => task.WorkflowId == workflow.Id)
            .OrderBy(task => task.Sequence)
            .ToListAsync(cancellationToken);

        if (template.Count == 0)
        {
            return RunResult.Refused(
                WorkflowRefusal.NoTasks, "This workflow has no work in it.");
        }

        DateTimeOffset now = timeProvider.GetUtcNow();
        DateOnly anchor = request.AnchorOn ?? today;

        IReadOnlyList<WorkflowCondition> context = [.. (request.Context ?? []).Distinct()];

        WorkflowRun run = new()
        {
            Id = Guid.NewGuid(),
            TenantId = workflow.TenantId,
            WorkflowId = workflow.Id,

            // Captured, so a template edit cannot rewrite what this run was
            // planned against.
            WorkflowTitle = workflow.Title,
            WorkflowVersion = workflow.Version,
            Trigger = request.Trigger,
            SubjectKind = request.SubjectKind,
            SubjectId = request.SubjectId,
            SubjectName = await SubjectNameAsync(request, cancellationToken),
            AnchorOn = anchor,
            Context = [.. context],

            // Nobody, when a lifecycle event started it. The trigger beside this
            // records why the run exists, which is the useful fact; naming whoever
            // happened to be making the request that hired somebody would attribute
            // their onboarding checklist to them, and a run held by its own offset and
            // started hours later by a job has no such person at all. Null for the
            // system is the same answer the cancelled-by field gives.
            StartedByUserId = request.Trigger is null ? UserId() : null,
            StartedAt = now,
            UpdatedAt = now,
        };

        List<RunTask> tasks = await MaterialiseAsync(
            run, template, context, now, cancellationToken);

        dbContext.WorkflowRuns.Add(run);
        dbContext.RunTasks.AddRange(tasks);

        await dbContext.SaveChangesAsync(cancellationToken);

        return RunResult.Ok(await DescribeAsync(run, cancellationToken));
    }

    public Task<RunResult> StartTaskAsync(
        Guid runId,
        Guid taskId,
        CancellationToken cancellationToken = default) =>
        MoveAsync(runId, taskId, RunTaskAction.Start, null, cancellationToken);

    public Task<RunResult> SubmitTaskAsync(
        Guid runId,
        Guid taskId,
        string? note,
        CancellationToken cancellationToken = default) =>
        MoveAsync(runId, taskId, RunTaskAction.Submit, note, cancellationToken);

    public Task<RunResult> ApproveTaskAsync(
        Guid runId,
        Guid taskId,
        string? note,
        CancellationToken cancellationToken = default) =>
        MoveAsync(runId, taskId, RunTaskAction.Approve, note, cancellationToken);

    public Task<RunResult> RejectTaskAsync(
        Guid runId,
        Guid taskId,
        string? note,
        CancellationToken cancellationToken = default) =>
        MoveAsync(runId, taskId, RunTaskAction.Reject, note, cancellationToken);

    public Task<RunResult> SkipTaskAsync(
        Guid runId,
        Guid taskId,
        string? note,
        CancellationToken cancellationToken = default) =>
        MoveAsync(runId, taskId, RunTaskAction.Skip, note, cancellationToken);

    // Taking a task out of its queue. The first holder to ask owns it.
    //
    // The claim is a conditional update rather than a read, a check and a write: two
    // people pressing at the same moment is the normal case for a queue, not a rare
    // one, and the loser has to be told rather than quietly overwriting the winner.
    public async Task<RunResult> ClaimTaskAsync(
        Guid runId,
        Guid taskId,
        CancellationToken cancellationToken = default)
    {
        (WorkflowRun? run, RunTask? task) =
            await FindAsync(runId, taskId, cancellationToken);

        if (run is null || task is null)
        {
            return RunResult.Failed(WorkflowOutcome.NotFound);
        }

        if (run.CancelledAt is not null)
        {
            return RunResult.Refused(
                WorkflowRefusal.NotRunnable, "This run was cancelled.");
        }

        if (RunProgress.IsSettled(task.State))
        {
            return RunResult.Refused(
                WorkflowRefusal.NotRunnable, "This work is already finished.");
        }

        if (!RunProgress.IsQueued(task))
        {
            return RunResult.Refused(
                WorkflowRefusal.AlreadyClaimed,
                task.AssigneeEmployeeId is null
                    ? "This task is not in a queue anybody can claim."
                    : $"{task.AssigneeName} is already doing this.");
        }

        return await TakeAsync(run, task, cancellationToken)
            ?? RunResult.Ok(await DescribeAsync(run, cancellationToken));
    }

    // The claim itself, for a task already known to be in a queue. Null means it is
    // theirs; anything else is why it is not.
    private async Task<RunResult?> TakeAsync(
        WorkflowRun run,
        RunTask task,
        CancellationToken cancellationToken)
    {
        if (await currentEmployee.IdAsync(cancellationToken) is not Guid me)
        {
            return RunResult.Failed(WorkflowOutcome.EmployeeNotFound);
        }

        if (!await HoldsAsync(me, task.AssigneeAccessLevelId!.Value, run, cancellationToken))
        {
            return RunResult.Refused(
                WorkflowRefusal.NotYours,
                $"This is {task.AssigneeName}'s to pick up.");
        }

        DateTimeOffset now = timeProvider.GetUtcNow();
        string name = (await NamesAsync([me], cancellationToken))
            .GetValueOrDefault(me) ?? task.AssigneeName;

        // Conditional on nobody having taken it in the meantime: the database decides
        // the winner, and a second claim updates no rows.
        int claimed = await dbContext.RunTasks
            .Where(row => row.Id == task.Id && row.AssigneeEmployeeId == null)
            .ExecuteUpdateAsync(
                update => update
                    .SetProperty(row => row.AssigneeEmployeeId, me)
                    .SetProperty(row => row.AssigneeName, name)
                    .SetProperty(row => row.ClaimedAt, now)
                    .SetProperty(row => row.UpdatedAt, now),
                cancellationToken);

        if (claimed == 0)
        {
            return RunResult.Refused(
                WorkflowRefusal.AlreadyClaimed, "Somebody else has just taken this.");
        }

        // The tracked copy is behind the update above, which went straight to the row.
        await dbContext.Entry(task).ReloadAsync(cancellationToken);

        return null;
    }

    // Putting it back. Theirs alone to give up: anybody else moving it is a reassignment,
    // which is HR's control and says who took it off them.
    public async Task<RunResult> ReleaseTaskAsync(
        Guid runId,
        Guid taskId,
        CancellationToken cancellationToken = default)
    {
        (WorkflowRun? run, RunTask? task) =
            await FindAsync(runId, taskId, cancellationToken);

        if (run is null || task is null)
        {
            return RunResult.Failed(WorkflowOutcome.NotFound);
        }

        if (run.CancelledAt is not null)
        {
            return RunResult.Refused(
                WorkflowRefusal.NotRunnable, "This run was cancelled.");
        }

        if (task.AssigneeKind != AssigneeKind.AccessLevel
            || task.AssigneeAccessLevelId is not Guid levelId)
        {
            return RunResult.Refused(
                WorkflowRefusal.NotYours,
                "This task was given to somebody in particular, so there is no queue to "
                    + "put it back into.");
        }

        if (await currentEmployee.IdAsync(cancellationToken) is not Guid me
            || task.AssigneeEmployeeId != me)
        {
            return RunResult.Refused(
                WorkflowRefusal.NotYours, "This is not yours to put back.");
        }

        if (RunProgress.IsSettled(task.State) || task.State == RunTaskState.AwaitingApproval)
        {
            return RunResult.Refused(
                WorkflowRefusal.NotRunnable,
                "This has already been handed in.");
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        task.AssigneeEmployeeId = null;
        task.AssigneeName = (await LevelNamesAsync([levelId], cancellationToken))
            .GetValueOrDefault(levelId) ?? "Unassigned";
        task.ClaimedAt = null;

        // Back to the start, so the next holder does not inherit a half-started task
        // that reads as though they began it.
        task.State = RunTaskState.NotStarted;
        task.StartedAt = null;
        task.UpdatedAt = now;

        run.UpdatedAt = now;

        await dbContext.SaveChangesAsync(cancellationToken);

        return RunResult.Ok(await DescribeAsync(run, cancellationToken));
    }

    public async Task<RunResult> ReassignTaskAsync(
        Guid runId,
        Guid taskId,
        Guid employeeId,
        CancellationToken cancellationToken = default)
    {
        (WorkflowRun? run, RunTask? task) =
            await FindAsync(runId, taskId, cancellationToken);

        if (run is null || task is null)
        {
            return RunResult.Failed(WorkflowOutcome.NotFound);
        }

        if (run.CancelledAt is not null)
        {
            return RunResult.Refused(
                WorkflowRefusal.NotRunnable, "This run was cancelled.");
        }

        if (!RunTaskLifecycle.Can(task.State, RunTaskAction.Reassign))
        {
            return RunResult.Refused(
                WorkflowRefusal.NotYours,
                RunTaskLifecycle.Refusal(task.State, RunTaskAction.Reassign));
        }

        Domain.Employees.Employee? employee = await dbContext.Employees
            .AsNoTracking()
            .FirstOrDefaultAsync(
                row => row.Id == employeeId
                    && row.Status != Domain.Employees.EmployeeStatus.Deleted,
                cancellationToken);

        if (employee is null)
        {
            return RunResult.Failed(WorkflowOutcome.EmployeeNotFound);
        }

        // Kept so the move is visible as a change rather than looking like the
        // template always said so.
        task.ReassignedFrom = task.AssigneeName;
        task.AssigneeKind = AssigneeKind.Employee;
        task.AssigneeAccessLevelId = null;
        task.AssigneeEmployeeId = employeeId;
        task.AssigneeName = $"{employee.FirstName} {employee.LastName}";

        // It is somebody's now, so it is out of any queue, and whatever stopped it
        // resolving in the first place has been answered by hand.
        task.ClaimedAt = null;
        task.UnassignedReason = null;
        task.UpdatedAt = timeProvider.GetUtcNow();

        run.UpdatedAt = task.UpdatedAt;

        await dbContext.SaveChangesAsync(cancellationToken);

        return RunResult.Ok(await DescribeAsync(run, cancellationToken));
    }

    public async Task<RunResult> CancelAsync(
        Guid runId,
        CancellationToken cancellationToken = default)
    {
        WorkflowRun? run = await dbContext.WorkflowRuns
            .FirstOrDefaultAsync(row => row.Id == runId, cancellationToken);

        if (run is null)
        {
            return RunResult.Failed(WorkflowOutcome.NotFound);
        }

        if (run.CancelledAt is not null)
        {
            return RunResult.Refused(
                WorkflowRefusal.NotRunnable, "This run has already been cancelled.");
        }

        run.CancelledAt = timeProvider.GetUtcNow();
        run.CancelledByUserId = UserId();
        run.UpdatedAt = run.CancelledAt.Value;

        await dbContext.SaveChangesAsync(cancellationToken);

        return RunResult.Ok(await DescribeAsync(run, cancellationToken));
    }

    // ── shared ──────────────────────────────────────────────────────────────

    private async Task<RunResult> MoveAsync(
        Guid runId,
        Guid taskId,
        RunTaskAction action,
        string? note,
        CancellationToken cancellationToken)
    {
        (WorkflowRun? run, RunTask? task) =
            await FindAsync(runId, taskId, cancellationToken);

        if (run is null || task is null)
        {
            return RunResult.Failed(WorkflowOutcome.NotFound);
        }

        if (run.CancelledAt is not null)
        {
            return RunResult.Refused(
                WorkflowRefusal.NotRunnable, "This run was cancelled.");
        }

        if (!RunTaskLifecycle.Can(task.State, action))
        {
            return RunResult.Refused(
                WorkflowRefusal.NotRunnable, RunTaskLifecycle.Refusal(task.State, action));
        }

        List<RunTask> siblings = await dbContext.RunTasks
            .Where(row => row.RunId == runId)
            .ToListAsync(cancellationToken);

        // Starting or handing in work that is waiting on something else would
        // make the dependency arrows decorative. Skipping is allowed: deciding
        // something does not apply does not need its predecessor finished.
        if (action is RunTaskAction.Start or RunTaskAction.Submit)
        {
            IReadOnlyList<RunTask> blockers = RunProgress.Blockers(task, siblings);

            if (blockers.Count > 0)
            {
                return RunResult.Refused(
                    WorkflowRefusal.NotRunnable,
                    "This is waiting on "
                    + string.Join(", ", blockers.Select(blocker => blocker.Title))
                    + ".");
            }
        }

        // Picking work up out of a queue is implicit in starting or handing it in:
        // making somebody press claim and then press start is a second button for one
        // decision, and a task handed in by a holder who never claimed it would stay
        // unowned and read as still anybody's.
        //
        // Tried rather than required. The refusal is swallowed because the people this
        // turns away are the ones who were always allowed to settle a task: HR acting
        // for a team, and the owner, who holds no employee record at all and so can
        // never be a holder of anything. They settle it without taking it, which is the
        // honest record — nobody in that team did the work. The claim endpoint is where
        // holding the level is actually required.
        if (action is RunTaskAction.Start or RunTaskAction.Submit
            && RunProgress.IsQueued(task))
        {
            await TakeAsync(run, task, cancellationToken);
        }

        // Signing off work you did yourself is not a review, and a queue makes it
        // possible for the first time: the doer may hold the reviewing level too.
        if (action == RunTaskAction.Approve
            && task.HasReviewer
            && task.ReviewerEmployeeId is null
            && task.AssigneeEmployeeId is Guid doer
            && doer == await currentEmployee.IdAsync(cancellationToken))
        {
            return RunResult.Refused(
                WorkflowRefusal.NotYours,
                "Somebody else has to sign off work you did yourself.");
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        switch (action)
        {
            case RunTaskAction.Start:
                task.State = RunTaskState.InProgress;
                task.StartedAt = now;
                break;

            case RunTaskAction.Submit:
                task.State = RunTaskLifecycle.Submitted(task.HasReviewer);
                task.SubmittedAt = task.HasReviewer ? now : task.SubmittedAt;
                task.StartedAt ??= now;

                if (!task.HasReviewer)
                {
                    task.CompletedAt = now;
                    task.CompletedByUserId = UserId();
                }

                break;

            case RunTaskAction.Approve:
                task.State = RunTaskState.Completed;
                task.CompletedAt = now;
                task.CompletedByUserId = UserId();
                break;

            case RunTaskAction.Reject:
                // Back with the doer, and the submission is cleared so it does
                // not read as still waiting on a reviewer.
                task.State = RunTaskState.InProgress;
                task.SubmittedAt = null;
                break;

            case RunTaskAction.Skip:
                task.State = RunTaskState.Skipped;
                break;

            default:
                return RunResult.Refused(
                    WorkflowRefusal.NotRunnable, "That is not a move this task can make.");
        }

        if (!string.IsNullOrWhiteSpace(note))
        {
            task.Note = note.Trim();
        }

        task.UpdatedAt = now;
        run.UpdatedAt = now;

        await dbContext.SaveChangesAsync(cancellationToken);

        // Settling a task can be the last thing a joiner's onboarding was waiting for.
        // The acceptance criterion is exactly this: approving the final required task
        // completes the onboarding without a further click.
        //
        // Attempted on any settling move, not just the last one — the completion service
        // decides, because only it knows about the other two gates. Nothing here reads
        // its answer: a run task succeeding must not depend on an onboarding record this
        // run may not even be about.
        if (run.SubjectKind == RunSubjectKind.OnboardingRecord
            && RunProgress.IsSettled(task.State))
        {
            await onboarding.TryCompleteAsync(run.SubjectId, cancellationToken);
        }

        return RunResult.Ok(await DescribeAsync(run, cancellationToken));
    }

    private async Task<(WorkflowRun? Run, RunTask? Task)> FindAsync(
        Guid runId,
        Guid taskId,
        CancellationToken cancellationToken)
    {
        WorkflowRun? run = await dbContext.WorkflowRuns
            .FirstOrDefaultAsync(row => row.Id == runId, cancellationToken);

        if (run is null)
        {
            return (null, null);
        }

        RunTask? task = await dbContext.RunTasks
            .FirstOrDefaultAsync(
                row => row.Id == taskId && row.RunId == runId, cancellationToken);

        return (run, task);
    }

    // Template tasks become run tasks: the condition is evaluated once, the
    // doer is resolved to a person, and the day offset becomes a real date.
    private async Task<List<RunTask>> MaterialiseAsync(
        WorkflowRun run,
        IReadOnlyList<WorkflowTask> template,
        IReadOnlyList<WorkflowCondition> context,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        Dictionary<Guid, Guid> runTaskIds = [];

        foreach (WorkflowTask task in template)
        {
            runTaskIds[task.Id] = Guid.NewGuid();
        }

        // The access level's own name, which is what a queued task reads as. No holder
        // is picked: the task belongs to the function until somebody takes it.
        Dictionary<Guid, string> levelNames = await LevelNamesAsync(
            [
                .. template
                    .SelectMany(task => (Guid?[])
                        [task.AssigneeAccessLevelId, task.ReviewerAccessLevelId])
                    .Where(id => id is not null)
                    .Select(id => id!.Value)
                    .Distinct(),
            ],
            cancellationToken);

        // Who the run is about, and the two people read off them. Asked once for the
        // whole run, and only when some task actually says it wants them.
        Relatives relatives = template.Any(task =>
                RelativeAssignee.IsRelative(task.AssigneeKind)
                || (task.HasReviewer && RelativeAssignee.IsRelative(task.ReviewerKind)))
            ? await RelativesAsync(run, cancellationToken)
            : new Relatives(null, null, null);

        Dictionary<Guid, string> named = await NamesAsync(
            [
                .. template
                    .SelectMany(task => (Guid?[])
                        [task.AssigneeEmployeeId, task.ReviewerEmployeeId])
                    .Where(id => id is not null)
                    .Select(id => id!.Value)
                    .Concat(relatives.Everybody)
                    .Distinct(),
            ],
            cancellationToken);

        List<RunTask> tasks = [];

        foreach (WorkflowTask task in template)
        {
            Resolved assignee = Resolve(
                task.AssigneeKind,
                task.AssigneeAccessLevelId,
                task.AssigneeEmployeeId,
                relatives,
                levelNames,
                named,
                "Unassigned");

            Resolved? reviewer = task.HasReviewer
                ? Resolve(
                    RelativeAssignee.AsAssignee(task.ReviewerKind),
                    task.ReviewerAccessLevelId,
                    task.ReviewerEmployeeId,
                    relatives,
                    levelNames,
                    named,
                    "Reviewer")
                : null;

            tasks.Add(new RunTask
            {
                Id = runTaskIds[task.Id],
                TenantId = run.TenantId,
                RunId = run.Id,
                TemplateTaskId = task.Id,
                Sequence = task.Sequence,
                Title = task.Title,
                Description = task.Description,
                Priority = task.Priority,

                // Work that does not apply to this run is settled from the
                // start, so everything waiting on it is free to begin.
                State = WorkflowPlan.Applies(task, context)
                    ? RunTaskState.NotStarted
                    : RunTaskState.Skipped,

                AssigneeKind = task.AssigneeKind,
                AssigneeAccessLevelId = task.AssigneeAccessLevelId,
                AssigneeEmployeeId = assignee.EmployeeId,
                AssigneeName = assignee.Name,
                UnassignedReason = assignee.Reason,
                HasReviewer = task.HasReviewer,
                ReviewerAccessLevelId = task.ReviewerAccessLevelId,
                ReviewerEmployeeId = reviewer?.EmployeeId,
                ReviewerName = reviewer?.Name,
                DueOn = run.AnchorOn.AddDays(task.DueDayOffset ?? 0),
                ExpectedDurationDays = task.ExpectedDurationDays,
                EscalateAfterDays = task.EscalateAfterDays,

                // Ids of the run's own tasks, so a template edit cannot
                // reach into a live run's dependencies.
                DependsOn =
                [
                    .. task.DependsOn
                        .Where(runTaskIds.ContainsKey)
                        .Select(id => runTaskIds[id]),
                ],

                ParallelGroup = task.ParallelGroup,
                Condition = task.Condition,
                UpdatedAt = now,
            });
        }

        return tasks;
    }

    // One task's doer, from the kind the workflow asked for.
    //
    // An access level resolves to nobody on purpose. It used to resolve to holders[0] —
    // the first row the database happened to return, from a query with no ordering — so
    // "IT sets up their laptop" went to one arbitrary person in IT, who may have been on
    // leave, and no other holder could even see it. Now the level's name stands in until
    // a holder takes it.
    private static Resolved Resolve(
        AssigneeKind kind,
        Guid? accessLevelId,
        Guid? employeeId,
        Relatives relatives,
        IReadOnlyDictionary<Guid, string> levelNames,
        IReadOnlyDictionary<Guid, string> names,
        string fallback)
    {
        if (RelativeAssignee.IsRelative(kind))
        {
            (Guid? who, string? reason) = RelativeAssignee.Resolve(
                kind, relatives.SubjectEmployeeId, relatives.ManagerId, relatives.HeadId);

            return who is Guid person
                ? new Resolved(person, names.GetValueOrDefault(person) ?? fallback)
                : new Resolved(null, "Unassigned", reason);
        }

        if (kind == AssigneeKind.Employee)
        {
            return employeeId is Guid id
                ? new Resolved(id, names.GetValueOrDefault(id) ?? fallback)
                : new Resolved(null, fallback);
        }

        return accessLevelId is Guid level
            ? new Resolved(null, levelNames.GetValueOrDefault(level) ?? fallback)
            : new Resolved(null, fallback);
    }

    // Run id to the department its workflow was scoped to, or null where it covers the
    // whole company. A department-scoped run's queue belongs to the holders in that
    // department: offering it to the rest would undo the scope the workflow was given.
    private async Task<Dictionary<Guid, Guid?>> ScopesAsync(
        IReadOnlyList<WorkflowRun> runs,
        CancellationToken cancellationToken)
    {
        List<Guid> workflowIds = [.. runs.Select(run => run.WorkflowId).Distinct()];

        if (workflowIds.Count == 0)
        {
            return [];
        }

        Dictionary<Guid, Guid?> byWorkflow = await dbContext.Workflows
            .AsNoTracking()
            .Where(workflow => workflowIds.Contains(workflow.Id))
            .Select(workflow => new
            {
                workflow.Id,
                Scope = workflow.ScopeKind == WorkflowScopeKind.Department
                    ? workflow.ScopeDepartmentId
                    : null,
            })
            .ToDictionaryAsync(row => row.Id, row => row.Scope, cancellationToken);

        Dictionary<Guid, Guid?> byRun = [];

        foreach (WorkflowRun run in runs)
        {
            byRun[run.Id] = byWorkflow.GetValueOrDefault(run.WorkflowId);
        }

        return byRun;
    }

    // Does this employee hold the level, within the run's scope? Answered by the same
    // query the engine has always used to find holders, so a queue is offered to exactly
    // the people a resolved assignment would have been drawn from.
    private async Task<bool> HoldsAsync(
        Dictionary<(Guid Level, Guid? Scope), bool> cache,
        Guid employeeId,
        Guid accessLevelId,
        Guid? scopeDepartmentId,
        CancellationToken cancellationToken)
    {
        if (cache.TryGetValue((accessLevelId, scopeDepartmentId), out bool known))
        {
            return known;
        }

        IReadOnlyList<Guid> holders = await AccessLevelHolders.EmployeeIdsAsync(
            dbContext, accessLevelId, scopeDepartmentId, cancellationToken);

        bool holds = holders.Contains(employeeId);

        cache[(accessLevelId, scopeDepartmentId)] = holds;

        return holds;
    }

    private async Task<bool> HoldsAsync(
        Guid employeeId,
        Guid accessLevelId,
        WorkflowRun run,
        CancellationToken cancellationToken)
    {
        Dictionary<Guid, Guid?> scopes = await ScopesAsync([run], cancellationToken);

        return await HoldsAsync(
            [], employeeId, accessLevelId, scopes.GetValueOrDefault(run.Id),
            cancellationToken);
    }

    private async Task<Dictionary<Guid, string>> LevelNamesAsync(
        IReadOnlyList<Guid> accessLevelIds,
        CancellationToken cancellationToken) =>
        accessLevelIds.Count == 0
            ? []
            : await dbContext.AccessLevels
                .AsNoTracking()
                .Where(level => accessLevelIds.Contains(level.Id))
                .Select(level => new { level.Id, level.Name })
                .ToDictionaryAsync(row => row.Id, row => row.Name, cancellationToken);

    // The person a run is about, their manager and their department's head.
    //
    // The subject is read through whatever the run is about: an onboarding or
    // offboarding record points at an employee, a candidate points at the employee they
    // became, and a vacancy points at nobody at all.
    private async Task<Relatives> RelativesAsync(
        WorkflowRun run,
        CancellationToken cancellationToken)
    {
        Guid? subjectId = run.SubjectKind switch
        {
            RunSubjectKind.Employee => run.SubjectId,

            RunSubjectKind.OnboardingRecord => await dbContext.OnboardingRecords
                .AsNoTracking()
                .Where(record => record.Id == run.SubjectId)
                .Select(record => (Guid?)record.EmployeeId)
                .FirstOrDefaultAsync(cancellationToken),

            RunSubjectKind.OffboardingRecord => await dbContext.OffboardingRecords
                .AsNoTracking()
                .Where(record => record.Id == run.SubjectId)
                .Select(record => (Guid?)record.EmployeeId)
                .FirstOrDefaultAsync(cancellationToken),

            RunSubjectKind.Candidate => await dbContext.Candidates
                .AsNoTracking()
                .Where(candidate => candidate.Id == run.SubjectId)
                .Select(candidate => candidate.CreatedEmployeeId)
                .FirstOrDefaultAsync(cancellationToken),

            _ => null,
        };

        if (subjectId is not Guid subject)
        {
            return new Relatives(null, null, null);
        }

        var facts = await dbContext.Employees
            .AsNoTracking()
            .Where(employee => employee.Id == subject)
            .Select(employee => new { employee.ManagerId, employee.DepartmentId })
            .FirstOrDefaultAsync(cancellationToken);

        Guid? headId = facts is null || facts.DepartmentId is not Guid departmentId
            ? null
            : await dbContext.Departments
                .AsNoTracking()
                .Where(department => department.Id == departmentId)
                .Select(department => department.HeadEmployeeId)
                .FirstOrDefaultAsync(cancellationToken);

        return new Relatives(subject, facts?.ManagerId, headId);
    }

    private async Task<string> SubjectNameAsync(
        StartRunRequest request,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(request.SubjectName))
        {
            return request.SubjectName.Trim();
        }

        if (request.SubjectKind == RunSubjectKind.Employee)
        {
            Dictionary<Guid, string> named = await NamesAsync(
                [request.SubjectId], cancellationToken);

            return named.GetValueOrDefault(request.SubjectId) ?? "Unknown";
        }

        return request.SubjectKind switch
        {
            RunSubjectKind.Vacancy => "Vacancy",
            RunSubjectKind.Candidate => "Candidate",
            RunSubjectKind.OffboardingRecord => "Leaver",
            _ => "New starter",
        };
    }

    private async Task<Dictionary<Guid, string>> NamesAsync(
        IReadOnlyList<Guid> employeeIds,
        CancellationToken cancellationToken) =>
        employeeIds.Count == 0
            ? []
            : await dbContext.Employees
                .AsNoTracking()
                .Where(employee => employeeIds.Contains(employee.Id))
                .Select(employee => new
                {
                    employee.Id,
                    Name = employee.FirstName + " " + employee.LastName,
                })
                .ToDictionaryAsync(row => row.Id, row => row.Name, cancellationToken);

    private Guid? UserId() =>
        Guid.TryParse(requestContext.UserId, out Guid userId) ? userId : null;

    // On the run at all — doing a step or reviewing one. Reviewing counts:
    // somebody who signs off the contract has a stake in whether payroll was
    // set up, and a check on assignment alone leaves them unable to see it.
    //
    // A step in a queue counts as well, for the same reason: with work handed to a
    // function rather than to a person, naming the holders is the only way to say who is
    // on the run. Reading assignment alone would have hidden the whole run from the team
    // whose queue it is sitting in.
    private async Task<bool> IsInvolvedAsync(
        Dictionary<(Guid Level, Guid? Scope), bool> cache,
        IReadOnlyList<RunTask> tasks,
        Guid employeeId,
        Guid? scopeDepartmentId,
        CancellationToken cancellationToken)
    {
        foreach (RunTask task in tasks)
        {
            if (task.AssigneeEmployeeId == employeeId || task.ReviewerEmployeeId == employeeId)
            {
                return true;
            }

            Guid?[] queues =
            [
                RunProgress.IsQueued(task) ? task.AssigneeAccessLevelId : null,
                task.HasReviewer && task.ReviewerEmployeeId is null
                    ? task.ReviewerAccessLevelId
                    : null,
            ];

            foreach (Guid? queue in queues)
            {
                if (queue is Guid level
                    && await HoldsAsync(
                        cache, employeeId, level, scopeDepartmentId, cancellationToken))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static WorkItemDto Item(
        WorkflowRun run,
        RunTask task,
        IReadOnlyList<RunTask> siblings,
        DateOnly today) => new()
        {
            RunId = run.Id,
            TaskId = task.Id,
            Title = task.Title,
            Subtitle = $"{run.WorkflowTitle} · {run.SubjectName}",
            SubjectKind = run.SubjectKind,
            SubjectId = run.SubjectId,
            Priority = task.Priority,
            Status = RunProgress.StatusOf(task, siblings, today),
            DueOn = task.DueOn,
            DaysOverdue = RunProgress.DaysOverdue(task, today),
            HasEscalated = RunProgress.HasEscalated(task, today),
            Owner = task.AssigneeName,
        };

    // Overdue first, then the most urgent, then the longest waiting — the top
    // of the list should always be the thing to do next.
    private static IReadOnlyList<WorkItemDto> Ordered(IReadOnlyList<WorkItemDto> items) =>
    [
        .. items
            .OrderByDescending(item => item.Status == RunTaskStatus.Overdue)
            .ThenByDescending(item => item.Priority)
            .ThenByDescending(item => item.DaysOverdue)
            .ThenBy(item => item.DueOn),
    ];

    private async Task<List<RunRowDto>> RowsAsync(
        IReadOnlyList<WorkflowRun> runs,
        CancellationToken cancellationToken)
    {
        if (runs.Count == 0)
        {
            return [];
        }

        List<Guid> ids = [.. runs.Select(run => run.Id)];

        List<RunTask> tasks = await dbContext.RunTasks
            .AsNoTracking()
            .Where(task => ids.Contains(task.RunId))
            .ToListAsync(cancellationToken);

        DateOnly today = await _calendar.TodayAsync(cancellationToken);

        return [.. runs.Select(run => Row(run, [.. tasks.Where(task => task.RunId == run.Id)], today))];
    }

    private static RunRowDto Row(
        WorkflowRun run,
        IReadOnlyList<RunTask> tasks,
        DateOnly today) => new()
        {
            Id = run.Id,
            WorkflowId = run.WorkflowId,
            WorkflowTitle = run.WorkflowTitle,
            WorkflowVersion = run.WorkflowVersion,
            Trigger = run.Trigger,
            SubjectKind = run.SubjectKind,
            SubjectId = run.SubjectId,
            SubjectName = run.SubjectName,
            AnchorOn = run.AnchorOn,
            Context = [.. run.Context],
            State = RunProgress.StateOf(tasks, run.CancelledAt),
            Tally = RunProgress.Tally(tasks, today),
            StartedByUserId = run.StartedByUserId,
            StartedAt = run.StartedAt,
            CancelledAt = run.CancelledAt,
            NextDueOn = tasks
                .Where(task => !RunProgress.IsSettled(task.State))
                .Select(task => (DateOnly?)task.DueOn)
                .Order()
                .FirstOrDefault(),
        };

    private async Task<RunDto> DescribeAsync(
        WorkflowRun run,
        CancellationToken cancellationToken)
    {
        List<RunTask> tasks = await dbContext.RunTasks
            .AsNoTracking()
            .Where(task => task.RunId == run.Id)
            .OrderBy(task => task.Sequence)
            .ToListAsync(cancellationToken);

        DateOnly today = await _calendar.TodayAsync(cancellationToken);

        bool cancelled = run.CancelledAt is not null;

        return new RunDto
        {
            Run = Row(run, tasks, today),
            Tasks =
            [
                .. tasks.Select(task =>
                {
                    IReadOnlyList<RunTask> blockers = RunProgress.Blockers(task, tasks);

                    return new RunTaskDto
                    {
                        Id = task.Id,
                        TemplateTaskId = task.TemplateTaskId,
                        Sequence = task.Sequence,
                        Title = task.Title,
                        Description = task.Description,
                        Priority = task.Priority,
                        State = task.State,
                        Status = RunProgress.StatusOf(task, tasks, today),
                        WaitingOn = [.. blockers.Select(blocker => blocker.Title)],
                        DaysOverdue = RunProgress.DaysOverdue(task, today),
                        HasEscalated = RunProgress.HasEscalated(task, today),
                        AssigneeKind = task.AssigneeKind,
                        AssigneeAccessLevelId = task.AssigneeAccessLevelId,
                        AssigneeEmployeeId = task.AssigneeEmployeeId,
                        AssigneeName = task.AssigneeName,
                        QueueAccessLevelId = RunProgress.IsQueued(task)
                            ? task.AssigneeAccessLevelId
                            : null,
                        ClaimedAt = task.ClaimedAt,
                        UnassignedReason = task.UnassignedReason,
                        HasReviewer = task.HasReviewer,
                        ReviewerAccessLevelId = task.ReviewerAccessLevelId,
                        ReviewerEmployeeId = task.ReviewerEmployeeId,
                        ReviewerName = task.ReviewerName,
                        DueOn = task.DueOn,
                        ExpectedDurationDays = task.ExpectedDurationDays,
                        EscalateAfterDays = task.EscalateAfterDays,
                        DependsOn = [.. task.DependsOn],
                        ParallelGroup = task.ParallelGroup,
                        Condition = task.Condition,
                        StartedAt = task.StartedAt,
                        SubmittedAt = task.SubmittedAt,
                        CompletedAt = task.CompletedAt,
                        CompletedByUserId = task.CompletedByUserId,
                        Note = task.Note,
                        ReassignedFrom = task.ReassignedFrom,

                        // So a screen withholds a button rather than offering
                        // one that is refused.
                        Available = cancelled
                            ? []
                            : [
                                .. Enum.GetValues<RunTaskAction>()
                                    .Where(action =>
                                        RunTaskLifecycle.Can(task.State, action)
                                        && (action
                                            is not (RunTaskAction.Start
                                                or RunTaskAction.Submit)
                                            || blockers.Count == 0)),
                            ],
                    };
                }),
            ],
        };
    }

    private static string Escaped(string value) =>
        value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);

    private sealed record Resolved(Guid? EmployeeId, string Name, string? Reason = null);

    // The people a relative task can name, for one run.
    private sealed record Relatives(Guid? SubjectEmployeeId, Guid? ManagerId, Guid? HeadId)
    {
        public IEnumerable<Guid> Everybody =>
            ((Guid?[])[SubjectEmployeeId, ManagerId, HeadId])
                .Where(id => id is not null)
                .Select(id => id!.Value);
    }
}
