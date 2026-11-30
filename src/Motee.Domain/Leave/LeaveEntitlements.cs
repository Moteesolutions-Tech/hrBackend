namespace Motee.Domain.Leave;

// What an employee on a scheme is entitled to, per leave type, in a leave year — and
// how much of it is left.
//
//   entitlement = base × part-time ratio × joiner pro-rata
//               + length-of-service extra (annual leave only, capped)
//               + carried over from last year (capped, may have expired)
//   available   = entitlement × months elapsed / months in year (monthly accrual only)
//   remaining   = available − taken − booked
//
// This mirrors the client's engine (src/lib/leave/schemes.ts) step for step, down to
// the half-day rounding and the order the eligibility reasons are checked in. The two
// compute the same figure today and have to keep agreeing: a backend that is merely
// reasonable and differs by a day leaves nobody able to say which number is the
// entitlement.
//
// Pure arithmetic over facts passed in. No tenant, no database, no clock — a leave
// year is a question about a date, not about now.
public sealed record LeaveSchemeEmployee
{
    public required DateOnly StartDate { get; init; }

    // Null where the employee has no employment type recorded, which an allowlisting
    // scheme treats as not covered.
    public Guid? EmploymentTypeId { get; init; }

    public decimal DaysPerWeek { get; init; } = 5;

    public decimal WeeklyHours { get; init; } = 37.5m;
}

// One request already counted. Approved days are spent, anything else awaiting a
// decision is booked — a pending request holds the days or two people book the same
// week and one of them is refused after the flights.
public sealed record LeaveTaken
{
    public required Guid LeaveTypeId { get; init; }

    public required DateOnly StartDate { get; init; }

    public required decimal TotalDays { get; init; }

    public required bool Approved { get; init; }
}

public sealed record LeaveEntitlementQuery
{
    public required LeaveScheme Scheme { get; init; }

    public required LeaveSchemeEmployee Employee { get; init; }

    public IReadOnlyList<LeaveTaken> Taken { get; init; } = [];

    public required DateOnly AsOf { get; init; }

    // Which type the service increments apply to: annual leave, by the seeded code.
    // Applied to every type, a long server's maternity entitlement would grow with
    // their time at the company, which is not a thing any scheme says.
    public Guid? ServiceIncrementLeaveTypeId { get; init; }

    // Unused days at the end of last leave year, per type. Null on the first read of a
    // new employee, and when the caller does not want last year computed.
    public IReadOnlyDictionary<Guid, decimal>? LastYearRemaining { get; init; }
}

public sealed record LeaveEntitlementLine
{
    public required Guid LeaveTypeId { get; init; }

    // The full-year allowance after the part-time ratio, before service and joiner
    // adjustments. Shown because "28 days, pro-rated to 17" is an explanation and "17"
    // alone is a number somebody queries.
    public required decimal Base { get; init; }

    public required decimal ServiceExtra { get; init; }

    public required decimal CarriedOver { get; init; }

    // This year's allowance, joiner pro-rata applied, plus the carry-over.
    public required decimal Entitlement { get; init; }

    // What has built up so far. Equal to the entitlement where the scheme grants it
    // upfront. Separate from Entitlement because conflating them either blocks a
    // booking somebody is entitled to make or allows one they have not earned.
    public required decimal Available { get; init; }

    public required decimal Taken { get; init; }

    public required decimal Booked { get; init; }

    public required decimal Remaining { get; init; }

    public required bool Paid { get; init; }
}

public sealed record LeaveEntitlementResult
{
    public required bool Eligible { get; init; }

    // Why not, in words somebody reads on the screen. A balance of zero with no reason
    // is a screen that leaves people guessing whether it is a waiting period, the
    // wrong scheme, or a fault.
    public string? Reason { get; init; }

    public required DateOnly YearStart { get; init; }

    public required DateOnly YearEnd { get; init; }

    public required IReadOnlyList<LeaveEntitlementLine> Lines { get; init; }
}

