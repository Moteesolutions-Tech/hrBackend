using Microsoft.EntityFrameworkCore;
using Motee.Application.Approvals;
using Motee.Application.Notifications;
using Motee.Application.Tenancy;
using Motee.Domain.Approvals;
using Motee.Domain.Authorization;
using Motee.Domain.Common;
using Motee.Domain.Identity;
using Motee.Domain.Notifications;
using Motee.Infrastructure.Common;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Approvals;

// Tells whoever a chain is waiting on that it is waiting on them.
//
// In the engine rather than in each module, because every way a step starts waiting on
// somebody belongs to the engine. A module knows when it submitted something; it does
// not know that a decision has carried the chain to a second approver, that a
// resubmission has put the first one back in the queue, or that a re-resolution has
// just found a department head for a step that had nobody. Eight modules each covering
// the first case is eight copies of a third of the answer.
//
// Only ever the current step. A notice per step at submission would tell four people
// about work three of them cannot do yet, and by the time they could, the chain may
// have been returned and the people changed.
internal sealed class ApprovalNotices(
    MoteeDbContext dbContext,
    INotificationService notifications,
    ICurrentTenant currentTenant)
{
    // Called after the save, never inside it. A notification table that can fail a
    // decision somebody legitimately gave is a worse trade than a missed bell, and by
    // the time this runs the decision is committed — so there is nothing to roll back
    // and nothing worth retrying against.
    //
    // reask is for a round that has started over. Ordinarily somebody who is still
    // being waited on keeps the notice they already have, read or not: re-raising it
    // would mark it unread again every time anything else about the chain moved. A
    // resubmission is the exception — the same approver is genuinely being asked a
    // second time, about a document they sent back, and a notice they read last week is
    // not a way of asking.
    public async Task OnMovedAsync(
        ApprovalDto approval,
        bool reask = false,
        CancellationToken cancellationToken = default)
    {
        if (currentTenant.TenantId is not Guid tenantId)
        {
            return;
        }

        try
        {
            // Nothing is waiting on anybody once the chain has settled, so the recipient
            // set is empty and the clear below takes back every notice it raised. A
            // queue that still reports work after the work was done is a queue people
            // stop opening.
            HashSet<Guid> recipients = approval.Status == ApprovalStatus.InProgress
                ? await RecipientsAsync(approval, cancellationToken)
                : [];

            await notifications.ClearAsync(
                NotificationKind.ApprovalRequested,
                approval.Id,
                reask ? null : recipients,
                cancellationToken);

            if (recipients.Count == 0)
            {
                return;
            }

            string title = ApprovalNotice.TitleFor(approval.DocumentType);

            string body = ApprovalNotice.BodyFor(
                approval.Title, approval.SubmittedByName, approval.CurrentStep?.Label);

            IReadOnlySet<Guid> console = await ConsoleUsersAsync(recipients, cancellationToken);

            foreach (Guid userId in recipients)
            {
                await notifications.RaiseAsync(
                    new RaiseNotificationRequest
                    {
                        TenantId = tenantId,
                        UserId = userId,
                        Kind = NotificationKind.ApprovalRequested,
                        Title = title,
                        Body = body,

                        // Per recipient, because the two portals serve the same screen
                        // under different paths and an approver sent to the wrong one
                        // lands on a route their shell refuses.
                        Href = console.Contains(userId)
                            ? ClientRoutes.Submission(approval.Id)
                            : ClientRoutes.MySubmission(approval.Id),

                        SubjectType = ApprovalNotice.Subject,
                        SubjectId = approval.Id,
                    },
                    cancellationToken);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Nothing to do but carry on. Deliberately not rethrown: see above.
        }
    }

    // The accounts the current step is waiting on.
    //
    // Read from the step rather than worked out from the template, because the step is
    // the only place that knows: a resolver may have landed on a named person, fallen to
    // the owner where the position is unfilled, or handed the step to an access level,
    // and all three are decisions the engine already made. Guessing here would notify a
    // queue that is not actually being waited on.
    private async Task<HashSet<Guid>> RecipientsAsync(
        ApprovalDto approval,
        CancellationToken cancellationToken)
    {
        if (approval.CurrentStep is not ApprovalStepDto step)
        {
            return [];
        }

        HashSet<Guid> recipients = [];

        // The account, not the employee record. Somebody in the org chart with no login
        // cannot be told anything, which is why the engine treats this field as the one
        // that says whether anybody can act at all.
        if (step.ResolvedUserId is Guid namedUserId)
        {
            recipients.Add(namedUserId);
        }

        // A step waiting on a queue rather than on a person. Everybody who could clear
        // it hears, because that is what a queue means — and the first of them to decide
        // decides, at which point the rest have their notice taken back.
        if (step.ResolvedRoleId is Guid roleId)
        {
            recipients.UnionWith(
                await AccessLevelHolders.UserIds(dbContext, roleId).ToListAsync(cancellationToken));
        }

        // Never the person the request is about, even where they hold the level that
        // answers the step. "Your own request needs your approval" is the notification
        // that teaches people to stop reading them.
        if (approval.SubjectEmployeeId is Guid subjectEmployeeId)
        {
            recipients.ExceptWith(
                await AccountsOfAsync(subjectEmployeeId, cancellationToken));
        }

        return recipients;
    }

    private async Task<List<Guid>> AccountsOfAsync(
        Guid employeeId,
        CancellationToken cancellationToken) =>
        await dbContext.TenantMemberships
            .AsNoTracking()
            .Where(membership => membership.EmployeeId == employeeId)
            .Select(membership => membership.UserId)
            .ToListAsync(cancellationToken);

    // Which of these people open the HR console, and which the self-service portal.
    //
    // The frontend's own rule, mirrored: the console is for somebody holding an access
    // level, and a line manager is scoped to the employee portal with a view of their
    // reports. So anybody holding a level that is not the seeded line-manager one works
    // in the console, and so does the owner, who holds no level and has every screen.
    //
    // Matched on TemplateSlug rather than on name, because a tenant renames levels
    // freely. A level a tenant created itself has no slug, which counts as the console:
    // it was created on a console screen for console work.
    private async Task<IReadOnlySet<Guid>> ConsoleUsersAsync(
        IReadOnlyCollection<Guid> userIds,
        CancellationToken cancellationToken)
    {
        string lineManager = Roles.ToSlug(Role.LineManager);

        List<Guid> owners = await dbContext.TenantMemberships
            .AsNoTracking()
            .Where(membership => membership.TenantId == currentTenant.TenantId
                && membership.IsOwner
                && userIds.Contains(membership.UserId))
            .Select(membership => membership.UserId)
            .ToListAsync(cancellationToken);

        List<Guid> levelled = await dbContext.UserAccessLevels
            .AsNoTracking()
            .Where(assignment => userIds.Contains(assignment.UserId))
            .Join(
                dbContext.AccessLevels.Where(level =>
                    level.Status == AccessLevelStatus.Active
                    && (level.TemplateSlug == null || level.TemplateSlug != lineManager)),
                assignment => assignment.AccessLevelId,
                level => level.Id,
                (assignment, _) => assignment.UserId)
            .ToListAsync(cancellationToken);

        return new HashSet<Guid>([.. owners, .. levelled]);
    }
}
