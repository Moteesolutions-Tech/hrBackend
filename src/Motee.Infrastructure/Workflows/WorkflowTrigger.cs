using Hangfire;
using Microsoft.EntityFrameworkCore;
using Motee.Application.Tenancy;
using Motee.Application.Workflows;
using Motee.Domain.Organisation;
using Motee.Domain.Workflows;
using Motee.Infrastructure.Common;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Workflows;

internal sealed class WorkflowTrigger(
    MoteeDbContext dbContext,
    IWorkflowRunService runs,
    IWorkflowStartQueue queue,
    ICurrentTenant currentTenant,
    TimeProvider timeProvider) : IWorkflowTrigger
{
    private readonly TenantCalendar _calendar = new(dbContext, currentTenant, timeProvider);

    public async Task<WorkflowTriggerResult> FireAsync(
        FireWorkflowRequest request,
        CancellationToken cancellationToken = default)
    {
        DateOnly today = await _calendar.TodayAsync(cancellationToken);

        Workflow? chosen = WorkflowSelection.Best(
            await CandidatesAsync(request.On, cancellationToken),
            request.On,
            request.DepartmentId,
            await EmploymentTypeNames.ForAsync(dbContext, request.EmploymentType, cancellationToken),
            today);

        if (chosen is null)
        {
            return WorkflowTriggerResult.Nothing(NothingMatched(request.On));
        }

        IReadOnlyList<WorkflowCondition> context = request.Context ?? [];

        // The workflow asked to start some time after the event rather than with it.
        // Every seeded flow uses nought — the per-task day offsets carry the timing —
        // so this is for a company that has written its own.
        if (Delay(chosen) is TimeSpan delay && delay > TimeSpan.Zero)
        {
            if (currentTenant.TenantId is not Guid tenantId)
            {
                return WorkflowTriggerResult.Nothing(
                    "This workflow starts after a delay, which cannot be arranged "
                    + "outside a company.");
            }

            queue.Schedule(
                new DeferredRunStart
                {
                    TenantId = tenantId,
                    WorkflowId = chosen.Id,
                    SubjectKind = request.SubjectKind,
                    SubjectId = request.SubjectId,
                    SubjectName = request.SubjectName,
                    AnchorOn = request.AnchorOn,
                    Context = context,
                    Trigger = request.On,
                },
                delay);

            return WorkflowTriggerResult.Waiting(
                $"\"{chosen.Title}\" starts {Describe(delay)} after this, so its tasks "
                + "are not here yet.");
        }

        RunResult started = await runs.StartAsync(
            new StartRunRequest
            {
                WorkflowId = chosen.Id,
                SubjectKind = request.SubjectKind,
                SubjectId = request.SubjectId,
                SubjectName = request.SubjectName,
                AnchorOn = request.AnchorOn,
                Context = context,
                Trigger = request.On,
            },
            cancellationToken);

        // Refused for a reason the company can fix — a workflow with no work in it is
        // the one that happens. Carried back in words rather than thrown: the event
        // that fired this is a hire or a resignation, and neither is undone by a
        // checklist problem.
        return started.Succeeded
            ? WorkflowTriggerResult.Ran(started.Run!.Run.Id)
            : WorkflowTriggerResult.Nothing(
                started.Reason ?? $"\"{chosen.Title}\" could not be started.");
    }

    public async Task<WorkflowMatchDto> MatchAsync(
        WorkflowTriggerEvent on,
        Guid? departmentId,
        EmploymentType? employmentType,
        CancellationToken cancellationToken = default)
    {
        Workflow? chosen = WorkflowSelection.Best(
            await CandidatesAsync(on, cancellationToken),
            on,
            departmentId,
            await EmploymentTypeNames.ForAsync(dbContext, employmentType, cancellationToken),
            await _calendar.TodayAsync(cancellationToken));

        return chosen is null
            ? new WorkflowMatchDto { Reason = NothingMatched(on) }
            : new WorkflowMatchDto { WorkflowId = chosen.Id, Title = chosen.Title };
    }

    // Narrowed in SQL to the event, then ranked in memory. The scope rules compare a
    // department and a free-text employment type against the subject's, which is
    // several nullable comparisons that read far better as C# than as a query — and
    // the row count here is the handful of workflows a company has written.
    private async Task<List<Workflow>> CandidatesAsync(
        WorkflowTriggerEvent on,
        CancellationToken cancellationToken) =>
        await dbContext.Workflows
            .AsNoTracking()
            .Where(workflow => workflow.TriggerEvent == on
                && workflow.Status == WorkflowStatus.Active
                && workflow.TriggerMode == WorkflowTriggerMode.Automatic)
            .ToListAsync(cancellationToken);

    private static TimeSpan? Delay(Workflow workflow) =>
        workflow.ScheduleKind == ScheduleKind.Relative && workflow.OffsetValue is int offset
            ? workflow.OffsetUnit switch
            {
                ScheduleOffsetUnit.Minutes => TimeSpan.FromMinutes(offset),
                ScheduleOffsetUnit.Hours => TimeSpan.FromHours(offset),
                _ => TimeSpan.FromDays(offset),
            }
            : null;

    // In the unit the company wrote it in, so the sentence matches the setting they
    // would go and look at.
    private static string Describe(TimeSpan delay) => delay.TotalDays >= 1
        ? Plural((int)delay.TotalDays, "day")
        : delay.TotalHours >= 1
            ? Plural((int)delay.TotalHours, "hour")
            : Plural((int)Math.Ceiling(delay.TotalMinutes), "minute");

    private static string Plural(int count, string unit) =>
        count == 1 ? $"1 {unit}" : $"{count} {unit}s";

    // Said in terms of what the company would change. "No workflow matched" describes
    // the lookup; this describes the gap.
    private static string NothingMatched(WorkflowTriggerEvent on) =>
        $"No active {Describe(on)} workflow applies to this, so no tasks were created.";

    private static string Describe(WorkflowTriggerEvent on) => on switch
    {
        WorkflowTriggerEvent.RecruitmentInitiated => "recruitment",
        WorkflowTriggerEvent.PreboardingInitiated => "preboarding",
        WorkflowTriggerEvent.OnboardingInitiated => "onboarding",
        _ => "offboarding",
    };
}

