using Microsoft.EntityFrameworkCore;
using Motee.Application.Approvals;
using Motee.Application.Notifications;
using Motee.Application.Tenancy;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Domain.Identity;
using Motee.Domain.Notifications;
using Motee.Infrastructure.Common;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Notifications;

// Tells the people a leave or sickness scheme says to tell.
//
// The scheme stores a list of role tokens; NotifyAudience turns those into parties;
// this turns the parties into accounts and raises one notification each.
//
// One class for both scheme types because the four lists are the same shape and the
// resolution is the same work — "the HR admins" means the same thing whichever
// event asked. Two copies would be two answers the first time one of them learns
// something, which is how the sickness module and the leave module end up
// disagreeing about who a line manager is.
// The approvals engine is reached through the provider rather than injected, and it
// has to be. The engine notifies its observers, one of which is the leave observer,
// which decides who to tell, which needs to know who the chain is waiting on — so
// constructor injection here is a cycle the container refuses to build:
//
//   IApprovalService -> IEnumerable<IApprovalObserver> -> LeaveApprovalObserver
//     -> LeaveNotices -> SchemeNotifier -> IApprovalService
//
// Resolved on demand instead, and only for the one token that needs it. The
// alternative was reading the approval tables here directly, which would put a
// second answer to "which step is current" next to the engine's — and that is the
// sort of duplicate this codebase pays for later.
internal sealed class SchemeNotifier(
    MoteeDbContext dbContext,
    ICurrentTenant currentTenant,
    INotificationService notifications,
    IServiceProvider services)
{
    // What to tell them, and about what.
    internal sealed record SchemeNotice
    {
        public required NotificationKind Kind { get; init; }

        public required Guid SubjectEmployeeId { get; init; }

        public required Guid SubjectId { get; init; }

        public required string SubjectType { get; init; }

        public required string Title { get; init; }

        public required string Body { get; init; }

        public string? Href { get; init; }

        public NotificationSeverity Severity { get; init; } = NotificationSeverity.Info;

        // The approval subject to read current approvers from, where the notify
        // list asks for them. Separate from SubjectId because a sickness record
        // and the approval deciding it are different things with different ids.
        public string? ApprovalSubjectType { get; init; }

        public Guid? ApprovalSubjectId { get; init; }

        // Named on a leave request, and nothing else has one.
        public Guid? ReliefEmployeeId { get; init; }
    }

    // Raised after the record has been saved, never before: a notification about an
    // absence that failed to save is a worse outcome than one that was not sent, and
    // the save is the thing the caller was asked to do.
    //
    // Failures here are swallowed for the same reason. The bell is not the point of
    // reporting an absence, and a notification table that can fail a sickness report
    // is a worse trade than a missed notification. The record is already committed by
    // the time this runs, so there is nothing to roll back and nothing to retry
    // against.
    public async Task NotifyAsync(
        IEnumerable<string> tokens,
        SchemeNotice notice,
        CancellationToken cancellationToken = default)
    {
        IReadOnlySet<NotifyParty> parties = NotifyAudience.Of(tokens);

        if (parties.Count == 0)
        {
            return;
        }

        if (currentTenant.TenantId is not Guid tenantId)
        {
            return;
        }

        try
        {
            HashSet<Guid> recipients = await RecipientsAsync(parties, notice, cancellationToken);

            foreach (Guid userId in recipients)
            {
                await notifications.RaiseAsync(
                    new RaiseNotificationRequest
                    {
                        TenantId = tenantId,
                        UserId = userId,
                        Kind = notice.Kind,
                        Severity = notice.Severity,
                        Title = notice.Title,
                        Body = notice.Body,
                        Href = notice.Href,
                        SubjectType = notice.SubjectType,
                        SubjectId = notice.SubjectId,
                    },
                    cancellationToken);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Nothing to do but carry on. Deliberately not rethrown: see above.
        }
    }

    private async Task<HashSet<Guid>> RecipientsAsync(
        IReadOnlySet<NotifyParty> parties,
        SchemeNotice notice,
        CancellationToken cancellationToken)
    {
        HashSet<Guid> recipients = [];

        // The two parties that mean a particular person.
        List<Guid> people = [];

        if (parties.Contains(NotifyParty.Subject))
        {
            people.Add(notice.SubjectEmployeeId);
        }

        if (parties.Contains(NotifyParty.LineManager))
        {
            Guid? managerId = await dbContext.Employees
                .AsNoTracking()
                .Where(employee => employee.Id == notice.SubjectEmployeeId)
                .Select(employee => employee.ManagerId)
                .FirstOrDefaultAsync(cancellationToken);

            if (managerId is Guid manager)
            {
                people.Add(manager);
            }
        }

        if (parties.Contains(NotifyParty.Relief) && notice.ReliefEmployeeId is Guid relief)
        {
            people.Add(relief);
        }

        if (people.Count > 0)
        {
            recipients.UnionWith(await UsersOfAsync(people, cancellationToken));
        }

        // The parties that mean whoever holds a level right now.
        Role[] wanted =
        [
            .. parties.Contains(NotifyParty.HrManagers) ? new[] { Role.HrManager } : [],
            .. parties.Contains(NotifyParty.HrAdmins) ? new[] { Role.HrAdmin } : [],
            .. parties.Contains(NotifyParty.Payroll) ? new[] { Role.Finance } : [],
        ];

        if (wanted.Length > 0)
        {
            recipients.UnionWith(await HoldersOfAsync(wanted, cancellationToken));
        }

        if (parties.Contains(NotifyParty.Owner))
        {
            recipients.UnionWith(await OwnersAsync(cancellationToken));
        }

        if (parties.Contains(NotifyParty.Approvers))
        {
            recipients.UnionWith(await ApproversAsync(notice, cancellationToken));
        }

        // An absence reported by HR should not put a notification in the bell of
        // whoever just reported it: they are looking at the screen that says it
        // worked. The subject is kept even when they did it themselves, because
        // "your leave was approved" is still news when you asked for it.
        return recipients;
    }

    // The accounts behind a set of employee records.
    //
    // Somebody in the org chart without a login cannot be notified. That is not an
    // error — plenty of staff have a record and no account — so they are simply
    // absent from the result.
    private async Task<List<Guid>> UsersOfAsync(
        IReadOnlyCollection<Guid> employeeIds,
        CancellationToken cancellationToken) =>
        await dbContext.Users
            .AsNoTracking()
            .Where(user => dbContext.TenantMemberships
                .Any(membership => membership.UserId == user.Id
                    && membership.EmployeeId != null
                    && employeeIds.Contains(membership.EmployeeId.Value)))
            .Select(user => user.Id)
            .ToListAsync(cancellationToken);

    // Whoever holds the levels these roles were seeded as.
    //
    // Matched on TemplateSlug rather than on name, because a tenant renames levels
    // freely and the slug is what survives that. A tenant that deleted a seeded
    // level outright has nobody here, which is the right answer: there is no level
    // to hold.
    //
    // Deactivated levels and leavers are excluded by AccessLevelHolders, the same
    // query the approvals and workflow engines use to decide who can act.
    private async Task<List<Guid>> HoldersOfAsync(
        IReadOnlyCollection<Role> roles,
        CancellationToken cancellationToken)
    {
        string[] slugs = [.. roles.Select(Roles.ToSlug)];

        List<Guid> levelIds = await dbContext.AccessLevels
            .AsNoTracking()
            .Where(level => level.TemplateSlug != null && slugs.Contains(level.TemplateSlug))
            .Select(level => level.Id)
            .ToListAsync(cancellationToken);

        List<Guid> holders = [];

        foreach (Guid levelId in levelIds)
        {
            holders.AddRange(
                await AccessLevelHolders.UserIds(dbContext, levelId).ToListAsync(cancellationToken));
        }

        return holders;
    }

    // The owner of *this* company.
    //
    // This read was never tenant-filtered — users are deliberately outside the global
    // filter, so `Where(user => user.IsOwner)` was every owner on the platform. An
    // absence notified to "administrator" therefore addressed every other company's
    // owner too, carrying an employee's name and dates with it.
    //
    // Pre-existing rather than introduced by memberships, and latent only because
    // notifications are read back per company. Fixed properly here: the owner is a
    // property of a membership now, so there is a company to filter by.
    private async Task<List<Guid>> OwnersAsync(CancellationToken cancellationToken) =>
        await dbContext.TenantMemberships
            .AsNoTracking()
            .Where(membership => membership.TenantId == currentTenant.TenantId
                && membership.IsOwner
                && membership.Status == Domain.Tenants.MembershipStatus.Active)
            .Select(membership => membership.UserId)
            .ToListAsync(cancellationToken);

    // Whoever can act on the approval in flight for this record.
    //
    // Read from the chain rather than guessed from a role, because that is the only
    // place that knows: a step can name a person, point at an access level, or have
    // been redirected by a delegation, and all three are decisions the approvals
    // engine already made. A role token here would notify a queue that is not
    // actually being waited on.
    private async Task<List<Guid>> ApproversAsync(
        SchemeNotice notice,
        CancellationToken cancellationToken)
    {
        if (notice.ApprovalSubjectType is not string subjectType
            || notice.ApprovalSubjectId is not Guid subjectId)
        {
            return [];
        }

        // Viewer.Everything, and this is one of the few places it is right. The
        // question is "who is this chain waiting on", asked by the system in order
        // to tell them — not "what may the person who just clicked see". Narrowing
        // it to the submitter would silently drop approvers out of their own
        // notification whenever an employee reports their own absence, which is
        // most of the time. Nothing read here reaches a response; it picks
        // recipients.
        IApprovalService approvals =
            (IApprovalService)services.GetService(typeof(IApprovalService))!;

        IReadOnlyList<ApprovalDto> chains = await approvals.ForSubjectAsync(
            subjectType, subjectId, Viewer.Everything, cancellationToken);

        List<Guid> approvers = [];
        List<Guid> namedEmployees = [];

        foreach (ApprovalDto chain in chains)
        {
            if (chain.CurrentStep is not ApprovalStepDto step)
            {
                continue;
            }

            if (step.ResolvedEmployeeId is Guid employeeId)
            {
                namedEmployees.Add(employeeId);
            }
            else if (step.ResolvedUserId is Guid userId)
            {
                // An approver with no employee record: the owner, standing in for a
                // position nobody fills. Going by the employee record alone told them
                // nothing, so the one person who could clear it never heard it was
                // theirs.
                approvers.Add(userId);
            }

            // A step waiting on a queue rather than a person. Everybody who can
            // clear it hears, which is what the queue means.
            if (step.ResolvedRoleId is Guid roleId)
            {
                approvers.AddRange(
                    await AccessLevelHolders.UserIds(dbContext, roleId)
                        .ToListAsync(cancellationToken));
            }
        }

        if (namedEmployees.Count > 0)
        {
            approvers.AddRange(await UsersOfAsync(namedEmployees, cancellationToken));
        }

        return approvers;
    }

    // A person's name for the body of a notice, or something neutral.
    //
    // "Someone" rather than an id or an empty string: the body is read by a human,
    // and a notification that says "reported sick" with nothing in front of it is
    // worse than one that admits it does not know.
    public async Task<string> NameOfAsync(Guid employeeId, CancellationToken cancellationToken)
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
}
