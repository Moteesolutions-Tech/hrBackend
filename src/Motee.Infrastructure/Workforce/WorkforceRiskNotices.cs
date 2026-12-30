using Microsoft.EntityFrameworkCore;
using Motee.Application.Notifications;
using Motee.Application.Tenancy;
using Motee.Domain.Common;
using Motee.Domain.Notifications;
using Motee.Domain.Work;
using Motee.Domain.Workflows;
using Motee.Domain.Workforce;
using Motee.Infrastructure.Common;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Workforce;

// Tells the people on a risk action plan that there is work on it for them.
//
// Without this a plan was a private record: HR filled in owner, collaborators, verifier
// and due dates, and not one of those people was told anything. The work existed only on
// a screen behind organization.workforce-lens, which a collaborator on a branch's plan
// has no reason to hold — so for most of the people named, the plan was invisible.
//
// Two things happen for each step, and they answer different halves of that:
//
//   * a notification, which is the bell saying it is yours now; and
//   * a row on their task list, which is where somebody looks when they are deciding
//     what to do today rather than reacting to an alert.
//
// The task row is a mirror, not the record. The step itself stays the one true copy —
// it carries the note, the verifier and the history, and it is ticked off on the risk
// page. The mirror is refused edits for exactly that reason: see TaskItems.IsMirrored.
internal sealed class WorkforceRiskNotices(
    MoteeDbContext dbContext,
    INotificationService notifications,
    ICurrentTenant currentTenant,
    TimeProvider timeProvider)
{
    public const string Subject = "workforce-risk-task";

    public const string Category = "Workforce risk";

    // Called after the save, never inside it.
    //
    // A bell that can fail an action somebody legitimately took is a worse trade than a
    // missed bell, and by the time this runs the plan is committed — so there is nothing
    // to roll back and nothing worth retrying against. The same bargain ApprovalNotices
    // strikes, for the same reason.
    public async Task OnPlanAsync(
        string riskId,
        string title,
        IReadOnlyList<WorkforceRiskTask> tasks,
        CancellationToken cancellationToken = default)
    {
        if (currentTenant.TenantId is not Guid tenantId)
        {
            return;
        }

        try
        {
            foreach (WorkforceRiskTask task in tasks)
            {
                await SyncAsync(tenantId, riskId, title, task, cancellationToken);
            }

            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Nothing to do but carry on. Deliberately not rethrown: see above.
        }
    }

    // One step changed — reassigned, re-dated, finished, skipped.
    public async Task OnTaskAsync(
        string riskId,
        string title,
        WorkforceRiskTask task,
        CancellationToken cancellationToken = default) =>
        await OnPlanAsync(riskId, title, [task], cancellationToken);

    // The plan is over: the risk was closed or dismissed, or the plan cancelled.
    //
    // Every notice goes back and every mirror row with it. "This is yours to do" stops
    // being true the moment the plan stops running, and a task list still carrying three
    // steps of a plan nobody is working is how a task list stops being read.
    public async Task OnPlanEndedAsync(
        IReadOnlyList<WorkforceRiskTask> tasks,
        CancellationToken cancellationToken = default)
    {
        if (currentTenant.TenantId is null)
        {
            return;
        }

        try
        {
            foreach (WorkforceRiskTask task in tasks)
            {
                await notifications.ClearAsync(
                    NotificationKind.RiskActionAssigned,
                    task.Id,
                    null,
                    cancellationToken);
            }

            List<Guid> taskIds = [.. tasks.Select(task => task.Id)];

            await dbContext.TaskItems
                .Where(item => item.SourceKind == TaskSourceKind.WorkforceRisk
                    && item.SourceId != null
                    && taskIds.Contains(item.SourceId!.Value))
                .ExecuteDeleteAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // As above.
        }
    }

    // A reminder to the owner, or an escalation to the verifier.
    //
    // Raised rather than synced, because this one is a prompt and not a standing
    // condition: the point is that somebody hears about it again, so a notice the
    // recipient read last week is cleared first and raised anew. Without that, nudging
    // twice would do nothing the second time — RaiseAsync is idempotent on purpose.
    public async Task OnReminderAsync(
        string riskId,
        string title,
        WorkforceRiskTask task,
        bool escalate,
        string? note,
        CancellationToken cancellationToken = default)
    {
        if (currentTenant.TenantId is not Guid tenantId)
        {
            return;
        }

        Guid? who = escalate ? task.ReviewerEmployeeId : task.AssigneeEmployeeId;

        if (who is not Guid employeeId)
        {
            return;
        }

        try
        {
            IReadOnlyList<Guid> accounts = await PortalUsers.AccountsOfAsync(
                dbContext, employeeId, cancellationToken);

            if (accounts.Count == 0)
            {
                return;
            }

            // Only this recipient's own notice is taken back and raised again, and
            // everybody else on the step keeps theirs. Clearing the lot would mean
            // escalating to the verifier quietly took the bell off the owner, who still
            // holds the work — so the one person being chased would be the one person no
            // longer being asked.
            List<Guid> others = await dbContext.Notifications
                .IgnoreQueryFilters()
                .Where(notice => notice.Kind == NotificationKind.RiskActionAssigned
                    && notice.SubjectId == task.Id
                    && !accounts.Contains(notice.UserId))
                .Select(notice => notice.UserId)
                .Distinct()
                .ToListAsync(cancellationToken);

            await notifications.ClearAsync(
                NotificationKind.RiskActionAssigned, task.Id, others, cancellationToken);

            string body = escalate
                ? $"{task.AssigneeName}'s action on \"{title}\" was due "
                    + $"{On(task.DueOn)} and is still open."
                : $"Your action on \"{title}\" is due {On(task.DueOn)}.";

            await TellAsync(
                tenantId,
                accounts,
                riskId,
                task,
                escalate ? $"Escalated: {title}" : $"Reminder: {title}",
                note is null ? body : $"{body} {note}",
                NotificationSeverity.Warning,
                cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // As above.
        }
    }

    // Brings the bell and the task list into line with one step as it now stands.
    //
    // Written as a sync rather than as "raise on create, clear on finish" because a step
    // is reassigned, re-dated and renamed as well as finished, and a pair of event
    // handlers would cover the first and last of those and drift on the rest. Here the
    // step's current state is the whole input, so there is no sequence of events to get
    // wrong.
    //
    // Does not save: the caller batches, so a plan of twelve steps is one round trip.
    private async Task SyncAsync(
        Guid tenantId,
        string riskId,
        string title,
        WorkforceRiskTask task,
        CancellationToken cancellationToken)
    {
        TaskItem? mirror = await dbContext.TaskItems
            .FirstOrDefaultAsync(
                item => item.SourceKind == TaskSourceKind.WorkforceRisk
                    && item.SourceId == task.Id,
                cancellationToken);

        bool settled = RiskRegister.IsSettled(task.State);

        // Nobody holds it, or it is over. Either way there is nothing to tell anybody and
        // nothing that belongs on a list.
        if (task.AssigneeEmployeeId is not Guid employeeId || settled)
        {
            await notifications.ClearAsync(
                NotificationKind.RiskActionAssigned, task.Id, null, cancellationToken);

            if (mirror is not null)
            {
                // Completed rather than deleted when the work was actually done: somebody
                // who cleared four things this week should see four, and a row that
                // vanishes on completion is a week that looks idle. A step skipped or
                // unassigned leaves nothing behind, because nothing was finished.
                if (task.State == RunTaskState.Completed)
                {
                    mirror.CompletedOn = DateOnly.FromDateTime(
                        (task.CompletedAt ?? timeProvider.GetUtcNow()).UtcDateTime);

                    mirror.UpdatedAt = timeProvider.GetUtcNow();
                }
                else
                {
                    dbContext.TaskItems.Remove(mirror);
                }
            }

            return;
        }

        if (mirror is null)
        {
            mirror = new TaskItem
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                Title = task.Title,
                AssigneeEmployeeId = employeeId,

                // Null on purpose: the entity's own word for a row raised by something
                // other than a person. It also keeps the step off the "assigned by me"
                // list of whoever happened to be the HR user that built the plan.
                CreatedByEmployeeId = null,
                Category = Category,
                SourceKind = TaskSourceKind.WorkforceRisk,
                SourceId = task.Id,
                CreatedAt = timeProvider.GetUtcNow(),
            };

            dbContext.TaskItems.Add(mirror);
        }
        else if (mirror.AssigneeEmployeeId != employeeId)
        {
            // Handed to somebody else. The previous holder's notice goes with it —
            // otherwise they keep a bell for work that is no longer theirs, and the
            // register has two people believing they own one step.
            await notifications.ClearAsync(
                NotificationKind.RiskActionAssigned, task.Id, null, cancellationToken);

            mirror.AssigneeEmployeeId = employeeId;
        }

        mirror.Title = task.Title;
        mirror.Notes = task.Description;
        mirror.Priority = Priority(task.Priority);
        mirror.DueOn = task.DueOn;
        mirror.CompletedOn = null;
        mirror.Link = ClientRoutes.WorkforceRisk(riskId);
        mirror.UpdatedAt = timeProvider.GetUtcNow();

        IReadOnlyList<Guid> accounts = await PortalUsers.AccountsOfAsync(
            dbContext, employeeId, cancellationToken);

        if (accounts.Count == 0)
        {
            return;
        }

        await TellAsync(
            tenantId,
            accounts,
            riskId,
            task,
            $"Action on: {title}",
            $"{task.Title}. Due {On(task.DueOn)}.",
            NotificationSeverity.Info,
            cancellationToken);
    }

    private async Task TellAsync(
        Guid tenantId,
        IReadOnlyList<Guid> accounts,
        string riskId,
        WorkforceRiskTask task,
        string title,
        string body,
        NotificationSeverity severity,
        CancellationToken cancellationToken)
    {
        IReadOnlySet<Guid> console = await PortalUsers.ConsoleAsync(
            dbContext, tenantId, accounts, cancellationToken);

        foreach (Guid userId in accounts)
        {
            await notifications.RaiseAsync(
                new RaiseNotificationRequest
                {
                    TenantId = tenantId,
                    UserId = userId,
                    Kind = NotificationKind.RiskActionAssigned,
                    Severity = severity,
                    Title = title,
                    Body = body,

                    // Per recipient. The risk screen sits behind a module a collaborator
                    // has no reason to hold, so somebody outside HR is sent to their own
                    // task list, where the mirror row above is waiting with the same link
                    // for anybody who can follow it.
                    Href = console.Contains(userId)
                        ? ClientRoutes.WorkforceRisk(riskId)
                        : ClientRoutes.MyTasks,

                    SubjectType = Subject,

                    // The step, not the risk. One risk's plan has several steps held by
                    // several people, and clearing by risk would take back the notice of
                    // everybody else the moment one of them finished.
                    SubjectId = task.Id,
                },
                cancellationToken);
        }
    }

    private static string On(DateOnly day) =>
        day.ToString("d MMMM yyyy", System.Globalization.CultureInfo.InvariantCulture);

    // Four priorities onto three. Critical and High both read as High, because a task
    // list that calls something Medium when the plan calls it Critical is the list
    // somebody trusts less.
    private static TaskPriority Priority(WorkflowTaskPriority priority) => priority switch
    {
        WorkflowTaskPriority.Critical or WorkflowTaskPriority.High => TaskPriority.High,
        WorkflowTaskPriority.Low => TaskPriority.Low,
        _ => TaskPriority.Medium,
    };
}
