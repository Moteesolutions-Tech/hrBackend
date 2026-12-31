using Microsoft.EntityFrameworkCore;
using Motee.Application.Notifications;
using Motee.Application.Tenancy;
using Motee.Domain.Common;
using Motee.Domain.Documents;
using Motee.Domain.Notifications;
using Motee.Infrastructure.Common;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Documents;

// The bell for "you have not agreed to this yet".
//
// NotificationKind.AcknowledgementOutstanding has existed since the panel was built
// and nothing ever raised it: the acknowledgement report named who was outstanding,
// and chasing them was left to whoever read the screen. The web app's Send Reminder
// button showed a toast and sent nothing.
//
// Keyed to the version, not the document. Somebody who agreed to version 1 has not
// agreed to version 2, so a new version is a new ask and has to be able to ring a bell
// the old one already rang.
internal sealed class DocumentNotices(
    MoteeDbContext dbContext,
    INotificationService notifications,
    ICurrentTenant currentTenant)
{
    private const string Subject = "document-acknowledgement";

    // Returns how many people were actually told, which is not always how many are
    // outstanding: somebody with no account on the system cannot be rung, and somebody
    // who has turned this kind of notice off has said not to.
    public async Task<int> RemindAsync(
        HrDocument document,
        DocumentVersion current,
        IReadOnlyCollection<Guid> outstanding,
        CancellationToken cancellationToken)
    {
        if (outstanding.Count == 0 || currentTenant.TenantId is not Guid tenantId)
        {
            return 0;
        }

        List<Guid> chasing =
            await PortalUsers.AccountsOfManyAsync(dbContext, outstanding, cancellationToken);

        // Taken back first, then raised again.
        //
        // Raising alone would do nothing on the second click: RaiseAsync is idempotent on
        // (tenant, user, kind, subject), so the one person who most needs chasing — the
        // one who already has the notice and has ignored it — would be the one person a
        // reminder did not reach. A reminder that cannot repeat is not a reminder.
        //
        // Everybody not being chased keeps theirs. Nobody should, since a notice is
        // cleared when its holder agrees, but a stale row surviving a failed save is no
        // reason to take somebody's unread bell away.
        List<Guid> others = await dbContext.Notifications
            .IgnoreQueryFilters()
            .Where(notice => notice.Kind == NotificationKind.AcknowledgementOutstanding
                && notice.SubjectId == current.Id
                && !chasing.Contains(notice.UserId))
            .Select(notice => notice.UserId)
            .Distinct()
            .ToListAsync(cancellationToken);

        await notifications.ClearAsync(
            NotificationKind.AcknowledgementOutstanding, current.Id, others, cancellationToken);

        int told = 0;

        foreach (Guid userId in chasing)
        {
            bool raised = await notifications.RaiseAsync(
                new RaiseNotificationRequest
                {
                    TenantId = tenantId,
                    UserId = userId,
                    Kind = NotificationKind.AcknowledgementOutstanding,
                    Severity = NotificationSeverity.Warning,
                    Title = "Please confirm you have read this",
                    Body = $"{document.Name} is waiting for your acknowledgement.",

                    // Their own drawer, not the HR filing screen. The people being chased
                    // here are by definition the ones who cannot open that.
                    Href = ClientRoutes.MyDocuments,
                    SubjectType = Subject,
                    SubjectId = current.Id,
                },
                cancellationToken);

            if (raised)
            {
                told++;
            }
        }

        return told;
    }

    // Called when somebody agrees, so the ask stops being made.
    //
    // "This needs your acknowledgement" is false the moment they acknowledge, and a
    // panel that goes on asking for work already done is a panel people stop reading.
    public async Task ClearAsync(
        Guid versionId,
        Guid employeeId,
        CancellationToken cancellationToken)
    {
        List<Guid> theirs = await PortalUsers.AccountsOfAsync(
            dbContext, employeeId, cancellationToken);

        if (theirs.Count == 0)
        {
            return;
        }

        // Only this person's. Everybody else on the document is still being waited on.
        List<Guid> others = await dbContext.Notifications
            .IgnoreQueryFilters()
            .Where(notice => notice.Kind == NotificationKind.AcknowledgementOutstanding
                && notice.SubjectId == versionId
                && !theirs.Contains(notice.UserId))
            .Select(notice => notice.UserId)
            .Distinct()
            .ToListAsync(cancellationToken);

        await notifications.ClearAsync(
            NotificationKind.AcknowledgementOutstanding, versionId, others, cancellationToken);
    }
}
