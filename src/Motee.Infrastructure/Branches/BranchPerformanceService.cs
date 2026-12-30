using Microsoft.EntityFrameworkCore;
using Motee.Application.Branches;
using Motee.Application.Common;
using Motee.Application.Tenancy;
using Motee.Domain.Branches;
using Motee.Domain.Employees;
using Motee.Domain.Organisation;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Branches;

internal sealed class BranchPerformanceService(
    MoteeDbContext dbContext,
    ICurrentTenant currentTenant,
    IRequestContext requestContext,
    TimeProvider timeProvider) : IBranchPerformanceService
{
    // What every company starts on, matching KPI_DEFS in the frontend's performance
    // engine. Declared rather than seeded: a company that has never opened the screen
    // still has targets, and a row of nulls would read as "target nought" on seven
    // indicators where higher is better.
    private static readonly IReadOnlyDictionary<BranchKpi, decimal> DefaultTargets =
        new Dictionary<BranchKpi, decimal>
        {
            [BranchKpi.TaskCompletion] = 90m,
            [BranchKpi.Compliance] = 90m,
            [BranchKpi.OverdueTasks] = 2m,
            [BranchKpi.Training] = 85m,
            [BranchKpi.Issues] = 2m,
            [BranchKpi.Attendance] = 95m,
            [BranchKpi.Punctuality] = 85m,
            [BranchKpi.SicknessRate] = 3m,
            [BranchKpi.Staffing] = 100m,
            [BranchKpi.Rating] = 3.5m,
        };

    // The headline score's default membership, also from the frontend's own
    // DEFAULT_SCORE_KPIS. Kept in step deliberately: a company that has never touched the
    // screen must score the same on both sides, or the dashboard and the emailed report
    // disagree on day one.
    private static readonly IReadOnlyList<BranchKpi> DefaultScoreKpis =
    [
        BranchKpi.TaskCompletion,
        BranchKpi.Compliance,
        BranchKpi.Attendance,
        BranchKpi.Training,
    ];

    private static readonly IReadOnlyDictionary<BranchKpi, decimal> EmptyTargets =
        new Dictionary<BranchKpi, decimal>();

    public async Task<BranchPerformanceSettingsDto> SettingsAsync(
        CancellationToken cancellationToken = default) =>
        Describe(await dbContext.BranchPerformanceSettings
            .AsNoTracking()
            .FirstOrDefaultAsync(cancellationToken));

    public async Task<BranchPerformanceResult> SaveSettingsAsync(
        BranchPerformanceSettingsRequest request,
        CancellationToken cancellationToken = default)
    {
        // Checked before anything is written, and per indicator: the units differ, so one
        // rule for all ten would either admit a rating of 97 or refuse a count of 150.
        foreach ((BranchKpi kpi, decimal target) in
            request.Targets ?? EmptyTargets)
        {
            if (!BranchReports.TargetIsSensible(kpi, target))
            {
                return BranchPerformanceResult.Failed(
                    BranchReportRefusal.TargetOutOfRange, kpi);
            }
        }

        // An empty list is a company with no headline score at all, which the dashboard
        // renders as a branch scoring nothing. Null means "leave it alone"; empty means
        // "score on nothing", and only the second is refused.
        if (request.ScoreKpis is { Count: 0 })
        {
            return BranchPerformanceResult.Failed(BranchReportRefusal.NoScoreKpis);
        }

        BranchPerformanceSettings row = await dbContext.BranchPerformanceSettings
            .FirstOrDefaultAsync(cancellationToken) ?? Create();

        DateTimeOffset now = timeProvider.GetUtcNow();

        // Merged, not replaced. The screen changes one target at a time and posts that
        // one; replacing the dictionary would silently reset the other nine to default.
        if (request.Targets is { Count: > 0 })
        {
            foreach ((BranchKpi kpi, decimal target) in request.Targets)
            {
                row.Targets[kpi] = target;
            }
        }

        if (request.ScoreKpis is { Count: > 0 })
        {
            row.ScoreKpis = [.. request.ScoreKpis.Distinct()];
        }

        row.UpdatedAt = now;

        await dbContext.SaveChangesAsync(cancellationToken);

        return BranchPerformanceResult.Ok(Describe(row));
    }

    public async Task<IReadOnlyList<BranchReportScheduleDto>> SchedulesAsync(
        CancellationToken cancellationToken = default)
    {
        List<BranchReportSchedule> rows = await dbContext.BranchReportSchedules
            .AsNoTracking()
            .Include(schedule => schedule.Recipients)
            .OrderBy(schedule => schedule.Name)
            .ToListAsync(cancellationToken);

        return await DescribeAllAsync(rows, cancellationToken);
    }

    public async Task<BranchReportScheduleDto?> ScheduleAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        BranchReportSchedule? row = await dbContext.BranchReportSchedules
            .AsNoTracking()
            .Include(schedule => schedule.Recipients)
            .FirstOrDefaultAsync(schedule => schedule.Id == id, cancellationToken);

        return row is null
            ? null
            : (await DescribeAllAsync([row], cancellationToken))[0];
    }

    public async Task<BranchReportResult> SaveScheduleAsync(
        Guid? id,
        BranchReportScheduleRequest request,
        CancellationToken cancellationToken = default)
    {
        List<BranchReportRecipient> wanted =
        [
            .. request.Recipients.Select(recipient => new BranchReportRecipient
            {
                EmployeeId = recipient.EmployeeId,
                Name = Tidy(recipient.Name, BranchReports.LongestRecipientName),
                Email = Tidy(recipient.Email, BranchReports.LongestEmail),
            }),
        ];

        List<BranchKpi> kpis = [.. request.Kpis.Distinct()];

        if (BranchReports.Check(request.Name, kpis, wanted) is BranchReportRefusal refusal
            and not BranchReportRefusal.None)
        {
            return BranchReportResult.Failed(refusal);
        }

        if (await UnknownBranchAsync(request.BranchIds, cancellationToken) is Guid branch)
        {
            return BranchReportResult.Failed(
                BranchReportRefusal.UnknownBranch, branch.ToString());
        }

        if (await UnknownRecipientAsync(wanted, cancellationToken) is Guid stranger)
        {
            return BranchReportResult.Failed(
                BranchReportRefusal.UnknownRecipient, stranger.ToString());
        }

        BranchReportSchedule? row = id is Guid existing
            ? await dbContext.BranchReportSchedules
                .Include(schedule => schedule.Recipients)
                .FirstOrDefaultAsync(schedule => schedule.Id == existing, cancellationToken)
            : null;

        if (id is not null && row is null)
        {
            return BranchReportResult.Failed(BranchReportRefusal.ScheduleNotFound);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        if (row is null)
        {
            row = new BranchReportSchedule
            {
                Id = Guid.NewGuid(),
                TenantId = currentTenant.TenantId ?? Guid.Empty,
                Name = request.Name.Trim(),
                CreatedAt = now,
                CreatedByUserId = Guid.TryParse(requestContext.UserId, out Guid author)
                    ? author
                    : null,
            };

            dbContext.BranchReportSchedules.Add(row);
        }
        else
        {
            row.Name = request.Name.Trim();
            row.UpdatedAt = now;
        }

        bool rescheduled = row.Frequency != request.Frequency
            || row.Weekday != request.Weekday
            || id is null;

        row.Frequency = request.Frequency;
        row.Weekday = request.Weekday;
        row.SendAt = request.SendAt;
        row.BranchIds = [.. request.BranchIds.Distinct()];
        row.Kpis = kpis;
        row.Format = request.Format;
        row.IsActive = request.IsActive;

        // Only when the cadence actually moved. Editing the recipient list must not push
        // the next run a week out — somebody adding a name on the Sunday before a Monday
        // report would otherwise skip that Monday without being told.
        if (rescheduled)
        {
            row.NextRunOn = BranchReports.NextRun(
                row.Frequency, row.Weekday, await TodayAsync(cancellationToken));
        }

        // Replaced wholesale. The screen posts the list it wants, and matching rows up one
        // by one would be the same writes with more ways to get a stale one wrong.
        //
        // By query rather than through the navigation, which is how the report delivery
        // recipients do it too. Marking the tracked children deleted *and* clearing them
        // out of the parent's collection counts as two removals of the same row: EF issues
        // the delete twice and the second finds nothing, which surfaces as a concurrency
        // exception on a save that has no concurrency in it.
        if (id is not null)
        {
            dbContext.BranchReportRecipients.RemoveRange(
                dbContext.BranchReportRecipients.Where(
                    recipient => recipient.ScheduleId == row.Id));
        }

        foreach (BranchReportRecipient recipient in wanted)
        {
            recipient.Id = Guid.NewGuid();
            recipient.TenantId = row.TenantId;
            recipient.ScheduleId = row.Id;

            dbContext.BranchReportRecipients.Add(recipient);
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        // Re-read rather than described from the tracked graph, whose Recipients
        // collection still holds the rows this save has just deleted.
        return BranchReportResult.Ok((await ScheduleAsync(row.Id, cancellationToken))!);
    }

    public async Task<BranchReportResult> SetScheduleActiveAsync(
        Guid id,
        bool isActive,
        CancellationToken cancellationToken = default)
    {
        BranchReportSchedule? row = await dbContext.BranchReportSchedules
            .Include(schedule => schedule.Recipients)
            .FirstOrDefaultAsync(schedule => schedule.Id == id, cancellationToken);

        if (row is null)
        {
            return BranchReportResult.Failed(BranchReportRefusal.ScheduleNotFound);
        }

        DateOnly today = await TodayAsync(cancellationToken);

        row.IsActive = isActive;
        row.UpdatedAt = timeProvider.GetUtcNow();

        // Only on the way back on, and only when the stored date has gone by. A report
        // paused for a quarter is due on a date months past; switching it on would
        // otherwise send that stale period on the next sweep. A pause leaves the date
        // alone, so switching off and straight back on the same day keeps the run.
        if (isActive && row.NextRunOn <= today)
        {
            row.NextRunOn = BranchReports.NextRun(row.Frequency, row.Weekday, today);
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        return BranchReportResult.Ok((await DescribeAllAsync([row], cancellationToken))[0]);
    }

    public async Task<bool> DeleteScheduleAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        BranchReportSchedule? row = await dbContext.BranchReportSchedules
            .FirstOrDefaultAsync(schedule => schedule.Id == id, cancellationToken);

        if (row is null)
        {
            return false;
        }

        // The deliveries stay. They are the record of reports that did go out, and
        // deleting a schedule in March must not erase February's send from the log —
        // which is why they carry the schedule's name rather than joining to it.
        dbContext.BranchReportSchedules.Remove(row);

        await dbContext.SaveChangesAsync(cancellationToken);

        return true;
    }

    public async Task<IReadOnlyList<BranchReportDeliveryDto>> DeliveriesAsync(
        Guid? scheduleId = null,
        CancellationToken cancellationToken = default)
    {
        IQueryable<BranchReportDelivery> rows = dbContext.BranchReportDeliveries.AsNoTracking();

        if (scheduleId is Guid only)
        {
            rows = rows.Where(delivery => delivery.ScheduleId == only);
        }

        return await rows
            .OrderByDescending(delivery => delivery.SentAt)
            .Select(delivery => new BranchReportDeliveryDto
            {
                Id = delivery.Id,
                ScheduleId = delivery.ScheduleId,
                ScheduleName = delivery.ScheduleName,
                SentAt = delivery.SentAt,
                Recipients = delivery.Recipients,
                PeriodLabel = delivery.PeriodLabel,
                BranchCount = delivery.BranchCount,
                Summary = delivery.Summary,
                Trigger = delivery.Trigger,
            })
            .ToListAsync(cancellationToken);
    }

    private BranchPerformanceSettings Create()
    {
        BranchPerformanceSettings row = new()
        {
            Id = Guid.NewGuid(),
            TenantId = currentTenant.TenantId ?? Guid.Empty,
            Targets = new Dictionary<BranchKpi, decimal>(DefaultTargets),
            ScoreKpis = [.. DefaultScoreKpis],
            CreatedAt = timeProvider.GetUtcNow(),
        };

        dbContext.BranchPerformanceSettings.Add(row);

        return row;
    }

    // Every indicator, defaults filled in, so the screen never has to know which targets
    // were saved and which were never touched.
    private static BranchPerformanceSettingsDto Describe(BranchPerformanceSettings? row)
    {
        Dictionary<BranchKpi, decimal> targets = new(DefaultTargets);

        foreach ((BranchKpi kpi, decimal target) in row?.Targets ?? [])
        {
            targets[kpi] = target;
        }

        return new BranchPerformanceSettingsDto
        {
            Targets = targets,
            ScoreKpis = row?.ScoreKpis is { Count: > 0 } chosen
                ? [.. chosen]
                : [.. DefaultScoreKpis],
            UpdatedAt = row?.UpdatedAt,
        };
    }

    // One pass over the employee recipients for the whole list, rather than two queries
    // per person: twenty-five recipients would otherwise be fifty round trips to answer a
    // question about twenty-five rows.
    private async Task<IReadOnlyList<BranchReportScheduleDto>> DescribeAllAsync(
        IReadOnlyList<BranchReportSchedule> rows,
        CancellationToken cancellationToken)
    {
        List<Guid> employeeIds =
        [
            .. rows
                .SelectMany(schedule => schedule.Recipients)
                .Select(recipient => recipient.EmployeeId)
                .OfType<Guid>()
                .Distinct(),
        ];

        Dictionary<Guid, (string Name, bool CanReceive)> people =
            await PeopleAsync(employeeIds, cancellationToken);

        Dictionary<Guid, string> authors = await AuthorsAsync(
            [.. rows.Select(schedule => schedule.CreatedByUserId).OfType<Guid>().Distinct()],
            cancellationToken);

        return
        [
            .. rows.Select(schedule => new BranchReportScheduleDto
            {
                Id = schedule.Id,
                Name = schedule.Name,
                Frequency = schedule.Frequency,
                Weekday = schedule.Weekday,
                SendAt = schedule.SendAt,
                BranchIds = schedule.BranchIds,
                Kpis = schedule.Kpis,
                Format = schedule.Format,
                IsActive = schedule.IsActive,
                NextRunOn = schedule.NextRunOn,
                LastSentAt = schedule.LastSentAt,
                CreatedAt = schedule.CreatedAt,
                CreatedBy = schedule.CreatedByUserId is Guid author
                    ? authors.GetValueOrDefault(author)
                    : null,
                Recipients =
                [
                    .. schedule.Recipients.Select(recipient => Describe(recipient, people)),
                ],
            }),
        ];
    }

    private static BranchReportRecipientDto Describe(
        BranchReportRecipient recipient,
        IReadOnlyDictionary<Guid, (string Name, bool CanReceive)> people)
    {
        if (recipient.EmployeeId is not Guid employeeId)
        {
            // A typed address has no account to lose, so there is nothing to be unable
            // to receive — the address either works or the send fails and says so.
            return new BranchReportRecipientDto
            {
                Name = recipient.Name ?? recipient.Email ?? "Unnamed recipient",
                Email = recipient.Email,
                CanReceive = true,
            };
        }

        (string Name, bool CanReceive) person = people.GetValueOrDefault(
            employeeId, (recipient.Name ?? "Former colleague", false));

        return new BranchReportRecipientDto
        {
            EmployeeId = employeeId,
            Name = person.Name,
            CanReceive = person.CanReceive,
        };
    }

    // In post and able to sign in, which is the same pair C8's recipients are judged on.
    // InPost rather than Active exactly: probation, sick leave and notice are all still
    // employment, and the two screens must not disagree about who receives a report.
    private async Task<Dictionary<Guid, (string Name, bool CanReceive)>> PeopleAsync(
        IReadOnlyList<Guid> employeeIds,
        CancellationToken cancellationToken)
    {
        if (employeeIds.Count == 0)
        {
            return [];
        }

        var rows = await dbContext.Employees
            .AsNoTracking()
            .Where(employee => employeeIds.Contains(employee.Id))
            .Select(employee => new
            {
                employee.Id,
                Name = employee.FirstName + " " + employee.LastName,
                InPost = EmployeeLifecycle.InPost.Contains(employee.Status),
                HasAccount = dbContext.TenantMemberships.Any(
                    membership => membership.EmployeeId == employee.Id
                        && membership.Status == MembershipStatus.Active),
            })
            .ToListAsync(cancellationToken);

        return rows.ToDictionary(
            row => row.Id,
            row => (row.Name.Trim(), row.InPost && row.HasAccount));
    }

    private async Task<Dictionary<Guid, string>> AuthorsAsync(
        IReadOnlyList<Guid> userIds,
        CancellationToken cancellationToken)
    {
        if (userIds.Count == 0)
        {
            return [];
        }

        var rows = await dbContext.Users
            .AsNoTracking()
            .Where(user => userIds.Contains(user.Id))
            .Select(user => new { user.Id, Name = user.FirstName + " " + user.LastName })
            .ToListAsync(cancellationToken);

        return rows.ToDictionary(row => row.Id, row => row.Name.Trim());
    }

    private async Task<Guid?> UnknownBranchAsync(
        IReadOnlyList<Guid> branchIds,
        CancellationToken cancellationToken)
    {
        if (branchIds.Count == 0)
        {
            return null;
        }

        List<Guid> wanted = [.. branchIds.Distinct()];

        HashSet<Guid> known =
        [
            .. await dbContext.Branches
                .AsNoTracking()
                .Where(branch => wanted.Contains(branch.Id))
                .Select(branch => branch.Id)
                .ToListAsync(cancellationToken),
        ];

        return wanted.FirstOrDefault(id => !known.Contains(id)) is Guid missing
            && missing != Guid.Empty
            ? missing
            : null;
    }

    // Refused at setup rather than discovered on the first of the month. An id that is
    // not an employee here would otherwise be a foreign key violation at save time, or a
    // recipient the run quietly skips for ever.
    private async Task<Guid?> UnknownRecipientAsync(
        IReadOnlyList<BranchReportRecipient> recipients,
        CancellationToken cancellationToken)
    {
        List<Guid> wanted =
        [
            .. recipients.Select(recipient => recipient.EmployeeId).OfType<Guid>().Distinct(),
        ];

        if (wanted.Count == 0)
        {
            return null;
        }

        HashSet<Guid> known =
        [
            .. await dbContext.Employees
                .AsNoTracking()
                .Where(employee => wanted.Contains(employee.Id))
                .Select(employee => employee.Id)
                .ToListAsync(cancellationToken),
        ];

        List<Guid> strangers = [.. wanted.Where(id => !known.Contains(id))];

        return strangers.Count > 0 ? strangers[0] : null;
    }

    // The company's own day, which is what a schedule is due on. A report "due on the 1st"
    // is due on the first where the company is, not wherever the server happens to run.
    private async Task<DateOnly> TodayAsync(CancellationToken cancellationToken)
    {
        Tenant? tenant = await dbContext.Tenants
            .AsNoTracking()
            .FirstOrDefaultAsync(
                row => row.Id == (currentTenant.TenantId ?? Guid.Empty), cancellationToken);

        return TenantClock.DayOf(timeProvider.GetUtcNow(), tenant?.Settings.TimeZoneId);
    }

    private static string? Tidy(string? value, int longest)
    {
        string trimmed = (value ?? string.Empty).Trim();

        return trimmed.Length == 0
            ? null
            : trimmed.Length > longest ? trimmed[..longest] : trimmed;
    }
}
