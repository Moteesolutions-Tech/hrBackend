using Microsoft.EntityFrameworkCore;
using Motee.Application.Notifications;
using Motee.Application.Tenancy;
using Motee.Domain.Common;
using Motee.Domain.Notifications;
using Motee.Domain.Work;
using Motee.Infrastructure.Common;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Work;

// Tells somebody that work has landed on their list.
//
// The plainest gap left in the product, and it had been there since tasks shipped: a
// manager wrote a task onto somebody's list and nothing told that person. They found out
// by opening the tasks screen and noticing a row that had not been there yesterday —
// fine for whoever lives on that screen, useless for everybody else.
//
// Only for work somebody else gave you. A task written for yourself raises nothing: that
// is the single most common thing either task screen does, and a bell for it is how
// people learn to ignore the bell. The rule lives here rather than at the call sites so
// that there is one copy of it.
//
// Nothing here covers rows mirroring a workforce risk action plan. Those are written
// straight onto the list by WorkforceRiskNotices rather than through the task service, so
// they never reach this class, and they carry RiskActionAssigned instead — see the note
// on NotificationKind.TaskAssigned.
internal sealed class TaskNotices(
    MoteeDbContext dbContext,
    INotificationService notifications,
    ICurrentTenant currentTenant)
{
    public const string Subject = "task";

    // Work somebody has just been given.
    //
    // Raised on creation and again on reopening, because "not finished after all" is the
    // other half of the same decision and a reopened task is work that is theirs again.
    public async Task OnAssignedAsync(
        TaskItem task,
        CancellationToken cancellationToken = default) =>
        await SafelyAsync(
            async tenantId =>
            {
                // Their own note to themselves. Nothing to tell anybody.
                if (task.CreatedByEmployeeId == task.AssigneeEmployeeId)
                {
                    return;
                }

                IReadOnlyList<Guid> accounts = await PortalUsers.AccountsOfAsync(
                    dbContext, task.AssigneeEmployeeId, cancellationToken);

                if (accounts.Count == 0)
                {
                    // On the payroll, never given a login. The task is still theirs.
                    return;
                }

                string from = await NameAsync(task.CreatedByEmployeeId, cancellationToken);

                IReadOnlySet<Guid> console = await PortalUsers.ConsoleAsync(
                    dbContext, tenantId, accounts, cancellationToken);

                foreach (Guid userId in accounts)
                {
                    await notifications.RaiseAsync(
                        new RaiseNotificationRequest
                        {
                            TenantId = tenantId,
                            UserId = userId,
                            Kind = NotificationKind.TaskAssigned,
                            Severity = task.Priority == TaskPriority.High
                                ? NotificationSeverity.Warning
                                : NotificationSeverity.Info,
                            Title = $"Task from {from}: {task.Title}",
                            Body = Body(task, from),

                            // Per recipient, matching WorkforceRiskNotices: the HR
                            // console's task screen is behind screens an ordinary
                            // employee has no reason to reach, so they go to their own
                            // list — which is where the task is anyway.
                            Href = console.Contains(userId)
                                ? ClientRoutes.Tasks
                                : ClientRoutes.MyTasks,

                            SubjectType = Subject,
                            SubjectId = task.Id,
                        },
                        cancellationToken);
                }
            },
            cancellationToken);

    // Finished, or gone. Either way "this is yours to do" has stopped being true, and a
    // bell pointing at a task that no longer exists is worse than no bell at all.
    //
    // Keyed on the task rather than the person: somebody with four tasks who finishes one
    // keeps the other three asks.
    public async Task OnSettledAsync(
        Guid taskId,
        CancellationToken cancellationToken = default) =>
        await SafelyAsync(
            async _ => await notifications.ClearAsync(
                NotificationKind.TaskAssigned, taskId, null, cancellationToken),
            cancellationToken);

    private static string Body(TaskItem task, string from)
    {
        string opening = $"{from} has put this on your task list.";

        return task.DueOn is DateOnly due
            ? $"{opening} Due {due.ToString(
                "d MMMM yyyy", System.Globalization.CultureInfo.InvariantCulture)}."
            : opening;
    }

    private async Task<string> NameAsync(
        Guid? employeeId,
        CancellationToken cancellationToken)
    {
        if (employeeId is not Guid id)
        {
            // Raised by a background job rather than a person. Nothing is named rather
            // than naming nobody, and the sentence still reads.
            return "Motee";
        }

        string? name = await dbContext.Employees
            .AsNoTracking()
            .Where(employee => employee.Id == id)
            .Select(employee => employee.FirstName + " " + employee.LastName)
            .FirstOrDefaultAsync(cancellationToken);

        return string.IsNullOrWhiteSpace(name) ? "Somebody" : name;
    }

    // Called after the save, never inside it.
    //
    // A bell that can fail a write somebody legitimately made is a worse trade than a
    // missed bell, and by the time this runs the task is committed — so there is nothing
    // to roll back and nothing worth retrying against. The bargain WorkforceRiskNotices
    // and ApprovalNotices both strike, for the same reason.
    private async Task SafelyAsync(
        Func<Guid, Task> work,
        CancellationToken cancellationToken)
    {
        if (currentTenant.TenantId is not Guid tenantId)
        {
            return;
        }

        try
        {
            await work(tenantId);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Nothing to do but carry on. Deliberately not rethrown: see above.
        }
    }
}