public static class LeaveEntitlements
{
    public static LeaveEntitlementResult Calculate(LeaveEntitlementQuery query)
    {
        LeaveScheme scheme = query.Scheme;
        LeaveSchemeEmployee employee = query.Employee;

        (DateOnly start, DateOnly end) = LeaveYearOn(query.AsOf, scheme.LeaveYearStartMonth);

        string? reason = IneligibleBecause(scheme, employee, query.AsOf);
        bool eligible = reason is null;

        decimal ratio = PartTimeRatio(scheme, employee);

        int monthsInYear = MonthsInYear(employee, start);
        int elapsed = MonthsElapsed(employee, start, query.AsOf);

        List<LeaveEntitlementLine> lines = [];

        foreach (LeaveSchemeEntitlement rule in scheme.Entitlements)
        {
            decimal fullYear = LeaveSchemes.DaysOf(scheme, rule) * ratio;

            decimal extra = rule.LeaveTypeId == query.ServiceIncrementLeaveTypeId
                ? ServiceExtraDaysOn(scheme, employee.StartDate, query.AsOf) * ratio
                : 0m;

            decimal yearShare = rule.ProRataJoiners ? monthsInYear / 12m : 1m;
            decimal allowance = (fullYear + extra) * yearShare;

            decimal carried = CarriedInto(rule, start, query.AsOf, query.LastYearRemaining);

            decimal entitlement = HalfDay(allowance + carried);

            decimal available = rule.Accrual == AccrualMethod.Monthly
                ? HalfDay((allowance * elapsed / Math.Max(1, monthsInYear)) + carried)
                : entitlement;

            decimal taken = 0m;
            decimal booked = 0m;

            foreach (LeaveTaken request in query.Taken)
            {
                // The year is decided by where the leave starts. A request spanning the
                // year end belongs to the year it was booked against, which is the one
                // whose allowance it was checked against when approved.
                if (request.LeaveTypeId != rule.LeaveTypeId
                    || request.StartDate < start
                    || request.StartDate > end)
                {
                    continue;
                }

                if (request.Approved)
                {
                    taken += request.TotalDays;
                }
                else
                {
                    booked += request.TotalDays;
                }
            }

            lines.Add(new LeaveEntitlementLine
            {
                LeaveTypeId = rule.LeaveTypeId,
                Base = HalfDay(fullYear),
                ServiceExtra = HalfDay(extra),
                CarriedOver = carried,
                Entitlement = eligible ? entitlement : 0m,
                Available = eligible ? available : 0m,
                Taken = taken,
                Booked = booked,

                // Days already taken by somebody not eligible are still owed back.
                // Showing zero would hide an overdraw payroll has to settle on exit.
                Remaining = eligible ? HalfDay(available - taken - booked) : -(taken + booked),
                Paid = rule.Paid,
            });
        }

        return new LeaveEntitlementResult
        {
            Eligible = eligible,
            Reason = reason,
            YearStart = start,
            YearEnd = end,
            Lines = lines,
        };
    }

    // The leave year containing a day, for a scheme starting in a given month.
    //
    // February 2026 on an April year falls in the year that began in April 2025.
    // Getting this backwards charges a booking against an allowance it was never meant
    // to touch.
    public static (DateOnly Start, DateOnly End) LeaveYearOn(DateOnly asOf, int startMonth)
    {
        int month = Math.Clamp(startMonth, 1, 12);
        int year = asOf.Month >= month ? asOf.Year : asOf.Year - 1;

        DateOnly start = new(year, month, 1);

        return (start, start.AddYears(1).AddDays(-1));
    }

    // This year's allowance for one entitlement, before any carry-over and before
    // rounding: the part-time ratio, the service extra and the joiner pro-rata applied.
    //
    // Separate from Calculate so the balance engine can take the allowance alone. That
    // engine already has the taken and booked sums grouped in the database, against the
    // company's own leave year rather than the scheme's — two windows would either
    // double-count or measure different twelve months. Raw rather than rounded, because
    // a monthly accrual divides this before it is rounded once.
    public static decimal Allowance(
        LeaveScheme scheme,
        LeaveSchemeEntitlement rule,
        LeaveSchemeEmployee employee,
        DateOnly yearStart,
        DateOnly asOf,
        bool withServiceIncrements)
    {
        decimal ratio = PartTimeRatio(scheme, employee);
        decimal fullYear = LeaveSchemes.DaysOf(scheme, rule) * ratio;

        decimal extra = withServiceIncrements
            ? ServiceExtraDaysOn(scheme, employee.StartDate, asOf) * ratio
            : 0m;

        decimal yearShare = rule.ProRataJoiners
            ? MonthsInYear(employee, yearStart) / 12m
            : 1m;

        return (fullYear + extra) * yearShare;
    }

    // How much of an allowance has built up by a day under monthly accrual. Against the
    // months the employee was there for rather than twelve, so somebody who joined in
    // October has not accrued a tenth of a year's leave with none of it bookable.
    public static decimal AccruedFrom(
        decimal allowance,
        LeaveSchemeEmployee employee,
        DateOnly yearStart,
        DateOnly asOf)
    {
        int monthsInYear = MonthsInYear(employee, yearStart);
        int elapsed = MonthsElapsed(employee, yearStart, asOf);

        return HalfDay(allowance * elapsed / Math.Max(1, monthsInYear));
    }

