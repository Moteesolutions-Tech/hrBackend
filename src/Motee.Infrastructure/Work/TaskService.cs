using Microsoft.EntityFrameworkCore;
using Motee.Application.Common;
using Motee.Application.Tenancy;
using Motee.Application.Work;
using Motee.Application.Workforce;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Domain.Tenants;
using Motee.Domain.Work;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Work;

// Tasks.
//
// Every route is about the signed-in person, resolved from the session rather
// than taken as a parameter — a task list is somebody's own work, and the only
// people who can see one are whoever has to do it and whoever gave it to them.
//
// Three things are derived rather than stored: done (from the completion
// date), which tab a task belongs on (from who wrote it), and whether it is
// overdue (against the company's clock, not the hardcoded date the client
// compares to).
internal sealed class TaskService(
    MoteeDbContext dbContext,
    ICurrentTenant currentTenant,
    ICurrentEmployee currentEmployee,
    Authorization.EmployeeReach reach,
    TaskNotices notices,
    TimeProvider timeProvider,

    // For the one case where a row on this list stands for work recorded elsewhere. No
    // cycle: nothing the risk register depends on comes back through here.
    IWorkforceRiskService risks) : ITaskService
{
    private string? _zone;

    public async Task<PagedResult<TaskItemDto>> MineAsync(
        TaskQuery query,
        CancellationToken cancellationToken = default)
    {
        if (await currentEmployee.IdAsync(cancellationToken) is not Guid me)
        {
            return PagedResult<TaskItemDto>.Empty(query.Page, query.PageSize);
        }

        return await PageAsync(
            dbContext.TaskItems.AsNoTracking().Where(task => task.AssigneeEmployeeId == me),
            query,
            me,
            cancellationToken);
    }

    public async Task<PagedResult<TaskItemDto>> AssignedByMeAsync(
        TaskQuery query,
        CancellationToken cancellationToken = default)
    {
        if (await currentEmployee.IdAsync(cancellationToken) is not Guid me)
        {
            return PagedResult<TaskItemDto>.Empty(query.Page, query.PageSize);
        }

        // What they gave out, which is work for somebody else — their own
        // tasks are on the other list.
        return await PageAsync(
            dbContext.TaskItems
                .AsNoTracking()
                .Where(task => task.CreatedByEmployeeId == me
                    && task.AssigneeEmployeeId != me),
            query,
            me,
            cancellationToken);
    }

    public async Task<PagedResult<TaskItemDto>?> ForEmployeeAsync(
        Viewer viewer,
        Guid employeeId,
        TaskQuery query,
        CancellationToken cancellationToken = default)
    {
        if (!await reach.ReachesAsync(viewer, employeeId, cancellationToken))
        {
            return null;
        }

        // Described as the list's owner rather than as the caller, so the tab a task
        // falls on is worked out from their point of view: work Bola gave Ngozi is
        // assigned on Ngozi's list, whoever is reading it.
        return await PageAsync(
            dbContext.TaskItems.AsNoTracking().Where(task => task.AssigneeEmployeeId == employeeId),
            query,
            employeeId,
            cancellationToken);
    }

    public async Task<TaskTally> SummaryAsync(CancellationToken cancellationToken = default)
    {
        if (await currentEmployee.IdAsync(cancellationToken) is not Guid me)
        {
            return TaskBoard.Of([]);
        }

        List<TaskItem> rows = await dbContext.TaskItems
            .AsNoTracking()
            .Where(task => task.AssigneeEmployeeId == me)
            .ToListAsync(cancellationToken);

        DateOnly today = await TodayAsync(cancellationToken);

        return TaskBoard.Of(
            [
                .. rows.Select(task => new TaskFacts
                {
                    IsDone = TaskItems.IsDone(task),
                    DueState = TaskItems.DueStateOf(task, today),
                    Source = TaskItems.SourceOf(task, me),
                }),
            ]);
    }

    public async Task<TaskItemDto?> GetAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        if (await currentEmployee.IdAsync(cancellationToken) is not Guid me)
        {
            return null;
        }

        TaskItem? task = await dbContext.TaskItems
            .AsNoTracking()
            .FirstOrDefaultAsync(row => row.Id == id, cancellationToken);

        // Null rather than a refusal: a reader who is neither party has no
        // business knowing the id resolves to anything.
        return task is null || !CanSee(task, me)
            ? null
            : (await DescribeAsync([task], me, cancellationToken))[0];
    }

    public async Task<TaskResult> CreateAsync(
        TaskItemRequest request,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        if (await currentEmployee.IdAsync(cancellationToken) is not Guid me)
        {
            return TaskResult.Failed(TaskOutcome.NoEmployeeRecord);
        }

        Guid assigneeId = request.AssigneeEmployeeId ?? me;

        if (assigneeId != me)
        {
            Guid? managerOfAssignee = await dbContext.Employees
                .AsNoTracking()
                .Where(employee => employee.Id == assigneeId
                    && employee.Status != EmployeeStatus.Deleted)
                .Select(employee => employee.ManagerId)
                .FirstOrDefaultAsync(cancellationToken);

            bool employed = await dbContext.Employees.AnyAsync(
                employee => employee.Id == assigneeId
                    && employee.Status != EmployeeStatus.Deleted,
                cancellationToken);

            if (!employed)
            {
                return TaskResult.Failed(TaskOutcome.EmployeeNotFound);
            }

            // The org chart, or the caller's reach. HR reports to nobody, so the chart
            // alone refused them every record in the company; reach is what the rest of
            // the product already uses for "may this person open that file", and
            // putting work on a file is less than reading it.
            //
            // Checked second because it costs a query and the chart usually answers:
            // most tasks are assigned by somebody's own manager.
            if (!TaskItems.CanAssign(me, assigneeId, managerOfAssignee)
                && !await reach.ReachesAsync(viewer, assigneeId, cancellationToken))
            {
                return TaskResult.Refused(TaskRefusal.NotYoursToAssign);
            }
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        TaskItem task = new()
        {
            Id = Guid.NewGuid(),
            TenantId = currentTenant.TenantId ?? Guid.Empty,
            Title = string.Empty,
            AssigneeEmployeeId = assigneeId,
            CreatedByEmployeeId = me,

            // At the end of the assignee's own list.
            Sequence = await dbContext.TaskItems
                .Where(row => row.AssigneeEmployeeId == assigneeId)
                .Select(row => (int?)row.Sequence)
                .MaxAsync(cancellationToken) + 1 ?? 0,
            CreatedAt = now,
        };

        Apply(task, request, now);

        TaskRefusal refusal = TaskItems.Refusal(task);

        if (refusal != TaskRefusal.None)
        {
            return TaskResult.Refused(refusal);
        }

        dbContext.TaskItems.Add(task);

        await dbContext.SaveChangesAsync(cancellationToken);

        // After the save. TaskNotices decides whether there is anybody to tell — a task
        // written for yourself raises nothing, which is most of them.
        await notices.OnAssignedAsync(task, cancellationToken);

        return TaskResult.Ok((await DescribeAsync([task], me, cancellationToken))[0]);
    }

    public async Task<TaskResult> UpdateAsync(
        Guid id,
        TaskItemRequest request,
        CancellationToken cancellationToken = default)
    {
        (TaskItem? task, Guid? me, TaskOutcome outcome) = await MineOrRefusedAsync(
            id, cancellationToken);

        if (task is null || me is not Guid viewer)
        {
            return TaskResult.Failed(outcome);
        }

        // A mirrored row is read-only here. Retitling or re-dating the copy would leave
        // it disagreeing with the plan step it stands for, and the risk page is where the
        // due date and the owner are actually decided.
        if (TaskItems.IsMirrored(task))
        {
            return TaskResult.Refused(TaskRefusal.NotYoursToChange);
        }

        Apply(task, request, timeProvider.GetUtcNow());

        TaskRefusal refusal = TaskItems.Refusal(task);

        if (refusal != TaskRefusal.None)
        {
            return TaskResult.Refused(refusal);
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        return TaskResult.Ok((await DescribeAsync([task], viewer, cancellationToken))[0]);
    }

    public async Task<TaskResult> CompleteAsync(
        Guid id,
        DateOnly? completedOn = null,
        CancellationToken cancellationToken = default)
    {
        (TaskItem? task, Guid? me, TaskOutcome outcome) = await MineOrRefusedAsync(
            id, cancellationToken);

        if (task is null || me is not Guid viewer)
        {
            return TaskResult.Failed(outcome);
        }

        // Written through to the step rather than onto the copy.
        //
        // The tick belongs here — this is the screen the person actually looks at, and the
        // risk register sits behind a module most of the people on an action plan have no
        // reason to hold. But the write has to land on the step, which is what carries the
        // note, the verifier and the history; marking the copy done would report work
        // finished with none of that recorded, and the next detection would find the
        // problem still there. The step's own service re-syncs this row afterwards.
        if (TaskItems.IsMirrored(task))
        {
            return await WriteThroughAsync(task, done: true, cancellationToken);
        }

        task.CompletedOn = completedOn ?? await TodayAsync(cancellationToken);
        task.UpdatedAt = timeProvider.GetUtcNow();

        await dbContext.SaveChangesAsync(cancellationToken);

        // Done, so the ask goes back.
        await notices.OnSettledAsync(task.Id, cancellationToken);

        return TaskResult.Ok((await DescribeAsync([task], viewer, cancellationToken))[0]);
    }

    public async Task<TaskResult> ReopenAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        (TaskItem? task, Guid? me, TaskOutcome outcome) = await MineOrRefusedAsync(
            id, cancellationToken);

        if (task is null || me is not Guid viewer)
        {
            return TaskResult.Failed(outcome);
        }

        // Same write-through as completing. Saying "not finished after all" is the other
        // half of the same decision, and a tick somebody cannot untick is a tick they are
        // careful never to use.
        if (TaskItems.IsMirrored(task))
        {
            return await WriteThroughAsync(task, done: false, cancellationToken);
        }

        task.CompletedOn = null;
        task.UpdatedAt = timeProvider.GetUtcNow();

        await dbContext.SaveChangesAsync(cancellationToken);

        // Theirs to do again, so the ask comes back — unless it was always their own
        // note, which TaskNotices decides.
        await notices.OnAssignedAsync(task, cancellationToken);

        return TaskResult.Ok((await DescribeAsync([task], viewer, cancellationToken))[0]);
    }

    public async Task<TaskResult> DeleteAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        (TaskItem? task, Guid? me, TaskOutcome outcome) = await MineOrRefusedAsync(
            id, cancellationToken);

        if (task is null || me is null)
        {
            return TaskResult.Failed(outcome);
        }

        // Deleting the copy would take the work off the list without taking it off the
        // plan, which is the one outcome worse than not showing it at all. It goes when
        // the step goes.
        if (TaskItems.IsMirrored(task))
        {
            return TaskResult.Refused(TaskRefusal.NotYoursToChange);
        }

        dbContext.TaskItems.Remove(task);

        await dbContext.SaveChangesAsync(cancellationToken);

        // The work is gone, so the bell pointing at it goes too.
        await notices.OnSettledAsync(task.Id, cancellationToken);

        return TaskResult.Done();
    }

    public async Task<TaskResult> ReorderAsync(
        IReadOnlyList<Guid> orderedIds,
        CancellationToken cancellationToken = default)
    {
        if (await currentEmployee.IdAsync(cancellationToken) is not Guid me)
        {
            return TaskResult.Failed(TaskOutcome.NoEmployeeRecord);
        }

        IReadOnlyDictionary<Guid, int> sequence = TaskItems.SequenceFor(orderedIds);

        List<Guid> ids = [.. sequence.Keys];

        // Narrowed to the caller's own list before anything is written: one
        // stale id in a drag must not throw the reorder away, and it certainly
        // must not move somebody else's task.
        List<TaskItem> mine = await dbContext.TaskItems
            .Where(task => task.AssigneeEmployeeId == me && ids.Contains(task.Id))
            .ToListAsync(cancellationToken);

        DateTimeOffset now = timeProvider.GetUtcNow();

        foreach (TaskItem task in mine)
        {
            task.Sequence = sequence[task.Id];
            task.UpdatedAt = now;
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        return TaskResult.Done();
    }

    // ── mirrored rows ───────────────────────────────────────────────────────

    // Sends a tick on a mirrored row to whatever raised it.
    //
    // One source of truth, reached from two screens. The step's own service authorises it
    // on holding rather than on reach, so somebody with no access to the risk register can
    // still say they have done the thing they were asked to do.
    private async Task<TaskResult> WriteThroughAsync(
        TaskItem task,
        bool done,
        CancellationToken cancellationToken)
    {
        if (task.SourceKind != TaskSourceKind.WorkforceRisk || task.SourceId is not Guid stepId)
        {
            // A mirrored row whose source nothing can write to. Refused rather than
            // written here, because a kind added later without a write-through would
            // otherwise start silently editing copies.
            return TaskResult.Refused(TaskRefusal.NotYoursToChange);
        }

        RiskStepResult written = await risks.CompleteOwnStepAsync(
            stepId, done, null, cancellationToken);

        if (!written.Succeeded)
        {
            return written.Refusal switch
            {
                RiskRefusal.TaskNotFound => TaskResult.Failed(TaskOutcome.NotFound),
                RiskRefusal.TaskNotYours => TaskResult.Failed(TaskOutcome.Forbidden),
                _ => TaskResult.Refused(TaskRefusal.NotYoursToChange),
            };
        }

        // Read back rather than assumed: the step's service re-syncs this row, so what it
        // now says is the answer — including the case where finishing the step took the
        // row off the list entirely.
        TaskItem? after = await dbContext.TaskItems
            .AsNoTracking()
            .FirstOrDefaultAsync(row => row.Id == task.Id, cancellationToken);

        return after is null
            ? TaskResult.Done()
            : TaskResult.Ok((await DescribeAsync(
                [after], task.AssigneeEmployeeId, cancellationToken))[0]);
    }

    // ── shared ──────────────────────────────────────────────────────────────

    // Whoever has to do it, and whoever gave it to them. Nobody else — a task
    // list is somebody's own work.
    private static bool CanSee(TaskItem task, Guid employeeId) =>
        task.AssigneeEmployeeId == employeeId || task.CreatedByEmployeeId == employeeId;

    private async Task<(TaskItem? Task, Guid? Me, TaskOutcome Outcome)> MineOrRefusedAsync(
        Guid id,
        CancellationToken cancellationToken)
    {
        if (await currentEmployee.IdAsync(cancellationToken) is not Guid me)
        {
            return (null, null, TaskOutcome.NoEmployeeRecord);
        }

        TaskItem? task = await dbContext.TaskItems
            .FirstOrDefaultAsync(row => row.Id == id, cancellationToken);

        if (task is null)
        {
            return (null, me, TaskOutcome.NotFound);
        }

        // Forbidden rather than NotFound: the id is not the secret here, and
        // somebody following a stale link deserves to be told what happened.
        return CanSee(task, me)
            ? (task, me, TaskOutcome.Succeeded)
            : (null, me, TaskOutcome.Forbidden);
    }

    private async Task<PagedResult<TaskItemDto>> PageAsync(
        IQueryable<TaskItem> tasks,
        TaskQuery query,
        Guid me,
        CancellationToken cancellationToken)
    {
        if (query.Done is bool done)
        {
            tasks = done
                ? tasks.Where(task => task.CompletedOn != null)
                : tasks.Where(task => task.CompletedOn == null);
        }

        if (query.Priority is TaskPriority priority)
        {
            tasks = tasks.Where(task => task.Priority == priority);
        }

        if (!string.IsNullOrWhiteSpace(query.Category))
        {
            string category = query.Category.Trim();

            tasks = tasks.Where(task => task.Category == category);
        }

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            string pattern = $"%{Escaped(query.Search.Trim())}%";

            tasks = tasks.Where(task =>
                EF.Functions.ILike(task.Title, pattern, "\\")
                || (task.Notes != null && EF.Functions.ILike(task.Notes, pattern, "\\")));
        }

        List<TaskItem> rows = await tasks
            .OrderBy(task => task.Sequence)
            .ThenByDescending(task => task.CreatedAt)
            .ToListAsync(cancellationToken);

        List<TaskItemDto> described = await DescribeAsync(rows, me, cancellationToken);

        // The tab and the due state are derived, so neither filter can run in
        // SQL — which is also why the ordering above is the stored sequence
        // rather than anything computed.
        if (query.Source is TaskSource source)
        {
            described = [.. described.Where(task => task.Source == source)];
        }

        if (query.OverdueOnly == true)
        {
            described = [.. described.Where(task => task.DueState == TaskDueState.Overdue)];
        }

        return new PagedResult<TaskItemDto>
        {
            Items = [.. described.Skip(query.Skip).Take(query.PageSize)],
            Page = query.Page,
            PageSize = query.PageSize,
            TotalItems = described.Count,
        };
    }

    private async Task<List<TaskItemDto>> DescribeAsync(
        IReadOnlyList<TaskItem> tasks,
        Guid viewerEmployeeId,
        CancellationToken cancellationToken)
    {
        if (tasks.Count == 0)
        {
            return [];
        }

        List<Guid> employeeIds =
        [
            .. tasks
                .SelectMany(task => new[] { task.AssigneeEmployeeId, task.CreatedByEmployeeId })
                .Where(id => id is not null && id != Guid.Empty)
                .Select(id => id!.Value)
                .Distinct(),
        ];

        Dictionary<Guid, string> names = await dbContext.Employees
            .AsNoTracking()
            .Where(employee => employeeIds.Contains(employee.Id))
            .ToDictionaryAsync(
                employee => employee.Id,
                employee => employee.FirstName + " " + employee.LastName,
                cancellationToken);

        DateOnly today = await TodayAsync(cancellationToken);

        return
        [
            .. tasks.Select(task => new TaskItemDto
            {
                Id = task.Id,
                Title = task.Title,
                Notes = task.Notes,
                AssigneeEmployeeId = task.AssigneeEmployeeId,
                AssigneeName = names.GetValueOrDefault(task.AssigneeEmployeeId),
                CreatedByEmployeeId = task.CreatedByEmployeeId,
                CreatedByName = task.CreatedByEmployeeId is Guid author
                    ? names.GetValueOrDefault(author)
                    : null,
                Priority = task.Priority,
                Category = task.Category,
                DueOn = task.DueOn,
                CompletedOn = task.CompletedOn,
                Done = TaskItems.IsDone(task),
                DueState = TaskItems.DueStateOf(task, today),
                Source = TaskItems.SourceOf(task, viewerEmployeeId),
                SourceKind = task.SourceKind,
                ReadOnly = TaskItems.IsMirrored(task),
                Link = task.Link,
                Sequence = task.Sequence,
                UpdatedAt = task.UpdatedAt,
            }),
        ];
    }

    private static void Apply(TaskItem task, TaskItemRequest request, DateTimeOffset now)
    {
        task.Title = request.Title?.Trim() ?? string.Empty;
        task.Notes = Blank(request.Notes);
        task.Priority = request.Priority;
        task.Category = Blank(request.Category);
        task.DueOn = request.DueOn;
        task.Link = Blank(request.Link);
        task.UpdatedAt = now;
    }

    private static string Escaped(string value) =>
        value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);

    private static string? Blank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private async Task<DateOnly> TodayAsync(CancellationToken cancellationToken) =>
        TenantClock.DayOf(timeProvider.GetUtcNow(), await ZoneAsync(cancellationToken));

    private async Task<string?> ZoneAsync(CancellationToken cancellationToken)
    {
        if (_zone is not null)
        {
            return _zone;
        }

        if (currentTenant.TenantId is not Guid tenantId)
        {
            return null;
        }

        TenantSettings? settings = await dbContext.Tenants
            .AsNoTracking()
            .Where(tenant => tenant.Id == tenantId)
            .Select(tenant => tenant.Settings)
            .FirstOrDefaultAsync(cancellationToken);

        _zone = settings?.TimeZoneId;

        return _zone;
    }
}
