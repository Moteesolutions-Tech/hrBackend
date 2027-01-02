using Microsoft.EntityFrameworkCore;
using Motee.Application.Notifications;
using Motee.Application.Tenancy;
using Motee.Domain.Authorization;
using Motee.Domain.Common;
using Motee.Domain.Employees;
using Motee.Domain.Helpdesk;
using Motee.Domain.Notifications;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Helpdesk;

// Tells people about help desk tickets.
//
// Nothing did. A ticket was raised and sat in a queue nobody was told about; it was
// assigned to somebody who found out by opening the screen; it was answered, and the
// person waiting on the answer heard nothing. The alerts the client shows are its own,
// raised in the browser of whoever pressed the button — so the one person guaranteed to
// see one is the person who already knew.
//
// Three notices, addressed to three different people:
//
//   * raised     → whoever can act on the queue, so a new ticket is not waiting on
//                  somebody noticing it;
//   * assigned   → the agent it was given to;
//   * updated    → the person who raised it, when it moves or is answered.
//
// Every one of them is raised after the save and swallows its own failures. A bell that
// can fail the action it is reporting is a worse trade than a missed bell, and by the
// time this runs the ticket is committed — there is nothing to roll back and nothing
// worth retrying against. The same bargain SchemeNotifier and ApprovalNotices strike.
internal sealed class HelpdeskNotices(
    MoteeDbContext dbContext,
    INotificationService notifications,
    ICurrentTenant currentTenant,
    Authorization.ModuleAudience audience)
{
    public const string Subject = "helpdesk-ticket";

    // The queue's own module. Edit rather than View, because holding a queue read-only
    // is not being on it: an Auditor and a ReadOnly level both hold workspace.helpdesk
    // and neither can answer anything.
    private const string Module = "workspace.helpdesk";

    public async Task OnRaisedAsync(
        HelpdeskTicket ticket,
        bool reopened = false,
        CancellationToken cancellationToken = default) =>
        await SafelyAsync(
            async tenantId =>
            {
                string who = await NameAsync(ticket.SubmitterEmployeeId, cancellationToken);

                IReadOnlyList<Guid> agents = await audience.ForAsync(
                    Module, PermissionAction.Edit, cancellationToken);

                foreach (Guid userId in agents)
                {
                    await notifications.RaiseAsync(
                        new RaiseNotificationRequest
                        {
                            TenantId = tenantId,
                            UserId = userId,
                            Kind = NotificationKind.TicketRaised,
                            Severity = Severity(ticket.Priority),
                            Title = reopened
                                ? $"Ticket reopened: {ticket.Subject}"
                                : $"New ticket: {ticket.Subject}",
                            Body = reopened
                                ? $"{who} reopened {ticket.Reference}: they say it is "
                                    + "not resolved."
                                : $"{who} raised {ticket.Reference} "
                                    + $"({TicketWords.Of(ticket.Priority)} priority).",
                            Href = ClientRoutes.Helpdesk,
                            SubjectType = Subject,
                            SubjectId = ticket.Id,
                        },
                        cancellationToken);
                }
            },
            cancellationToken);

    // Handed to an agent. Cleared from whoever held it before, so a reassigned ticket
    // stops sitting in the bell of somebody it is no longer waiting on.
    public async Task OnAssignedAsync(
        HelpdeskTicket ticket,
        CancellationToken cancellationToken = default) =>
        await SafelyAsync(
            async tenantId =>
            {
                Guid? assignee = ticket.AssigneeEmployeeId is Guid employeeId
                    ? await UserOfAsync(employeeId, cancellationToken)
                    : null;

                await notifications.ClearAsync(
                    NotificationKind.TicketAssigned,
                    ticket.Id,
                    assignee is Guid keep ? [keep] : null,
                    cancellationToken);

                if (assignee is not Guid userId)
                {
                    return;
                }

                await notifications.RaiseAsync(
                    new RaiseNotificationRequest
                    {
                        TenantId = tenantId,
                        UserId = userId,
                        Kind = NotificationKind.TicketAssigned,
                        Severity = Severity(ticket.Priority),
                        Title = $"Ticket assigned to you: {ticket.Subject}",
                        Body = $"{ticket.Reference} is yours to answer "
                            + $"({TicketWords.Of(ticket.Priority)} priority).",
                        Href = ClientRoutes.Helpdesk,
                        SubjectType = Subject,
                        SubjectId = ticket.Id,
                    },
                    cancellationToken);
            },
            cancellationToken);

    // The ticket moved on, and the person who raised it is owed the news.
    //
    // Re-raised rather than deduplicated. RaiseAsync treats kind, recipient and subject
    // as the identity of a notification, which is exactly right for a standing condition
    // and exactly wrong here: a ticket is answered several times and the submitter needs
    // to hear each time. So the previous one is taken back first and the newest stands
    // in its place — one live row per ticket, always saying the latest thing, rather
    // than twenty rows about one conversation or nineteen silent drops.
    //
    // byEmployeeId is whoever caused it. A submitter replying to their own ticket does
    // not need to be told they replied.
    public async Task OnUpdatedAsync(
        HelpdeskTicket ticket,
        Guid byEmployeeId,
        string what,
        CancellationToken cancellationToken = default) =>
        await SafelyAsync(
            async tenantId =>
            {
                if (byEmployeeId == ticket.SubmitterEmployeeId)
                {
                    return;
                }

                if (await UserOfAsync(ticket.SubmitterEmployeeId, cancellationToken)
                    is not Guid userId)
                {
                    return;
                }

                await notifications.ClearAsync(
                    NotificationKind.TicketUpdated, ticket.Id, null, cancellationToken);

                await notifications.RaiseAsync(
                    new RaiseNotificationRequest
                    {
                        TenantId = tenantId,
                        UserId = userId,
                        Kind = NotificationKind.TicketUpdated,
                        Severity = Tickets.IsFinished(ticket.Status)
                            ? NotificationSeverity.Success
                            : NotificationSeverity.Info,
                        Title = $"Your ticket was updated: {ticket.Subject}",
                        Body = $"{ticket.Reference}: {what}",

                        // The employee's own screen, not the console queue — which is
                        // behind a module the person who raised the ticket has no reason
                        // to hold.
                        Href = ClientRoutes.MyHelpdesk,
                        SubjectType = Subject,
                        SubjectId = ticket.Id,
                    },
                    cancellationToken);
            },
            cancellationToken);

    // Nobody is waiting on a settled ticket, so the ask goes back.
    public async Task OnSettledAsync(
        Guid ticketId,
        CancellationToken cancellationToken = default) =>
        await SafelyAsync(
            async _ => await notifications.ClearAsync(
                NotificationKind.TicketAssigned, ticketId, null, cancellationToken),
            cancellationToken);

    // Back on the open queue after the submitter said it was not resolved.
    //
    // The earlier "new ticket" notice is taken back first, or the queue would hear
    // nothing: kind, recipient and subject are the identity of a notification, and every
    // agent already has one about this ticket from the day it was raised.
    public async Task OnReopenedAsync(
        HelpdeskTicket ticket,
        CancellationToken cancellationToken = default)
    {
        await SafelyAsync(
            async _ => await notifications.ClearAsync(
                NotificationKind.TicketRaised, ticket.Id, null, cancellationToken),
            cancellationToken);

        await OnRaisedAsync(ticket, reopened: true, cancellationToken);
    }

    private static NotificationSeverity Severity(TicketPriority priority) =>
        priority is TicketPriority.Urgent or TicketPriority.High
            ? NotificationSeverity.Warning
            : NotificationSeverity.Info;

    private async Task<Guid?> UserOfAsync(Guid employeeId, CancellationToken cancellationToken)
    {
        Guid found = await dbContext.TenantMemberships
            .AsNoTracking()
            .Where(membership => membership.TenantId == currentTenant.TenantId
                && membership.EmployeeId == employeeId
                && membership.Status == Domain.Tenants.MembershipStatus.Active)
            .Select(membership => membership.UserId)
            .FirstOrDefaultAsync(cancellationToken);

        // Somebody in the org chart with no login cannot be notified. Not an error:
        // plenty of staff have a record and no account.
        return found == Guid.Empty ? null : found;
    }

    private async Task<string> NameAsync(Guid employeeId, CancellationToken cancellationToken)
    {
        Employee? employee = await dbContext.Employees
            .AsNoTracking()
            .FirstOrDefaultAsync(row => row.Id == employeeId, cancellationToken);

        if (employee is null)
        {
            return "Someone";
        }

        string name = $"{employee.FirstName} {employee.LastName}".Trim();

        return string.IsNullOrWhiteSpace(name) ? "Someone" : name;
    }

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

// How a priority reads in a sentence somebody is shown.
internal static class TicketWords
{
    public static string Of(TicketPriority priority) => priority switch
    {
        TicketPriority.Urgent => "urgent",
        TicketPriority.High => "high",
        TicketPriority.Low => "low",
        _ => "medium",
    };
}