    // The months of the leave year this employee is there for: twelve, or what is left
    // from their start date.
    public static int MonthsInYear(LeaveSchemeEmployee employee, DateOnly yearStart) =>
        employee.StartDate > yearStart
            ? Math.Max(0, 12 - CalendarMonthsBetween(yearStart, employee.StartDate))
            : 12;

    public static int MonthsElapsed(
        LeaveSchemeEmployee employee,
        DateOnly yearStart,
        DateOnly asOf)
    {
        DateOnly from = employee.StartDate > yearStart ? employee.StartDate : yearStart;

        return Math.Min(12, CalendarMonthsBetween(from, asOf) + 1);
    }

    // Capped at one: somebody contracted for more than the full-time week does not earn
    // extra leave by it.
    public static decimal PartTimeRatio(LeaveScheme scheme, LeaveSchemeEmployee employee) =>
        scheme.PartTimeFormula switch
        {
            LeavePartTimeFormula.DaysRatio when scheme.FullTimeDaysPerWeek > 0 =>
                Math.Min(1m, employee.DaysPerWeek / scheme.FullTimeDaysPerWeek),
            LeavePartTimeFormula.HoursRatio when scheme.FullTimeWeeklyHours > 0 =>
                Math.Min(1m, employee.WeeklyHours / scheme.FullTimeWeeklyHours),
            _ => 1m,
        };

    // Service extras for somebody who started on a date, read on a day. Whole years
    // only, calendar-correct — 364 days is not a year however close it looks.
    public static decimal ServiceExtraDaysOn(LeaveScheme scheme, DateOnly startDate, DateOnly on)
        => LeaveSchemes.ServiceExtraDays(scheme, CompletedYearsBetween(startDate, on));

    // Null when the scheme applies. The order matters: a waiting period is the answer
    // somebody gets in their first weeks, and the employment type is the answer that
    // means they are on the wrong scheme entirely.
    public static string? IneligibleBecause(
        LeaveScheme scheme,
        LeaveSchemeEmployee employee,
        DateOnly asOf)
    {
        int served = asOf.DayNumber - employee.StartDate.DayNumber;

        if (served < scheme.MinServiceDays)
        {
            return $"Eligible after {scheme.MinServiceDays} days' service.";
        }

        // Empty means everybody, which is the ordinary case. An allowlist here is for a
        // scheme that exists only for contractors or only for permanent staff. Read as
        // "nobody", every employee on every seeded scheme would be entitled to nothing.
        if (scheme.EmploymentTypeIds.Count > 0
            && (employee.EmploymentTypeId is not Guid type
                || !scheme.EmploymentTypeIds.Contains(type)))
        {
            return "Employment type not covered by this scheme.";
        }

        return null;
    }

    private static decimal CarriedInto(
        LeaveSchemeEntitlement rule,
        DateOnly yearStart,
        DateOnly asOf,
        IReadOnlyDictionary<Guid, decimal>? lastYearRemaining)
    {
        if (rule.CarryOverMax <= 0 || lastYearRemaining is null)
        {
            return 0m;
        }

        // Zero expiry months means they do not expire. Anything else is a date the
        // carried days stop being spendable, and the day itself is past the deadline.
        if (rule.CarryOverExpiryMonths > 0
            && asOf >= yearStart.AddMonths(rule.CarryOverExpiryMonths))
        {
            return 0m;
        }

        decimal unused = lastYearRemaining.GetValueOrDefault(rule.LeaveTypeId);

        // A negative balance from last year is not a carry-over debt. Somebody who
        // overdrew starts the year at zero rather than below it — the overdraw is
        // settled where it happened, not silently rolled forward.
        return Math.Min(rule.CarryOverMax, Math.Max(0m, unused));
    }

    // Whole months between two days, by the calendar rather than by elapsed time: the
    // 31st of January to the 1st of February is one month here, because a monthly
    // accrual credits on the month turning over and not after thirty days.
    private static int CalendarMonthsBetween(DateOnly from, DateOnly to) =>
        ((to.Year - from.Year) * 12) + (to.Month - from.Month);

    private static int CompletedYearsBetween(DateOnly from, DateOnly to)
    {
        int years = to.Year - from.Year;

        return from.AddYears(years) > to ? years - 1 : years;
    }

    // Half a day is the smallest unit anybody books, so an allowance of 16.8 days is
    // not a number somebody can spend. Rounded half up, matching the client — .NET
    // rounds midpoints to even by default, which would turn 16.5 into 16 and 17.5 into
    // 18 and disagree with the browser on exactly the values a part-time pro-rata
    // produces.
    public static decimal HalfDay(decimal value) =>
        Math.Round(value * 2m, MidpointRounding.ToPositiveInfinity) / 2m;
}
