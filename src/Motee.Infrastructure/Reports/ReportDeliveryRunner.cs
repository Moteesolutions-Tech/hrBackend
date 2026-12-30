using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Motee.Application.Auth;
using Motee.Application.Authorization;
using Motee.Application.Exports;
using Motee.Application.Reports;
using Motee.Application.Tenancy;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Domain.Reports;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Reports;

// Sending the reports that are due, for one company.
//
// The thing worth understanding before reading any of it: a delivery to four people is
// four exports, not one file with four links to it.
//
// That is not a performance oversight, it is the feature. Two of the four may be team
// managers who should see their own department and not the company; a third may hold the
// pay permission and the fourth may not. One file cannot be all of those things at once,
// and the version that would be produced instead — generated under whoever built the
// schedule — is a salary report for the whole company arriving by email in the inbox of
// somebody whose own screen correctly narrows it to nine people.
//
// So each recipient's permissions are resolved here, at delivery time rather than at
// scheduling time, because somebody's access changes between a schedule being set up in
// March and running in November. Which columns they may see and how much of the data they
// reach are both re-derived per recipient and travel with their own export job.
internal sealed class ReportDeliveryRunner(
    MoteeDbContext dbContext,
    IUserPermissions permissions,
    IDataScopeResolver scopes,
    IExportService exports,
    ICurrentTenant currentTenant,
    TimeProvider timeProvider,
    ILogger<ReportDeliveryRunner> logger) : IReportDeliveryRunner
{
    public async Task<ReportDeliveryRunResult> SendDueAsync(
        DateOnly today,
        CancellationToken cancellationToken = default)
    {
        if (currentTenant.TenantId is not Guid tenantId)
        {
            // Nothing resolved a company, so there is nothing to send. The caller makes
            // the tenant ambient before calling; this is the guard that says so rather
            // than quietly running a query the filter will empty.
            return new ReportDeliveryRunResult();
        }

        List<ReportDelivery> due =
        [
            .. (await dbContext.ReportDeliveries
                    .Where(delivery => !delivery.IsPaused)
                    .ToListAsync(cancellationToken))
                .Where(delivery => ReportDeliveries.IsDue(delivery, today)),
        ];

        if (due.Count == 0)
        {
            return new ReportDeliveryRunResult();
        }

        int delivered = 0;
        int queued = 0;
        int skipped = 0;

        foreach (ReportDelivery delivery in due)
        {
            SavedReport? report = await dbContext.SavedReports
                .AsNoTracking()
                .FirstOrDefaultAsync(
                    candidate => candidate.Id == delivery.SavedReportId, cancellationToken);

            // The report has been deleted or archived since. The schedule is advanced
            // either way rather than left due — otherwise every run from now on picks it
            // up, finds nothing to send, and logs the same nothing for ever.
            if (report is null || report.IsArchived)
            {
                Advance(delivery, today, sent: false);
                continue;
            }

            // The report has gained a filter a delivered file cannot honour — somebody
            // edited it in the Studio after the schedule was set, which setting the
            // schedule cannot have refused because the filter was not there yet.
            //
            // Not sent, because the file would be the wrong report rather than an
            // incomplete one: "paid over 5,000,000" delivered as everybody, under the
            // report's own name. Advanced so the schedule does not go due for ever, and
            // logged with the column so the reason is findable.
            if (ReportService.UndeliverableFilter(report) is string undeliverable)
            {
                logger.LogWarning(
                    "Report delivery {DeliveryId} was not sent: the report filters on "
                        + "{Column} in a way a delivered file cannot express, so the file "
                        + "would contain rows the report does not show.",
                    delivery.Id,
                    undeliverable);

                Advance(delivery, today, sent: false);
                continue;
            }

            ReportDataset? dataset = ReportCatalogue.Find(report.Dataset);

            if (dataset is null)
            {
                // A dataset renamed out from under a saved report. Same reasoning.
                logger.LogWarning(
                    "Report delivery {DeliveryId} names dataset {Dataset}, which the "
                        + "catalogue no longer offers.",
                    delivery.Id,
                    report.Dataset);

                Advance(delivery, today, sent: false);
                continue;
            }

            List<Guid> recipients = await dbContext.ReportDeliveryRecipients
                .AsNoTracking()
                .Where(recipient => recipient.DeliveryId == delivery.Id)
                .Select(recipient => recipient.EmployeeId)
                .ToListAsync(cancellationToken);

            int sentHere = 0;

            foreach (Guid employeeId in recipients)
            {
                if (await QueueForAsync(delivery, report, dataset, employeeId, cancellationToken))
                {
                    sentHere++;
                }
                else
                {
                    skipped++;
                }
            }

            queued += sentHere;

            // Advanced whether or not anybody was reachable. A schedule whose whole list
            // has left must not stay due for ever, re-reading the same nothing hourly.
            Advance(delivery, today, sent: sentHere > 0);

            if (sentHere > 0)
            {
                delivered++;
            }
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        logger.LogInformation(
            "Sent {Delivered} scheduled reports for tenant {TenantId}: {Queued} exports "
                + "queued, {Skipped} recipients skipped.",
            delivered,
            tenantId,
            queued,
            skipped);

        return new ReportDeliveryRunResult
        {
            Delivered = delivered,
            Queued = queued,
            Skipped = skipped,
        };
    }

    // One recipient's copy. False when there is nothing to send them.
    private async Task<bool> QueueForAsync(
        ReportDelivery delivery,
        SavedReport report,
        ReportDataset dataset,
        Guid employeeId,
        CancellationToken cancellationToken)
    {
        // The account behind the employee. No account means no sign-in, and the file is
        // delivered as a link that needs one — so there is nothing to send rather than
        // something to send badly.
        var account = await dbContext.TenantMemberships
            .AsNoTracking()
            .Where(membership => membership.EmployeeId == employeeId
                && membership.Status == MembershipStatus.Active)
            .Select(membership => new { membership.UserId })
            .FirstOrDefaultAsync(cancellationToken);

        if (account is null)
        {
            return false;
        }

        // Still here, and still in post. A leaver stays on the recipient list until
        // somebody tidies it, and a scheduled salary report should stop reaching them the
        // day they go rather than the day the list is tidied.
        //
        // In post rather than Active exactly: probation, sick leave and notice are all
        // still employment, and asking for Active dropped those three without saying so.
        Employee? employee = await dbContext.Employees
            .AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.Id == employeeId, cancellationToken);

        if (employee is null || !EmployeeLifecycle.InPost.Contains(employee.Status))
        {
            return false;
        }

        string? email = await dbContext.Users
            .AsNoTracking()
            .Where(user => user.Id == account.UserId)
            .Select(user => user.Email)
            .FirstOrDefaultAsync(cancellationToken);

        if (string.IsNullOrWhiteSpace(email))
        {
            return false;
        }

        // Theirs, resolved now rather than when the schedule was set up. Somebody's access
        // changes between March and November, and the copy they receive has to reflect
        // what they may see today.
        ResolvedPermissions held = await permissions.ForAsync(account.UserId, cancellationToken);

        // Not merely narrowed — excluded. Somebody who may no longer read the dataset at
        // all gets nothing, not an empty file.
        if (!ReportCatalogue.CanRead(held.Permissions, held.IsOwner, dataset))
        {
            return false;
        }

        IReadOnlyList<ReportColumn> visible =
            ReportCatalogue.Visible(dataset, held.Permissions, held.IsOwner);

        // The report's own columns, minus any this recipient may not see. Two recipients
        // therefore receive differently shaped files, which is exactly what "each
        // recipient's own field permissions" means — the alternative is one file built to
        // the widest permission in the list.
        List<string> columns =
        [
            .. report.Columns.Where(key => visible.Any(column =>
                string.Equals(column.Key, key, StringComparison.OrdinalIgnoreCase))),
        ];

        // Nothing they may see. An export with no columns is a file with no columns, so
        // there is nothing to send.
        if (columns.Count == 0)
        {
            return false;
        }

        // A filter over a column they cannot see would leak it by halves — narrow on
        // salary, count the rows, repeat — so a filter they could not have set is dropped
        // rather than honoured. Dropping narrows nothing they are entitled to: it widens
        // the row set, and the scope below still bounds it.
        Dictionary<string, string?> filters = new(StringComparer.OrdinalIgnoreCase);

        foreach ((string key, string? value) in report.Filters)
        {
            if (visible.Any(column =>
                string.Equals(column.Key, key, StringComparison.OrdinalIgnoreCase)
                && column.Filterable))
            {
                filters[key] = value;
            }
        }

        // Resolved against this recipient's own record, because "their own department"
        // means nothing without knowing whose — and the answer is theirs, not the
        // scheduler's. Left unresolved it reaches nobody, so the copy that arrived would
        // be an empty file with no error to say why.
        DataScope scope = await scopes.ResolveAsync(
            ReportCatalogue.ScopeFor(held.Permissions, held.IsOwner, dataset),
            employeeId,
            cancellationToken);

        await exports.RequestScheduledReportExportAsync(
            new ReportExportFilters
            {
                Dataset = dataset.Key,
                Format = delivery.Format == ReportFileFormat.Csv
                    ? ReportExportFormat.Csv
                    : ReportExportFormat.Xlsx,
                Columns = columns,
                Filters = filters.Count == 0 ? null : filters,
                Scope = scope,

                // Some scopes are relative to the holder — OwnDepartment and OwnBranch
                // mean nothing without knowing whose. Theirs, not the scheduler's.
                ViewerEmployeeId = employeeId,
            },
            new ScheduledExportFor
            {
                DeliveryId = delivery.Id,
                ReportName = report.Name,
                UserId = account.UserId,
                Email = email,
            },
            cancellationToken);

        return true;
    }

    // Moved on from today, not from the date it was due. A company whose instance was down
    // for a week should get one report when it comes back, not seven — and advancing from
    // the stale date would leave a daily schedule permanently a week behind, catching up
    // one run per day.
    //
    // LastRunAt only moves when the report was actually sent. A schedule skipped because
    // its report was archived has still not run, and a timestamp claiming otherwise is the
    // one place somebody would look to find out why nothing arrived.
    private void Advance(ReportDelivery delivery, DateOnly today, bool sent)
    {
        delivery.NextRunOn = ReportDeliveries.NextRun(delivery.Frequency, today);
        delivery.UpdatedAt = timeProvider.GetUtcNow();

        if (sent)
        {
            delivery.LastRunAt = timeProvider.GetUtcNow();
        }
    }
}
