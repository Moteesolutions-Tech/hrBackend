using Microsoft.EntityFrameworkCore;
using Motee.Application.Sickness;
using Motee.Application.Tenancy;
using Motee.Domain.Attendance;
using Motee.Domain.Employees;
using Motee.Domain.Organisation;
using Motee.Domain.Sickness;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Sickness;

// One employee's sick pay entitlement as at a day: which scheme covers them, which
// steps apply, and how much is left.
//
// Its own class because two callers need it and neither should own it — the schemes
// endpoint answers "what is Ada entitled to", and the record screen answers "what does
// this absence get paid at". Both are the same question asked from different ends, and
// two copies of the walk would be two chances to disagree about a figure somebody
// disputes.
internal sealed class SicknessEntitlementReader(
    MoteeDbContext dbContext,
    ICurrentTenant currentTenant)
{
    // Monday to Friday, used where an employee has no schedule recorded. The least
    // wrong assumption: it makes their absence cost five days a week rather than seven,
    // which is what almost every contract says.
    private static readonly HashSet<DayOfWeek> DefaultWorkingDays =
    [
        DayOfWeek.Monday,
        DayOfWeek.Tuesday,
        DayOfWeek.Wednesday,
        DayOfWeek.Thursday,
        DayOfWeek.Friday,
    ];

    // Everything the day-walk needs about one employee as at a day, resolved once.
    //
    // Shared with the sick pay read rather than worked out twice. Which scheme covers
    // somebody, whether they are on probation, and which days they are contracted to
    // work are the same questions whichever screen is asking, and two resolutions would
    // be two chances for the entitlement page and the payslip to disagree about the
    // person rather than about the arithmetic.
    public async Task<SicknessBasis> BasisAsync(
        Guid employeeId,
        DateOnly asOf,
        CancellationToken cancellationToken = default)
    {
        SicknessSchemeEmployee employee = await EmployeeAsync(employeeId, asOf, cancellationToken);
        IReadOnlySet<DayOfWeek> workingDays = await WorkingDaysAsync(employeeId, cancellationToken);

        List<SicknessSchemeEnrolment> enrolments = await dbContext.SicknessSchemeEnrolments
            .AsNoTracking()
            .Where(enrolment => enrolment.EmployeeId == employeeId)
            .ToListAsync(cancellationToken);

        SicknessSchemeEnrolment? covering = SicknessSchemes.CoveringOn(enrolments, asOf);

        if (covering is null)
        {
            // On no scheme is not an error: they get statutory pay alone, and no company
            // scheme answers for them.
            return Bare(employee, workingDays, asOf, "Not enrolled on a sick pay scheme.");
        }

        // Archived schemes included on purpose. Somebody enrolled on one still has the
        // terms it sets until they are moved, and dropping it here would silently show
        // them as entitled to nothing.
        SicknessScheme? scheme = await dbContext.SicknessSchemes
            .AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.Id == covering.SchemeId, cancellationToken);

        if (scheme is null)
        {
            return Bare(employee, workingDays, asOf, "The enrolled scheme no longer exists.");
        }

        string? reason = SicknessSchemes.IneligibleBecause(scheme, employee, asOf);

        return new SicknessBasis
        {
            Scheme = scheme,
            Enrolment = covering,
            Employee = employee,
            Steps = SicknessSchemes.StepsFor(scheme, employee, asOf),
            WindowStart = SicknessSchemes.PeriodStart(
                scheme, employee, asOf, await LeaveYearMonthAsync(cancellationToken)),
            Eligible = reason is null,
            Reason = reason,
            WorkingDays = workingDays,
        };
    }

    // The days a company treats as public holidays. Exposed for the sick pay read, which
    // asks the same question over a different stretch.
    public async Task<IReadOnlySet<DateOnly>> PublicHolidaysAsync(
        DateOnly from,
        DateOnly to,
        CancellationToken cancellationToken = default) =>
        await HolidaysAsync(from, to, cancellationToken);

    public async Task<EmployeeSicknessSchemeDto> ForAsync(
        Guid employeeId,
        DateOnly asOf,
        CancellationToken cancellationToken = default)
    {
        SicknessBasis basis = await BasisAsync(employeeId, asOf, cancellationToken);

        if (basis.Scheme is not SicknessScheme scheme)
        {
            return Nothing(employeeId, asOf, basis.Reason!);
        }

        SicknessSchemeEmployee employee = basis.Employee;

        int enrolledCount = await dbContext.SicknessSchemeEnrolments
            .CountAsync(
                enrolment => enrolment.SchemeId == scheme.Id && enrolment.EffectiveTo == null,
                cancellationToken);

        SicknessSchemeDto described = SicknessSchemeService.Describe(scheme, enrolledCount);

        string? reason = basis.Reason;
        DateOnly windowStart = basis.WindowStart;
        IReadOnlyList<SicknessSchemeStep> steps = basis.Steps;

        if (reason is not null)
        {
            // Entitled to nothing yet, but the steps are still shown so somebody can see
            // what they will get once the waiting period or probation is behind them.
            return new EmployeeSicknessSchemeDto
            {
                EmployeeId = employeeId,
                On = asOf,
                Scheme = described,
                EffectiveFrom = basis.Enrolment!.EffectiveFrom,
                EffectiveTo = basis.Enrolment.EffectiveTo,
                Eligible = false,
                Reason = reason,
                PeriodStart = windowStart,
                PeriodEnd = asOf,
                Lines = [.. steps.Select(step => Line(scheme, step, employee, used: 0m))],
                Used = 0m,
                Remaining = 0m,
            };
        }

        SicknessUsage usage = SicknessSchemes.Consume(
            scheme,
            steps,
            employee,
            await AbsencesAsync(employeeId, scheme, employee, asOf, windowStart, cancellationToken),
            windowStart,
            asOf,
            asOf,
            basis.WorkingDays,
            await HolidaysAsync(windowStart, asOf, cancellationToken));

        List<SicknessEntitlementLineDto> lines = [];
        decimal granted = 0m;

        for (int index = 0; index < steps.Count; index++)
        {
            decimal entitledDays = SicknessSchemes.ToDays(scheme, steps[index], employee);
            decimal used = usage.PerStep[index];

            granted += entitledDays;

            lines.Add(new SicknessEntitlementLineDto
            {
                Label = steps[index].Label,
                PayPercent = steps[index].PayPercent,
                Entitled = steps[index].Amount,
                EntitledDays = entitledDays,
                Used = used,
                Remaining = Math.Max(0m, entitledDays - used),
            });
        }

        return new EmployeeSicknessSchemeDto
        {
            EmployeeId = employeeId,
            On = asOf,
            Scheme = described,
            EffectiveFrom = basis.Enrolment!.EffectiveFrom,
            EffectiveTo = basis.Enrolment.EffectiveTo,
            Eligible = true,
            PeriodStart = windowStart,
            PeriodEnd = asOf,
            Lines = lines,
            Used = usage.Used,
            Remaining = Math.Max(0m, granted - usage.Used),
        };
    }

    // On no scheme, or on one that has since been deleted. Their own working week and
    // start date still answer — statutory pay divides by their days, so those facts
    // matter even with no company scheme behind them.
    private static SicknessBasis Bare(
        SicknessSchemeEmployee employee,
        IReadOnlySet<DayOfWeek> workingDays,
        DateOnly asOf,
        string reason) => new()
        {
            Employee = employee,
            Steps = [],
            WindowStart = asOf,
            Eligible = false,
            Reason = reason,
            WorkingDays = workingDays,
        };

    private static EmployeeSicknessSchemeDto Nothing(
        Guid employeeId,
        DateOnly asOf,
        string reason) => new()
        {
            EmployeeId = employeeId,
            On = asOf,
            Eligible = false,
            Reason = reason,
            Lines = [],
            Used = 0m,
            Remaining = 0m,
        };

    private static SicknessEntitlementLineDto Line(
        SicknessScheme scheme,
        SicknessSchemeStep step,
        SicknessSchemeEmployee employee,
        decimal used)
    {
        decimal entitledDays = SicknessSchemes.ToDays(scheme, step, employee);

        return new SicknessEntitlementLineDto
        {
            Label = step.Label,
            PayPercent = step.PayPercent,
            Entitled = step.Amount,
            EntitledDays = entitledDays,
            Used = used,
            Remaining = Math.Max(0m, entitledDays - used),
        };
    }

    // The absences that count, over a stretch wide enough to include a spell that began
    // before the window. A spell's waiting days are served at its own start, so a window
    // that cut the spell in half would re-serve them and under-count what was used.
    private async Task<List<SicknessRecord>> AbsencesAsync(
        Guid employeeId,
        SicknessScheme scheme,
        SicknessSchemeEmployee employee,
        DateOnly asOf,
        DateOnly windowStart,
        CancellationToken cancellationToken)
    {
        // PerSpell means only the spell covering the day matters, and the window is the
        // day itself — so the lookback has to reach back far enough to find its start.
        DateOnly from = scheme.Period == EntitlementPeriod.PerSpell
            ? asOf.AddYears(-1)
            : windowStart.AddYears(-1);

        List<SicknessRecord> records = await dbContext.SicknessRecords
            .AsNoTracking()
            .Where(record => record.EmployeeId == employeeId
                && record.StartDate <= asOf
                && (record.EndDate == null || record.EndDate >= from))
            .ToListAsync(cancellationToken);

        // Rejected and cancelled absences are not absences. Filtered in memory because
        // the rule lives in the domain, and two spellings of "which statuses count"
        // would be one more than there should be.
        records = [.. records.Where(record => SicknessLifecycle.Counts(record.ApprovalStatus))];

        if (scheme.Period != EntitlementPeriod.PerSpell)
        {
            return records;
        }

        // Each spell afresh: only the one covering the day, plus anything it links to,
        // so coming in for a day does not restart the entitlement.
        return [.. records.Where(record => InTheCurrentSpell(scheme, record, employee, asOf, records))];
    }

    private static bool InTheCurrentSpell(
        SicknessScheme scheme,
        SicknessRecord record,
        SicknessSchemeEmployee employee,
        DateOnly asOf,
        IReadOnlyList<SicknessRecord> all)
    {
        // Walk back from the day through records that link to one another. A record is
        // in the current spell when a chain of linked absences reaches it.
        List<SicknessRecord> ordered = [.. all.OrderByDescending(row => row.StartDate)];

        DateOnly reach = asOf;
        HashSet<Guid> chain = [];

        foreach (SicknessRecord candidate in ordered)
        {
            (DateOnly start, DateOnly end) = Absences.Span(candidate, asOf);

            if (start > asOf)
            {
                continue;
            }

            if (end >= reach || SicknessSchemes.LinksTo(scheme, end, reach))
            {
                chain.Add(candidate.Id);
                reach = start;
            }
        }

        return chain.Contains(record.Id);
    }

    private async Task<SicknessSchemeEmployee> EmployeeAsync(
        Guid employeeId,
        DateOnly asOf,
        CancellationToken cancellationToken)
    {
        var row = await dbContext.Employees
            .AsNoTracking()
            .Where(employee => employee.Id == employeeId)
            .Select(employee => new
            {
                employee.StartDate,
                employee.EmploymentType,
                employee.WorkScheduleId,
            })
            .FirstAsync(cancellationToken);

        WorkSchedule? schedule = row.WorkScheduleId is Guid scheduleId
            ? await dbContext.WorkSchedules
                .AsNoTracking()
                .FirstOrDefaultAsync(candidate => candidate.Id == scheduleId, cancellationToken)
            : null;

        Guid? employmentTypeId = null;

        if (row.EmploymentType is EmploymentType kind)
        {
            // The employee carries the employment type as a kind while a scheme names
            // the configured types by id, so this matches through the config. Ordered by
            // name rather than taking Min(id): Postgres has no min(uuid).
            employmentTypeId = await dbContext.EmploymentTypeConfigs
                .AsNoTracking()
                .Where(config => config.Kind == kind && config.IsActive)
                .OrderBy(config => config.Name)
                .Select(config => (Guid?)config.Id)
                .FirstOrDefaultAsync(cancellationToken);
        }

        DateOnly startDate = row.StartDate ?? asOf;

        return new SicknessSchemeEmployee
        {
            StartDate = startDate,
            EmploymentTypeId = employmentTypeId,
            DaysPerWeek = schedule is null ? 5m : schedule.Days.Count,
            WeeklyHours = schedule is null ? 40m : WorkSchedules.WeeklyHours(schedule),

            // Probation is derived from the start date and the employment type's own
            // probation length rather than stored, so it cannot go stale.
            OnProbation = await OnProbationAsync(row.EmploymentType, startDate, asOf, cancellationToken),
        };
    }

    private async Task<bool> OnProbationAsync(
        EmploymentType? kind,
        DateOnly startDate,
        DateOnly asOf,
        CancellationToken cancellationToken)
    {
        if (kind is not EmploymentType type)
        {
            return false;
        }

        int months = await dbContext.EmploymentTypeConfigs
            .AsNoTracking()
            .Where(config => config.Kind == type && config.IsActive)
            .OrderBy(config => config.Name)
            .Select(config => config.ProbationMonths)
            .FirstOrDefaultAsync(cancellationToken);

        return months > 0 && asOf < startDate.AddMonths(months);
    }

    private async Task<IReadOnlySet<DayOfWeek>> WorkingDaysAsync(
        Guid employeeId,
        CancellationToken cancellationToken)
    {
        Guid? scheduleId = await dbContext.Employees
            .AsNoTracking()
            .Where(employee => employee.Id == employeeId)
            .Select(employee => employee.WorkScheduleId)
            .FirstOrDefaultAsync(cancellationToken);

        if (scheduleId is not Guid id)
        {
            return DefaultWorkingDays;
        }

        // Loaded whole rather than projected: Days is jsonb behind a value converter, so
        // selecting into an anonymous type does not reach the column.
        WorkSchedule? schedule = await dbContext.WorkSchedules
            .AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);

        return schedule is null || schedule.Days.Count == 0
            ? DefaultWorkingDays
            : [.. schedule.Days.Keys];
    }

    private async Task<IReadOnlySet<DateOnly>> HolidaysAsync(
        DateOnly from,
        DateOnly to,
        CancellationToken cancellationToken) =>
        (await dbContext.PublicHolidays
            .AsNoTracking()
            .Where(holiday => holiday.Date >= from && holiday.Date <= to)
            .Select(holiday => holiday.Date)
            .ToListAsync(cancellationToken))
        .ToHashSet();

    // The company's leave-year month, for a scheme whose window is the leave year. The
    // same fallback LeaveYearResolver makes, so the two cannot disagree about which year
    // a day is in.
    private async Task<int> LeaveYearMonthAsync(CancellationToken cancellationToken)
    {
        if (currentTenant.TenantId is not Guid tenantId)
        {
            return 1;
        }

        Domain.Tenants.TenantSettings? settings = await dbContext.Tenants
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Where(tenant => tenant.Id == tenantId)
            .Select(tenant => tenant.Settings)
            .FirstOrDefaultAsync(cancellationToken);

        int month = settings?.LeaveYearStartMonth ?? 1;

        return month is < 1 or > 12 ? 1 : month;
    }
}

// One employee's sick pay footing as at a day.
//
// Scheme is null where they are on none — which is not an error, and is why the rest of
// the record is still filled in: statutory pay divides by their own working week whether
// or not a company scheme covers them.
internal sealed record SicknessBasis
{
    public SicknessScheme? Scheme { get; init; }

    public SicknessSchemeEnrolment? Enrolment { get; init; }

    public required SicknessSchemeEmployee Employee { get; init; }

    // Service band chosen and part-time ratio applied. Empty where there is no scheme.
    public required IReadOnlyList<SicknessSchemeStep> Steps { get; init; }

    public required DateOnly WindowStart { get; init; }

    public required bool Eligible { get; init; }

    // Why the scheme pays nothing, where it does not.
    public string? Reason { get; init; }

    public required IReadOnlySet<DayOfWeek> WorkingDays { get; init; }
}
