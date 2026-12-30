using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Motee.Application.Auth;
using Motee.Application.Authorization;
using Motee.Application.Branches;
using Motee.Application.Exports;
using Motee.Application.Tenancy;
using Motee.Domain.Authorization;
using Motee.Domain.Branches;
using Motee.Domain.Employees;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Branches;

// Sending the branch reports that are due.
//
// Built on the same spine as the saved-report deliveries, and for the same reason: a
// report to four people is four files, not one file with four links to it. Two of the
// four may manage one site each and a third may see the region; one file cannot be all
// of those at once, and the version that would be produced instead is every branch in the
// company arriving in the inbox of somebody whose own screen shows them one.
//
// The one thing this does that C8 refuses is deliver to an address with no account
// behind it. A saved report can hold salaries and an address has no permissions, so that
// refusal is right there; a branch KPI summary is ten derived figures and devaycon
// confirmed the exception is wanted for regional owners and franchisees. Their copy
// carries whatever the schedule's own branch list says, because there is no account to
// resolve a reach from, and it reaches them as a signed link that expires rather than as
// a link into an app they cannot sign in to.
internal sealed class BranchReportRunner(
    MoteeDbContext dbContext,
    IUserPermissions permissions,
    IDataScopeResolver scopes,
    IExportService exports,
    IBranchFiguresService figures,
    ICurrentTenant currentTenant,
    TimeProvider timeProvider,
    ILogger<BranchReportRunner> logger) : IBranchReportRunner
{
    public async Task<BranchReportRunResult> SendDueAsync(
        DateOnly today,
        CancellationToken cancellationToken = default)
    {
        if (currentTenant.TenantId is not Guid tenantId)
        {
            // Nothing resolved a company, so there is nothing to send. The caller makes
            // the tenant ambient before calling.
            return new BranchReportRunResult();
        }

        List<BranchReportSchedule> due =
        [
            .. (await dbContext.BranchReportSchedules
                    .Include(schedule => schedule.Recipients)
                    .Where(schedule => schedule.IsActive)
                    .ToListAsync(cancellationToken))
                .Where(schedule => BranchReports.IsDue(schedule, today)),
        ];

        if (due.Count == 0)
        {
            return new BranchReportRunResult();
        }

        int sent = 0;
        int queued = 0;
        int skipped = 0;

        foreach (BranchReportSchedule schedule in due)
        {
            (int here, int passed) = await SendAsync(
                schedule, today, BranchReportTrigger.Scheduled, cancellationToken);

            queued += here;
            skipped += passed;

            if (here > 0)
            {
                sent++;
            }

            // Moved on from today, not from the date it was due. A company whose instance
            // was down for a fortnight gets one report when it comes back rather than
            // two, and advancing from the stale date would leave a weekly schedule
            // permanently behind, catching up one run a week.
            //
            // Advanced whether or not anybody was reachable: a schedule whose whole list
            // has left must not stay due for ever, re-reading the same nothing daily.
            schedule.NextRunOn = BranchReports.NextRun(
                schedule.Frequency, schedule.Weekday, today);
            schedule.UpdatedAt = timeProvider.GetUtcNow();

            // Only when something actually went. A schedule skipped because nobody on it
            // is still here has not run, and a timestamp claiming otherwise is the first
            // place somebody looks to find out why nothing arrived.
            if (here > 0)
            {
                schedule.LastSentAt = timeProvider.GetUtcNow();
            }
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        logger.LogInformation(
            "Sent {Sent} branch reports for tenant {TenantId}: {Queued} exports queued, "
                + "{Skipped} recipients skipped.",
            sent,
            tenantId,
            queued,
            skipped);

        return new BranchReportRunResult { Sent = sent, Queued = queued, Skipped = skipped };
    }

    public async Task<BranchReportRunResult> SendNowAsync(
        Guid scheduleId,
        CancellationToken cancellationToken = default)
    {
        BranchReportSchedule? schedule = await dbContext.BranchReportSchedules
            .Include(candidate => candidate.Recipients)
            .FirstOrDefaultAsync(candidate => candidate.Id == scheduleId, cancellationToken);

        if (schedule is null)
        {
            return BranchReportRunResult.Missing();
        }

        DateOnly today = await TodayAsync(cancellationToken);

        (int here, int passed) = await SendAsync(
            schedule, today, BranchReportTrigger.Manual, cancellationToken);

        // LastSentAt moves, NextRunOn does not. The first of the month is still the first
        // of the month: a manual send on the 3rd because the 1st failed should not push
        // the next one into February, which is the whole reason the log distinguishes a
        // manual run from a scheduled one.
        if (here > 0)
        {
            schedule.LastSentAt = timeProvider.GetUtcNow();
            schedule.UpdatedAt = timeProvider.GetUtcNow();
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        return new BranchReportRunResult
        {
            Sent = here > 0 ? 1 : 0,
            Queued = here,
            Skipped = passed,
        };
    }

    // One schedule's send. Returns how many exports were queued and how many recipients
    // were passed over.
    private async Task<(int Queued, int Skipped)> SendAsync(
        BranchReportSchedule schedule,
        DateOnly today,
        BranchReportTrigger trigger,
        CancellationToken cancellationToken)
    {
        (DateOnly from, DateOnly to) = Window(schedule.Frequency, today);
        string label = Label(from, to);

        int queued = 0;
        int skipped = 0;
        List<string> reached = [];

        foreach (BranchReportRecipient recipient in schedule.Recipients)
        {
            string? name = await QueueForAsync(
                schedule, recipient, from, to, label, cancellationToken);

            if (name is null)
            {
                skipped++;
                continue;
            }

            queued++;
            reached.Add(name);
        }

        if (queued == 0)
        {
            return (0, skipped);
        }

        // Append-only: a record of something that happened. The schedule's name and the
        // recipients' names are copied rather than joined, because a delivery outlives
        // the schedule it came from and a row naming a deleted schedule would render as
        // a blank in the log.
        dbContext.BranchReportDeliveries.Add(new BranchReportDelivery
        {
            Id = Guid.NewGuid(),
            TenantId = schedule.TenantId,
            ScheduleId = schedule.Id,
            ScheduleName = schedule.Name,
            SentAt = timeProvider.GetUtcNow(),
            Recipients = reached,
            PeriodLabel = label,
            BranchCount = schedule.BranchIds.Count,
            Summary = $"{queued} recipient(s), {schedule.Kpis.Count} indicator(s).",
            Trigger = trigger,
        });

        return (queued, skipped);
    }

    // One recipient's copy. Their name when it was queued, null when there is nothing to
    // send them.
    private async Task<string?> QueueForAsync(
        BranchReportSchedule schedule,
        BranchReportRecipient recipient,
        DateOnly from,
        DateOnly to,
        string label,
        CancellationToken cancellationToken)
    {
        if (recipient.EmployeeId is not Guid employeeId)
        {
            return await QueueForOutsiderAsync(
                schedule, recipient, from, to, label, cancellationToken);
        }

        // Still here, and still in post. A leaver stays on the list until somebody tidies
        // it, and the report should stop reaching them the day they go rather than the
        // day the list is tidied.
        Employee? employee = await dbContext.Employees
            .AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.Id == employeeId, cancellationToken);

        if (employee is null || !EmployeeLifecycle.InPost.Contains(employee.Status))
        {
            return null;
        }

        // The account behind them. Their copy is a link that needs signing in, so no
        // account means nothing to send rather than something to send badly.
        var account = await dbContext.TenantMemberships
            .AsNoTracking()
            .Where(membership => membership.EmployeeId == employeeId
                && membership.Status == MembershipStatus.Active)
            .Select(membership => new { membership.UserId })
            .FirstOrDefaultAsync(cancellationToken);

        if (account is null)
        {
            return null;
        }

        // Their account's address, never the one typed into the schedule. A leaver's old
        // personal address must not keep receiving a report because somebody typed it
        // once, which is why Name and Email on a recipient row are displayed and not
        // delivered to.
        string? email = await dbContext.Users
            .AsNoTracking()
            .Where(user => user.Id == account.UserId)
            .Select(user => user.Email)
            .FirstOrDefaultAsync(cancellationToken);

        if (string.IsNullOrWhiteSpace(email))
        {
            return null;
        }

        // Theirs, resolved now rather than when the schedule was set up: access changes
        // between March and November, and the copy they receive has to reflect what they
        // may see today.
        ResolvedPermissions held = await permissions.ForAsync(account.UserId, cancellationToken);

        DataScope granted = held.IsOwner
            ? DataScope.Everything
            : PermissionEvaluator.ScopeFor(
                held.Permissions, BranchModule, PermissionAction.View);

        // Not merely narrowed — excluded. Somebody who may no longer read the branch
        // module at all gets nothing, not a file of every branch and not an empty one.
        if (granted.ReachesNothing)
        {
            return null;
        }

        // Resolved against their own record, because "their own branch" means nothing
        // without knowing whose — and the answer is theirs, not the scheduler's.
        DataScope scope = await scopes.ResolveAsync(granted, employeeId, cancellationToken);

        if (scope.ReachesNothing)
        {
            return null;
        }

        // The schedule's list narrowed to what this recipient reaches, not passed
        // through. Asking the figures for a branch outside your reach is refused rather
        // than answered empty — right for a screen, wrong here: a regional report naming
        // five sites and sent to somebody who manages one would fail outright instead of
        // producing their one site.
        //
        // An empty list stays empty, which the figures read as "every branch they reach".
        IReadOnlyList<Guid> theirs =
            await NarrowAsync(schedule, scope, employeeId, cancellationToken);

        // Named branches, none of them theirs. Nothing to send rather than a file of
        // every branch they happen to reach, which is not the report that was scheduled.
        if (schedule.BranchIds.Count > 0 && theirs.Count == 0)
        {
            return null;
        }

        await exports.RequestBranchReportExportAsync(
            Filters(schedule, theirs, from, to, label, scope, employeeId),
            new ScheduledExportFor
            {
                DeliveryId = schedule.Id,
                ReportName = schedule.Name,
                UserId = account.UserId,
                Email = email,
            },
            cancellationToken);

        return $"{employee.FirstName} {employee.LastName}";
    }

    private async Task<IReadOnlyList<Guid>> NarrowAsync(
        BranchReportSchedule schedule,
        DataScope scope,
        Guid employeeId,
        CancellationToken cancellationToken)
    {
        if (schedule.BranchIds.Count == 0)
        {
            return [];
        }

        IReadOnlyList<Guid> reachable = await figures.ReachableAsync(
            Viewer.Of(scope, employeeId), cancellationToken);

        return [.. schedule.BranchIds.Where(reachable.Contains)];
    }

    // A typed address with no account behind it.
    //
    // There is no reach to resolve, so their copy carries exactly the branches the
    // schedule names and nothing wider. A schedule naming no branches would mean "every
    // branch the recipient may see", and for somebody with no permissions at all that
    // phrase has no answer — so it is refused here rather than answered with the whole
    // company.
    private async Task<string?> QueueForOutsiderAsync(
        BranchReportSchedule schedule,
        BranchReportRecipient recipient,
        DateOnly from,
        DateOnly to,
        string label,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(recipient.Email))
        {
            return null;
        }

        if (schedule.BranchIds.Count == 0)
        {
            logger.LogWarning(
                "Branch report {ScheduleId} names no branches, so the outside address on "
                    + "it was not sent to: there is no reach to resolve for an address "
                    + "with no account.",
                schedule.Id);

            return null;
        }

        await exports.RequestBranchReportExportAsync(
            Filters(
                schedule,
                [.. schedule.BranchIds],
                from,
                to,
                label,
                DataScope.Branches([.. schedule.BranchIds]),
                null),
            new ScheduledExportFor
            {
                // No delivery id and no user: the finished-export mail sends a signed
                // link straight to storage, because there is nothing here for them to
                // sign in to.
                ReportName = schedule.Name,
                Email = recipient.Email,
            },
            cancellationToken);

        await Task.CompletedTask;

        return recipient.Name ?? recipient.Email;
    }

    private static BranchReportExportFilters Filters(
        BranchReportSchedule schedule,
        IReadOnlyList<Guid> branchIds,
        DateOnly from,
        DateOnly to,
        string label,
        DataScope scope,
        Guid? viewerEmployeeId) => new()
        {
            BranchIds = branchIds,
            Kpis = [.. schedule.Kpis],
            Format = schedule.Format,
            From = from,
            To = to,
            PeriodLabel = label,
            Scope = scope,
            ViewerEmployeeId = viewerEmployeeId,
        };

    // The period the figures cover: the one that has just finished, not the one in
    // progress. A monthly report going out on the first of December is December's report
    // of November, and a report of the day it was sent would be a report of nothing.
    private static (DateOnly From, DateOnly To) Window(
        BranchReportFrequency frequency,
        DateOnly today) => frequency switch
        {
            BranchReportFrequency.Weekly => (today.AddDays(-7), today.AddDays(-1)),
            BranchReportFrequency.Monthly => LastMonth(today),
            _ => LastQuarter(today),
        };

    private static (DateOnly From, DateOnly To) LastMonth(DateOnly today)
    {
        DateOnly start = new DateOnly(today.Year, today.Month, 1).AddMonths(-1);

        return (start, start.AddMonths(1).AddDays(-1));
    }

    private static (DateOnly From, DateOnly To) LastQuarter(DateOnly today)
    {
        int quarter = ((today.Month - 1) / 3) + 1;
        DateOnly start = new DateOnly(today.Year, ((quarter - 1) * 3) + 1, 1).AddMonths(-3);

        return (start, start.AddMonths(3).AddDays(-1));
    }

    // "1–7 December 2026", as the report itself puts it. Stored on the delivery rather
    // than recomputed, because the period a run covered is a fact about that run and the
    // frequency can be changed afterwards.
    private static string Label(DateOnly from, DateOnly to) =>
        from.Year == to.Year && from.Month == to.Month
            ? $"{from.Day}–{to.Day} {to.ToString("MMMM yyyy", CultureInfo.InvariantCulture)}"
            : $"{from.ToString("d MMM yyyy", CultureInfo.InvariantCulture)} – "
                + $"{to.ToString("d MMM yyyy", CultureInfo.InvariantCulture)}";

    private async Task<DateOnly> TodayAsync(CancellationToken cancellationToken)
    {
        if (currentTenant.TenantId is not Guid tenantId)
        {
            return TenantClock.DayOf(timeProvider.GetUtcNow(), null);
        }

        TenantSettings? settings = await dbContext.Tenants
            .AsNoTracking()
            .Where(tenant => tenant.Id == tenantId)
            .Select(tenant => tenant.Settings)
            .FirstOrDefaultAsync(cancellationToken);

        return TenantClock.DayOf(
            timeProvider.GetUtcNow(), settings?.TimeZoneId);
    }

    // The module the figures are gated by, which is the one a recipient's reach is read
    // from. Branch performance and the branch register are one permission, as the
    // controller already has it.
    private const string BranchModule = "organization.branches";
}