// Its own class rather than a second face on WorkflowTrigger: the inline queue below
// calls the starter, so one type being both would make the container ask itself for
// what it is building.
//
// The workflow was chosen when the event fired and is not chosen again here — a job
// that re-selected on waking could hand the company a checklist decided by how busy
// the queue was.
internal sealed class WorkflowStarter(IWorkflowRunService runs) : IWorkflowStarter
{
    public async Task StartAsync(
        DeferredRunStart start,
        CancellationToken cancellationToken = default)
    {
        // A queued job has no request behind it, so nothing has resolved which company
        // this belongs to and the query filter would hide the workflow itself.
        using (AmbientTenant.Use(start.TenantId))
        {
            await runs.StartAsync(
                new StartRunRequest
                {
                    WorkflowId = start.WorkflowId,
                    SubjectKind = start.SubjectKind,
                    SubjectId = start.SubjectId,
                    SubjectName = start.SubjectName,
                    AnchorOn = start.AnchorOn,
                    Context = start.Context,
                    Trigger = start.Trigger,
                },
                cancellationToken);
        }
    }
}

// Hangfire hosts the worker in the API. Anything else — tests, tooling — starts the run
// as the event lands, so the flow is exercised end to end without a queue.
public sealed class HangfireWorkflowStartQueue(
    IBackgroundJobClient backgroundJobs) : IWorkflowStartQueue
{
    public void Schedule(DeferredRunStart start, TimeSpan delay) =>
        backgroundJobs.Schedule<IWorkflowStarter>(
            starter => starter.StartAsync(start, CancellationToken.None), delay);
}

internal sealed class InlineWorkflowStartQueue(IWorkflowStarter starter) : IWorkflowStartQueue
{
    public void Schedule(DeferredRunStart start, TimeSpan delay) =>
        starter.StartAsync(start, CancellationToken.None).GetAwaiter().GetResult();
}
