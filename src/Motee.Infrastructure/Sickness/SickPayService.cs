using Microsoft.EntityFrameworkCore;
using Motee.Application.Common;
using Motee.Application.Countries;
using Motee.Application.Sickness;
using Motee.Application.Tenancy;
using Motee.Domain.Authorization;
using Motee.Domain.Common;
using Motee.Domain.Compensation;
using Motee.Domain.Employees;
using Motee.Domain.Sickness;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Sickness;

// What an absence is paid, and what a month of them costs payroll.
//
// The arithmetic is all in SickPay.Walk, which is the same walk the entitlement read uses
// with the money ignored. This service's job is everything around it: which scheme covers
// somebody, what they earn, which days they work, and — for the monthly export — which
// people the caller may see at all.
//
// Two of those deserve saying out loud, because both are places a payroll figure can be
// quietly wrong:
//
//   · The period read is narrowed to the caller's reach. It names people and amounts, so
//     a manager running it should get their own team and not the company's payroll.
//   · Schemes the company does not send to payroll are left out of the export, which is
//     what the scheme's own ExportToPayroll flag is for. People on no scheme stay in:
//     statutory pay is owed whether or not anybody configured a scheme.
internal sealed class SickPayService(
    MoteeDbContext dbContext,
    SicknessEntitlementReader entitlements,
    Authorization.EmployeeReach reach,
    ICurrentTenant currentTenant,
    ICountryProfileProvider countries,
    IRequestContext requestContext,
    Common.TenantDay tenantDay,
    TimeProvider timeProvider) : ISickPayService
{
    // Read once per request. The period export asks for them on every employee, and the
    // rates cannot change inside one read.
    private List<StatutorySickPayRate>? _rates;

    public async Task<AbsenceSickPayDto?> ForAbsenceAsync(
        Guid recordId,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        SicknessRecord? record = await dbContext.SicknessRecords
            .AsNoTracking()
            .FirstOrDefaultAsync(row => row.Id == recordId, cancellationToken);

        // Out of reach reads as not found, the same answer as an absence that does not
        // exist. Confirming that an id is real is itself a fact about somebody's sickness.
        if (record is null
            || !await reach.ReachesAsync(viewer, record.EmployeeId, cancellationToken))
        {
            return null;
        }

        DateOnly today = await tenantDay.TodayAsync(cancellationToken);
        (DateOnly start, DateOnly end) = Absences.Span(record, today);

        string currency = await CurrencyAsync(cancellationToken);
        Priced priced = await PriceAsync(record.EmployeeId, start, today, cancellationToken);

        IReadOnlyList<SickPayDayDto> days =
        [
            .. priced.Run.Days
                .Where(day => day.RecordId == recordId)
                .Select(Describe),
        ];

        var person = await dbContext.Employees
            .AsNoTracking()
            .Where(employee => employee.Id == record.EmployeeId)
            .Select(employee => new
            {
                employee.FirstName,
                employee.LastName,
                employee.EmployeeNumber,
            })
            .FirstAsync(cancellationToken);

        return new AbsenceSickPayDto
        {
            RecordId = recordId,
            EmployeeId = record.EmployeeId,
            EmployeeName = $"{person.FirstName} {person.LastName}".Trim(),
            EmployeeNumber = person.EmployeeNumber,
            StartDate = start,
            EndDate = end,
            SchemeName = priced.Basis.Scheme?.Name,
            PayrollCode = priced.Basis.Scheme?.PayrollCode,
            Eligible = priced.Basis.Eligible,
            Reason = priced.Basis.Reason,
            Currency = currency,
            WeeklyEarnings = priced.WeeklyEarnings ?? 0m,
            SalaryOnRecord = priced.WeeklyEarnings is not null,
            Days = days,
            CompanyTotal = days.Sum(day => day.CompanyAmount),
            StatutoryTotal = days.Sum(day => day.StatutoryAmount),
            DaysPaid = days
                .Where(day => day.StepLabel != SickPay.Unpaid)
                .Sum(day => day.Portion),
        };
    }

    public async Task<SickPayPeriodDto> ForPeriodAsync(
        SickPayPeriodQuery query,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        DateOnly today = await tenantDay.TodayAsync(cancellationToken);

        // The month containing today, which is the period somebody running payroll means
        // when they name none.
        DateOnly from = query.From ?? new DateOnly(today.Year, today.Month, 1);
        DateOnly to = query.To ?? from.AddMonths(1).AddDays(-1);

        string currency = await CurrencyAsync(cancellationToken);

        if (to < from)
        {
            return Empty(from, to, currency);
        }

        IQueryable<SicknessRecord> records = dbContext.SicknessRecords
            .AsNoTracking()
            .Where(record => record.StartDate <= to
                && (record.EndDate == null || record.EndDate >= from));

        // Before the caller's own filters: reach is not something a filter can widen.
        if (!viewer.ReachesEveryone)
        {
            IQueryable<Guid> reachable = reach.IdsOf(viewer);
            records = records.Where(record => reachable.Contains(record.EmployeeId));
        }

        if (query.DepartmentId is Guid department)
        {
            IQueryable<Guid> inDepartment = dbContext.Employees
                .Where(employee => employee.DepartmentId == department)
                .Select(employee => employee.Id);

            records = records.Where(record => inDepartment.Contains(record.EmployeeId));
        }

        if (query.BranchId is Guid branch)
        {
            IQueryable<Guid> inBranch = dbContext.Employees
                .Where(employee => employee.BranchId == branch)
                .Select(employee => employee.Id);

            records = records.Where(record => inBranch.Contains(record.EmployeeId));
        }

        List<Guid> candidates = await records
            .Select(record => record.EmployeeId)
            .Distinct()
            .ToListAsync(cancellationToken);

        if (candidates.Count == 0)
        {
            return Empty(from, to, currency);
        }

        IReadOnlyDictionary<Guid, Person> people =
            await PeopleAsync(candidates, cancellationToken);

        List<SickPayPersonDto> lines = [];

        foreach (Guid employeeId in candidates)
        {
            Priced priced = await PriceAsync(employeeId, from, to, cancellationToken);

            // A scheme the company does not send to payroll is not part of the export.
            // Somebody on no scheme at all stays in: statutory pay is owed whether or not
            // anybody configured a scheme for them.
            if (priced.Basis.Scheme is SicknessScheme scheme && !scheme.ExportToPayroll)
            {
                continue;
            }

            IReadOnlyList<SickPayDayDto> days =
            [
                .. priced.Run.Days
                    .Where(day => day.Date >= from && day.Date <= to)
                    .Select(Describe),
            ];

            if (days.Count == 0)
            {
                continue;
            }

            Person who = people.TryGetValue(employeeId, out Person? found)
                ? found
                : new Person(string.Empty, null, null, null);

            lines.Add(new SickPayPersonDto
            {
                EmployeeId = employeeId,
                EmployeeName = who.Name,
                EmployeeNumber = who.Number,
                PayrollCode = priced.Basis.Scheme?.PayrollCode,
                SchemeName = priced.Basis.Scheme?.Name,
                DepartmentId = who.DepartmentId,
                DepartmentName = who.Department,

                // The figure every amount on this line was worked out from, and whether
                // there was one at all. Without the second, somebody with no salary
                // recorded is a row of zeroes that reads exactly like a week of unpaid
                // waiting days — and payroll signs it off.
                WeeklyEarnings = priced.WeeklyEarnings ?? 0m,
                SalaryOnRecord = priced.WeeklyEarnings is not null,
                DaysPaid = days
                    .Where(day => day.StepLabel != SickPay.Unpaid)
                    .Sum(day => day.Portion),
                CompanyAmount = days.Sum(day => day.CompanyAmount),
                StatutoryAmount = days.Sum(day => day.StatutoryAmount),
                Days = query.IncludeDays ? days : [],
            });
        }

        // By cost, because the first question anybody asks of a payroll export is which
        // figures are the large ones.
        lines = [.. lines
            .OrderByDescending(line => line.CompanyAmount + line.StatutoryAmount)
            .ThenBy(line => line.EmployeeName, StringComparer.OrdinalIgnoreCase)];

        return new SickPayPeriodDto
        {
            From = from,
            To = to,
            Currency = currency,
            People = lines,
            CompanyTotal = lines.Sum(line => line.CompanyAmount),
            StatutoryTotal = lines.Sum(line => line.StatutoryAmount),
            DaysPaid = lines.Sum(line => line.DaysPaid),
            PeopleCount = lines.Count,
        };
    }

    public async Task<IReadOnlyList<StatutorySickPayRateDto>> RatesAsync(
        CancellationToken cancellationToken = default) =>
        [
            .. (await dbContext.StatutorySickPayRates
                    .AsNoTracking()
                    .OrderByDescending(rate => rate.EffectiveFrom)
                    .ToListAsync(cancellationToken))
                .Select(Describe),
        ];

    public async Task<StatutorySickPayRateResult> SaveRateAsync(
        StatutorySickPayRateRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request.WeeklyRate < 0m)
        {
            return StatutorySickPayRateResult.Failed(
                SickPayRateOutcome.InvalidFigures, "weeklyRate");
        }

        if (request.WaitingDays < 0 || request.LinkingDays < 0)
        {
            return StatutorySickPayRateResult.Failed(
                SickPayRateOutcome.InvalidFigures, "waitingDays");
        }

        if (request.MaxWeeks <= 0)
        {
            return StatutorySickPayRateResult.Failed(
                SickPayRateOutcome.InvalidFigures, "maxWeeks");
        }

        if (request.LowerEarningsLimit is decimal floor && floor < 0m)
        {
            return StatutorySickPayRateResult.Failed(
                SickPayRateOutcome.InvalidFigures, "lowerEarningsLimit");
        }

        // A cap of nought pays nothing and a cap over a hundred is not a cap.
        if (request.EarningsPercentCap is decimal cap && cap is <= 0m or > 100m)
        {
            return StatutorySickPayRateResult.Failed(
                SickPayRateOutcome.InvalidFigures, "earningsPercentCap");
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        // Found by the day it starts rather than by id: a rate is identified by when it
        // takes effect, so saving 6 April twice is a correction to one figure and not a
        // second figure for the same day.
        StatutorySickPayRate? rate = await dbContext.StatutorySickPayRates
            .FirstOrDefaultAsync(
                row => row.EffectiveFrom == request.EffectiveFrom, cancellationToken);

        if (rate is null)
        {
            rate = new StatutorySickPayRate
            {
                Id = Guid.NewGuid(),
                EffectiveFrom = request.EffectiveFrom,
                CreatedAt = now,
            };

            dbContext.StatutorySickPayRates.Add(rate);
        }

        rate.WeeklyRate = request.WeeklyRate;
        rate.WaitingDays = request.WaitingDays;
        rate.LowerEarningsLimit = request.LowerEarningsLimit;
        rate.EarningsPercentCap = request.EarningsPercentCap;
        rate.LinkingDays = request.LinkingDays;
        rate.MaxWeeks = request.MaxWeeks;
        rate.Note = Blank(request.Note);
        rate.LastModifiedByUserId = CurrentUser();
        rate.UpdatedAt = now;

        await dbContext.SaveChangesAsync(cancellationToken);

        return StatutorySickPayRateResult.Ok(Describe(rate));
    }

    public async Task<bool> DeleteRateAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        StatutorySickPayRate? rate = await dbContext.StatutorySickPayRates
            .FirstOrDefaultAsync(row => row.Id == id, cancellationToken);

        if (rate is null)
        {
            return false;
        }

        dbContext.StatutorySickPayRates.Remove(rate);
        await dbContext.SaveChangesAsync(cancellationToken);

        return true;
    }

    // One employee, priced over a stretch.
    //
    // Anchored at the first day being priced rather than at today: the scheme that
    // answers for an absence is the one they were on when it happened, and eligibility is
    // judged at its start. Asking as at today would pay last spring's absence on this
    // year's terms.
    private async Task<Priced> PriceAsync(
        Guid employeeId,
        DateOnly anchor,
        DateOnly asOf,
        CancellationToken cancellationToken)
    {
        SicknessBasis basis = await entitlements.BasisAsync(employeeId, anchor, cancellationToken);

        DateOnly windowStart = basis.WindowStart;

        // Far enough back to find the start of a spell that began before the window. A
        // spell's waiting days are served at its own start, and a lookback that cut it in
        // half would serve them twice.
        DateOnly lookback = windowStart.AddYears(-1);

        List<SicknessRecord> records = await dbContext.SicknessRecords
            .AsNoTracking()
            .Where(record => record.EmployeeId == employeeId
                && record.StartDate <= asOf
                && (record.EndDate == null || record.EndDate >= lookback))
            .ToListAsync(cancellationToken);

        // Rejected and cancelled absences are not absences.
        records = [.. records.Where(record => SicknessLifecycle.Counts(record.ApprovalStatus))];

        decimal? weekly = await EarningsAsync(employeeId, anchor, cancellationToken);

        SickPayRun run = SickPay.Walk(new SickPayRequest
        {
            Scheme = basis.Scheme,
            Steps = basis.Steps,
            Employee = basis.Employee,
            Records = records,
            WindowStart = windowStart,
            WindowEnd = asOf,
            AsOf = asOf,
            WorkingDays = basis.WorkingDays,
            Holidays = await entitlements.PublicHolidaysAsync(lookback, asOf, cancellationToken),
            // Nothing on record prices every day at nothing; the walk does not need to
            // know the difference, and SalaryOnRecord carries it to whoever does.
            WeeklyEarnings = weekly ?? 0m,
            StatutoryRates = await RatesForWalkAsync(cancellationToken),
            Eligible = basis.Eligible,
            IneligibleBecause = basis.Reason,
        });

        return new Priced(basis, run, weekly);
    }

    private async Task<IReadOnlyList<StatutorySickPayRate>> RatesForWalkAsync(
        CancellationToken cancellationToken) =>
        _rates ??= await dbContext.StatutorySickPayRates
            .AsNoTracking()
            .ToListAsync(cancellationToken);

    // A week of their pay, from the salary in force on the day.
    //
    // Derived from the salary history rather than from a stored current figure, for the
    // same reason the compensation screen is: a raise signed off in April to start in July
    // must not price a May absence.
    // Null means nothing is on record to price from, which is not the same as a figure
    // of zero and used to be reported as one. A sick pay line reading "nothing paid"
    // looks like an answer; "we have no salary for this person" is a different fact and
    // the only one anybody can act on.
    private async Task<decimal?> EarningsAsync(
        Guid employeeId,
        DateOnly on,
        CancellationToken cancellationToken)
    {
        List<SalaryChange> changes = await dbContext.SalaryChanges
            .AsNoTracking()
            .Where(change => change.EmployeeId == employeeId)
            .ToListAsync(cancellationToken);

        if (Domain.Compensation.Compensation.ViewOf(changes, on).Current is SalaryChange current)
        {
            return SickPay.WeeklyFrom(
                current.NewAmount, current.Period == SalaryPeriod.Monthly);
        }

        // No change row, which an import that wrote only the opening figure leaves behind.
        // Read as a yearly amount, the agreed default for that column.
        decimal? starting = await dbContext.Employees
            .AsNoTracking()
            .Where(employee => employee.Id == employeeId)
            .Select(employee => employee.StartingSalary)
            .FirstOrDefaultAsync(cancellationToken);

        // Nothing on record prices every day at nothing, which is visible on the screen
        // rather than a figure quietly invented from a default. A starting salary that is
        // genuinely zero is on record and comes back as zero, which is the distinction
        // this null is here to keep.
        return starting is decimal salary
            ? SickPay.WeeklyFrom(salary, monthly: false)
            : null;
    }

    private async Task<IReadOnlyDictionary<Guid, Person>> PeopleAsync(
        IReadOnlyList<Guid> employeeIds,
        CancellationToken cancellationToken)
    {
        var rows = await dbContext.Employees
            .AsNoTracking()
            .Where(employee => employeeIds.Contains(employee.Id))
            .Select(employee => new
            {
                employee.Id,
                employee.FirstName,
                employee.LastName,
                employee.EmployeeNumber,
                employee.DepartmentId,
            })
            .ToListAsync(cancellationToken);

        Dictionary<Guid, string> departments = await dbContext.Departments
            .AsNoTracking()
            .ToDictionaryAsync(
                department => department.Id,
                department => department.Name,
                cancellationToken);

        return rows.ToDictionary(
            row => row.Id,
            row => new Person(
                $"{row.FirstName} {row.LastName}".Trim(),
                row.EmployeeNumber,
                row.DepartmentId,
                row.DepartmentId is Guid id && departments.TryGetValue(id, out string? name)
                    ? name
                    : null));
    }

    // From the country, because nothing records a company currency — the frontend derives
    // it the same way.
    private async Task<string> CurrencyAsync(CancellationToken cancellationToken)
    {
        if (currentTenant.TenantId is not Guid tenantId)
        {
            return countries.Get(CountryCode.Nigeria).CurrencyCode;
        }

        Tenant? tenant = await dbContext.Tenants
            .AsNoTracking()
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(row => row.Id == tenantId, cancellationToken);

        return countries.Get(tenant?.CountryCode ?? CountryCode.Nigeria).CurrencyCode;
    }

    private static SickPayPeriodDto Empty(DateOnly from, DateOnly to, string currency) => new()
    {
        From = from,
        To = to,
        Currency = currency,
        People = [],
        CompanyTotal = 0m,
        StatutoryTotal = 0m,
        DaysPaid = 0m,
        PeopleCount = 0,
    };

    private static SickPayDayDto Describe(SickPayDay day) => new()
    {
        Date = day.Date,
        Portion = day.Portion,
        StepLabel = day.StepLabel,
        PayPercent = day.PayPercent,
        CompanyAmount = day.CompanyAmount,
        StatutoryAmount = day.StatutoryAmount,
        Basis = day.Basis,
    };

    private static StatutorySickPayRateDto Describe(StatutorySickPayRate rate) => new()
    {
        Id = rate.Id,
        EffectiveFrom = rate.EffectiveFrom,
        WeeklyRate = rate.WeeklyRate,
        WaitingDays = rate.WaitingDays,
        LowerEarningsLimit = rate.LowerEarningsLimit,
        EarningsPercentCap = rate.EarningsPercentCap,
        LinkingDays = rate.LinkingDays,
        MaxWeeks = rate.MaxWeeks,
        Note = rate.Note,
        UpdatedAt = rate.UpdatedAt,
    };

    private static string? Blank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private Guid? CurrentUser() =>
        Guid.TryParse(requestContext.UserId, out Guid userId) ? userId : null;

    private sealed record Priced(SicknessBasis Basis, SickPayRun Run, decimal? WeeklyEarnings);

    private sealed record Person(
        string Name,
        string? Number,
        Guid? DepartmentId,
        string? Department);
}
