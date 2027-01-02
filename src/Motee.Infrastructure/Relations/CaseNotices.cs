using Microsoft.EntityFrameworkCore;
using Motee.Application.Notifications;
using Motee.Application.Tenancy;
using Motee.Domain.Common;
using Motee.Domain.Notifications;
using Motee.Domain.Relations;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Relations;

// Tells the two people a case is being run by and for.
//
// Not the employee the case is about. That is the rule this class is most careful
// about, and it is deliberate rather than an omission: telling somebody a disciplinary
// case has been opened against them is a decision with a process attached, and it waits
// for B36. Nothing here reads SubjectEmployeeId, which is the cheapest way to keep that
// true as the class grows.
//
//   * the case owner, when a case becomes theirs and when it runs past its date;
//   * the person who raised it, when it moves stage or its outcome is issued.
//
// A case carries a confidentiality level, and the notice bodies are written with that in
// mind: they name the case number and the stage, never the complaint, the allegation or
// the person. A Restricted case is readable by the people named on it — which is exactly
// who is told here — but the bell is read over somebody's shoulder on a train, so it
// says as little as it can while still being worth opening.
internal sealed class CaseNotices(
    MoteeDbContext dbContext,
    INotificationService notifications,
    ICurrentTenant currentTenant)
{
    public const string Subject = "er-case";

    // Given to an owner. Cleared from whoever held it before, so reassigning a case does
    // not leave it sitting in the bell of somebody who has handed it on.
    public async Task OnOwnedAsync(
        ErCase row,
        CancellationToken cancellationToken = default) =>
        await SafelyAsync(
            async tenantId =>
            {
                Guid? owner = row.CaseOwnerEmployeeId is Guid employeeId
                    ? await UserOfAsync(employeeId, cancellationToken)
                    : null;

                await notifications.ClearAsync(
                    NotificationKind.CaseAssigned,
                    row.Id,
                    owner is Guid keep ? [keep] : null,
                    cancellationToken);

                if (owner is not Guid userId || row.Stage == CaseStage.Closed)
                {
                    return;
                }

                await notifications.RaiseAsync(
                    new RaiseNotificationRequest
                    {
                        TenantId = tenantId,
                        UserId = userId,
                        Kind = NotificationKind.CaseAssigned,
                        Severity = NotificationSeverity.Warning,
                        Title = $"Case {row.CaseNumber} is yours",
                        Body = Target(row, $"You are the case owner for {row.CaseNumber}."),
                        Href = ClientRoutes.Case(row.Id),
                        SubjectType = Subject,
                        SubjectId = row.Id,
                    },
                    cancellationToken);
            },
            cancellationToken);

    // Past its target resolution date.
    //
    // The one standing condition here, raised by the nightly sweep, which is why it is
    // left to deduplicate itself rather than being taken back and re-raised: it is true
    // again every morning and the owner should be told once, not each night until they
    // act. Cleared when the case closes — see OnMovedAsync.
    public async Task<bool> OnOverdueAsync(
        Guid tenantId,
        ErCase row,
        DateOnly today,
        CancellationToken cancellationToken = default)
    {
        if (row.CaseOwnerEmployeeId is not Guid employeeId
            || await UserOfAsync(employeeId, cancellationToken) is not Guid userId)
        {
            return false;
        }

        int late = row.TargetResolutionOn is DateOnly target
            ? today.DayNumber - target.DayNumber
            : 0;

        return await notifications.RaiseAsync(
            new RaiseNotificationRequest
            {
                TenantId = tenantId,
                UserId = userId,
                Kind = NotificationKind.CaseOverdue,
                Severity = NotificationSeverity.Warning,
                Title = $"Case {row.CaseNumber} is overdue",
                Body = $"It passed its target resolution date "
                    + $"{(late == 1 ? "1 day" : $"{late} days")} ago, "
                    + $"at stage {CaseWords.Of(row.Stage)}.",
                Href = ClientRoutes.Case(row.Id),
                SubjectType = Subject,
                SubjectId = row.Id,
            },
            cancellationToken);
    }

    // Moved to a new stage, which includes the outcome being issued and the case being
    // closed. Told to the person who raised it, who otherwise has no way of knowing
    // their grievance went anywhere.
    //
    // Re-raised for the reason HelpdeskNotices re-raises: a case passes through up to
    // eight stages and the person who raised it is owed each one, while kind, recipient
    // and subject would make all but the first a silent drop.
    public async Task OnMovedAsync(
        ErCase row,
        CancellationToken cancellationToken = default) =>
        await SafelyAsync(
            async tenantId =>
            {
                // A closed case is waiting on nobody, so the owner's ask goes back
                // whatever the verdict was. The figures still report that it ran over;
                // there is simply no longer anything to do about it.
                if (row.Stage == CaseStage.Closed)
                {
                    await notifications.ClearAsync(
                        NotificationKind.CaseAssigned, row.Id, null, cancellationToken);

                    await notifications.ClearAsync(
                        NotificationKind.CaseOverdue, row.Id, null, cancellationToken);
                }

                if (row.RaisedByEmployeeId is not Guid raisedBy
                    || await UserOfAsync(raisedBy, cancellationToken) is not Guid userId)
                {
                    return;
                }

                await notifications.ClearAsync(
                    NotificationKind.CaseUpdated, row.Id, null, cancellationToken);

                bool issued = row.Stage is CaseStage.OutcomeIssued or CaseStage.Closed;

                await notifications.RaiseAsync(
                    new RaiseNotificationRequest
                    {
                        TenantId = tenantId,
                        UserId = userId,
                        Kind = NotificationKind.CaseUpdated,
                        Severity = issued
                            ? NotificationSeverity.Success
                            : NotificationSeverity.Info,
                        Title = issued
                            ? $"Case {row.CaseNumber}: outcome issued"
                            : $"Case {row.CaseNumber} moved to {CaseWords.Of(row.Stage)}",

                        // The outcome itself is not in the body. Somebody is entitled to
                        // be told their case has been decided; being told the decision in
                        // a notification, before anybody has spoken to them, is how a
                        // process goes wrong.
                        Body = issued
                            ? $"The case you raised has reached its outcome. "
                                + "Open it to read what was decided."
                            : $"The case you raised is now at stage "
                                + $"{CaseWords.Of(row.Stage)}.",

                        // The case screen sits behind admin.grievance. Somebody who
                        // raised a case against their own manager does not hold it, so
                        // this is a link they may not be able to follow — it is still
                        // the only screen that renders a case, and the notice is worth
                        // having without it. Flagged to the frontend.
                        Href = ClientRoutes.Case(row.Id),
                        SubjectType = Subject,
                        SubjectId = row.Id,
                    },
                    cancellationToken);
            },
            cancellationToken);

    // A target date that has not arrived yet reads better than silence on a case
    // somebody has just been handed.
    private static string Target(ErCase row, string opening) =>
        row.TargetResolutionOn is DateOnly target
            ? $"{opening} It is due to be resolved by {target:d MMMM yyyy}."
            : opening;

    private async Task<Guid?> UserOfAsync(Guid employeeId, CancellationToken cancellationToken)
    {
        // Filtered by tenant explicitly: memberships sit outside the global filter on
        // purpose, because the company chooser reads them before a company is current.
        // Every unfiltered read of this table has turned out to be a bug — see the
        // owner lookup in SchemeNotifier.
        Guid found = await dbContext.TenantMemberships
            .AsNoTracking()
            .Where(membership => membership.TenantId == currentTenant.TenantId
                && membership.EmployeeId == employeeId
                && membership.Status == Domain.Tenants.MembershipStatus.Active)
            .Select(membership => membership.UserId)
            .FirstOrDefaultAsync(cancellationToken);

        return found == Guid.Empty ? null : found;
    }

    private async Task SafelyAsync(Func<Guid, Task> work, CancellationToken cancellationToken)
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
            // The case is already committed by the time this runs. A bell that can fail
            // the move somebody legitimately made is the worse trade.
        }
    }
}

// How a stage reads in a sentence somebody is shown.
internal static class CaseWords
{
    public static string Of(CaseStage stage) => stage switch
    {
        CaseStage.Raised => "raised",
        CaseStage.Triage => "triage",
        CaseStage.Assigned => "assigned",
        CaseStage.Investigation => "investigation",
        CaseStage.Hearing => "hearing",
        CaseStage.OutcomeIssued => "outcome issued",
        CaseStage.Appeal => "appeal",
        _ => "closed",
    };
}
