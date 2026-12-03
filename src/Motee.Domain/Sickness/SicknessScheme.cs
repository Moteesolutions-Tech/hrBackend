using Motee.Domain.Common;

namespace Motee.Domain.Sickness;

// Occupational sick pay: how much paid sickness a group of employees gets, at what
// rate, and over what window.
//
// The distinction from a leave scheme is worth stating, because the two look alike and
// are not. A leave scheme grants a number of days per leave year, and what is left is
// the question. A sick pay scheme grants *steps* consumed in order — "22 days at full
// pay, then 22 at half" — measured over a window that may be a rolling twelve months,
// a leave year, each separate spell, or a service year. Nobody plans sickness, so
// there is no booking and no carry-over; the question is which step today's absence
// falls in.
//
// Deliberately separate from leave. Sickness was moved out of leave management
// precisely because it behaves differently, and a shared scheme would force one of the
// two to pretend.
public enum EntitlementPeriod
{
    // Any twelve months (or RollingMonths) looking back from the day in question. The
    // common UK arrangement, and the one that stops somebody resetting their
    // entitlement by waiting for January.
    Rolling,

    // The company's leave year, so everybody's sick pay resets on the same day.
    LeaveYear,

    // Each spell of sickness gets the full entitlement afresh. Generous, and used
    // where the scheme is about covering an event rather than rationing a year.
    PerSpell,

    // Bands by length of service, renewed on each anniversary of joining.
    LengthOfService,
}

public enum EntitlementUnit
{
    // Days the employee was contracted to work. The usual one: a part-timer's "ten
    // days" should mean ten of their days.
    ContractedDays,

    // Days on the calendar, worked or not.
    CalendarDays,

    Hours,

    // Converted at the employee's own week, not the scheme's — a step of "four weeks"
    // is four of their weeks.
    Weeks,
}

// Pro-rating for part-time staff. Its own enum rather than leave's, although the three
// options are the same today: these are two schemes a tenant configures separately,
// and sharing the type would mean a change made for one silently reaching the other.
public enum SicknessPartTimeFormula
{
    DaysRatio,
    HoursRatio,
    NoProration,
}

public enum PublicHolidayDuringSickness
{
    // The holiday wins: a bank holiday inside a spell is not a sick day and does not
    // consume entitlement.
    HolidayPrecedence,

    // Counted as any other day.
    Ignore,
}

public enum SicknessSchemeStatus
{
    Draft,
    Active,
    Archived,
}

public enum ReturnToWorkTrigger
{
    Always,

    // Only once a spell passes AfterDays.
    AfterDays,

    Never,
}

// One pay step, consumed in order. After the last one sickness is unpaid, SSP aside.
//
// A step of 0% is not the same as no step: an "SSP only" step still consumes
// entitlement and still appears on the screen as the stage somebody has reached.
public sealed record SicknessSchemeStep
{
    public required string Label { get; init; }

    public required decimal Amount { get; init; }

    // Percentage of normal pay. 100 full, 50 half, 0 statutory only.
    public required decimal PayPercent { get; init; }
}

// Longer service, bigger steps. Used only when the period is LengthOfService.
public sealed record SicknessServiceBand
{
    public required int MinServiceMonths { get; init; }

    public required IReadOnlyList<SicknessSchemeStep> Steps { get; init; }
}

public class SicknessScheme : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public required string Name { get; set; }

    public string? Description { get; set; }

    // The tenant's own label, for a scheme named in a contract.
    public string? Reference { get; set; }

    public SicknessSchemeStatus Status { get; set; } = SicknessSchemeStatus.Draft;

    // A scheme seeded with the tenant, kept so an enrolled employee never points at
    // nothing.
    public bool IsSystem { get; set; }

    // ── entitlement ─────────────────────────────────────────────────────────

    public EntitlementPeriod Period { get; set; } = EntitlementPeriod.Rolling;

    // Only meaningful for a rolling period.
    public int RollingMonths { get; set; } = 12;

    public EntitlementUnit Unit { get; set; } = EntitlementUnit.ContractedDays;

    public List<SicknessSchemeStep> Steps { get; set; } = [];

    public List<SicknessServiceBand> ServiceBands { get; set; } = [];

    // ── the working week ────────────────────────────────────────────────────

    public PublicHolidayDuringSickness PublicHolidays { get; set; } =
        PublicHolidayDuringSickness.HolidayPrecedence;

    public decimal FullTimeDaysPerWeek { get; set; } = 5;

    public decimal FullTimeWeeklyHours { get; set; } = 40;

    public SicknessPartTimeFormula PartTimeFormula { get; set; } =
        SicknessPartTimeFormula.DaysRatio;

    // ── eligibility ─────────────────────────────────────────────────────────

    public int MinServiceDays { get; set; }

    // Empty means every employment type, which is the ordinary case.
    public List<Guid> EmploymentTypeIds { get; set; } = [];

    public bool ExcludeProbation { get; set; }

    // ── spells ──────────────────────────────────────────────────────────────

    // Unpaid days at the start of each spell before company sick pay begins. Separate
    // from SSP's own waiting days, which are set by law rather than by the company.
    public int WaitingDays { get; set; }

    // Spells this many calendar days apart or less are one period of incapacity, so
    // somebody cannot restart their entitlement by coming in for a day. 56 is the UK
    // statutory figure.
    public int LinkingDays { get; set; } = 56;

    // Whether statutory sick pay tops up where company pay runs out or falls below it.
    // Off for a Nigerian scheme, where there is no SSP to apply.
    public bool ApplyStatutory { get; set; } = true;

    // ── process ─────────────────────────────────────────────────────────────

    // Days somebody may self-certify before a fit note is asked for.
    public int SelfCertDays { get; set; } = 7;

    public ReturnToWorkTrigger ReturnToWork { get; set; } = ReturnToWorkTrigger.Always;

    public int ReturnToWorkAfterDays { get; set; }

    // Zero means never refer automatically.
    public int OccupationalHealthAfterDays { get; set; }

    public string? PayrollCode { get; set; }

    public bool ExportToPayroll { get; set; } = true;

    public List<string> NotifyOnSick { get; set; } = [];

    public List<string> NotifyOnReturn { get; set; } = [];

    public Guid? LastModifiedByUserId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

// Who is on which sick pay scheme, and from when.
//
// Dated for the same reason leave enrolments are: moving somebody mid-year is a fact
// with a date attached, and last year's sick pay has to stay answerable on the scheme
// they were actually on.
public class SicknessSchemeEnrolment : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid EmployeeId { get; set; }

    public Guid SchemeId { get; set; }

    public DateOnly EffectiveFrom { get; set; }

    public DateOnly? EffectiveTo { get; set; }

    public Guid? EnrolledByUserId { get; set; }

    public DateTimeOffset EnrolledAt { get; set; }
}

// What the employee is actually entitled to under their scheme, and over which window.
public static class SicknessSchemes
{
    // The steps that apply to one employee on one day: the service band first, then
    // the part-time ratio.
    //
    // The band is the highest one their service has reached, not the sum of the bands
    // passed — the same trap as leave's service increments, and the same silent
    // inflation if read cumulatively.
    public static IReadOnlyList<SicknessSchemeStep> StepsFor(
        SicknessScheme scheme,
        SicknessSchemeEmployee employee,
        DateOnly on)
    {
        IReadOnlyList<SicknessSchemeStep> steps = scheme.Steps;

        if (scheme.Period == EntitlementPeriod.LengthOfService)
        {
            int months = CompletedMonthsBetween(employee.StartDate, on);

            SicknessServiceBand? band = scheme.ServiceBands
                .Where(candidate => months >= candidate.MinServiceMonths)
                .OrderByDescending(candidate => candidate.MinServiceMonths)
                .FirstOrDefault();

            if (band is not null)
            {
                steps = band.Steps;
            }
        }

        decimal ratio = PartTimeRatio(scheme, employee);

        return ratio == 1m
            ? steps
            : [.. steps.Select(step => step with { Amount = HalfDay(step.Amount * ratio) })];
    }

    // Only ever a reduction. Somebody contracted for more than the full-time week does
    // not earn extra sick pay by it, so the ratio is capped at one — and it is applied
    // only where they actually work less, which is how the client spells it.
    public static decimal PartTimeRatio(SicknessScheme scheme, SicknessSchemeEmployee employee) =>
        scheme.PartTimeFormula switch
        {
            SicknessPartTimeFormula.DaysRatio
                when scheme.FullTimeDaysPerWeek > 0
                    && employee.DaysPerWeek < scheme.FullTimeDaysPerWeek =>
                employee.DaysPerWeek / scheme.FullTimeDaysPerWeek,

            SicknessPartTimeFormula.HoursRatio
                when scheme.FullTimeWeeklyHours > 0
                    && employee.WeeklyHours < scheme.FullTimeWeeklyHours =>
                employee.WeeklyHours / scheme.FullTimeWeeklyHours,

            _ => 1m,
        };

    // Null when the scheme applies. The order matters: a waiting period is the answer
    // somebody gets in their first weeks, probation is the answer while they are on it,
    // and the employment type is the answer that means they are on the wrong scheme.
    public static string? IneligibleBecause(
        SicknessScheme scheme,
        SicknessSchemeEmployee employee,
        DateOnly on)
    {
        int served = on.DayNumber - employee.StartDate.DayNumber;

        if (served < scheme.MinServiceDays)
        {
            return $"Needs {scheme.MinServiceDays} days' service "
                + $"(has {Math.Max(0, served)}).";
        }

        if (scheme.EmploymentTypeIds.Count > 0
            && (employee.EmploymentTypeId is not Guid type
                || !scheme.EmploymentTypeIds.Contains(type)))
        {
            return "Employment type not covered by this scheme.";
        }

        if (scheme.ExcludeProbation && employee.OnProbation)
        {
            return "On probation.";
        }

        return null;
    }

    // The first day of the window the entitlement is measured over.
    //
    // PerSpell has no window — each spell starts afresh — so this answers the day
    // itself, and the caller counts only what that spell has used.
    public static DateOnly PeriodStart(
        SicknessScheme scheme,
        SicknessSchemeEmployee employee,
        DateOnly on,
        int leaveYearStartMonth = 1) => scheme.Period switch
        {
            EntitlementPeriod.PerSpell => on,

            EntitlementPeriod.LeaveYear => LeaveYearStart(on, leaveYearStartMonth),

            // Renewed on each anniversary of joining, so service-based entitlement
            // grows and resets together.
            EntitlementPeriod.LengthOfService => AnniversaryOnOrBefore(employee.StartDate, on),

            // Looking back from the day in question. A fixed window would let somebody
            // reset their entitlement by waiting for the calendar to turn.
            _ => on.AddMonths(-Math.Max(1, scheme.RollingMonths)),
        };

    // A step's amount expressed in the employee's own working days, which is what a
    // spell is counted in.
    public static decimal ToDays(
        SicknessScheme scheme,
        SicknessSchemeStep step,
        SicknessSchemeEmployee employee) => scheme.Unit switch
        {
            // Four weeks is four of *their* weeks, not four of the scheme's.
            EntitlementUnit.Weeks => step.Amount * employee.DaysPerWeek,

            // Hours divided by the length of one of their days.
            EntitlementUnit.Hours when employee.DaysPerWeek > 0 && employee.WeeklyHours > 0 =>
                step.Amount / (employee.WeeklyHours / employee.DaysPerWeek),

            _ => step.Amount,
        };

    // Which step a day falls in, given how much of the entitlement has already been
    // used, or null once every step is exhausted — which is unpaid, SSP aside.
    //
    // Consumed in order and by total rather than per step, because that is what "22
    // days at full pay then 22 at half" means: the twenty-third day is a half-pay day.
    public static SicknessSchemeStep? StepAfter(
        SicknessScheme scheme,
        IReadOnlyList<SicknessSchemeStep> steps,
        SicknessSchemeEmployee employee,
        decimal used)
    {
        decimal cursor = 0m;

        foreach (SicknessSchemeStep step in steps)
        {
            cursor += ToDays(scheme, step, employee);

            if (used < cursor)
            {
                return step;
            }
        }

        return null;
    }

    public static SicknessSchemeEnrolment? CoveringOn(
        IEnumerable<SicknessSchemeEnrolment> enrolments,
        DateOnly on) =>
        enrolments
            .Where(enrolment =>
                enrolment.EffectiveFrom <= on
                && (enrolment.EffectiveTo is null || enrolment.EffectiveTo >= on))

            // Newest first, so a correction recorded later wins over the row it
            // replaced where two overlap.
            .OrderByDescending(enrolment => enrolment.EffectiveFrom)
            .FirstOrDefault();

    // Two spells this close together are one period of incapacity, so coming in for a
    // day does not restart the entitlement.
    public static bool LinksTo(
        SicknessScheme scheme,
        DateOnly previousSpellEnd,
        DateOnly nextSpellStart) =>
        nextSpellStart.DayNumber - previousSpellEnd.DayNumber <= scheme.LinkingDays;

    // How much of the entitlement a set of absences has consumed, step by step.
    //
    // Walked day by day in date order rather than summed, because what a day consumes
    // depends on everything before it: which step it falls in, whether the spell's
    // waiting days are spent, and whether any entitlement is left at all. Two rules here
    // are easy to miss and both inflate the figure if forgotten:
    //
    //   · A waiting day consumes nothing. It is unpaid, so counting it would charge
    //     somebody for a day the scheme deliberately did not give them.
    //   · A day past the last step consumes nothing either. It is unpaid for want of
    //     entitlement, and adding it would push "used" above what was ever granted.
    //
    // Records are expected already filtered to one employee and to the statuses that
    // count — a rejected absence is not an absence.
    public static SicknessUsage Consume(
        SicknessScheme scheme,
        IReadOnlyList<SicknessSchemeStep> steps,
        SicknessSchemeEmployee employee,
        IEnumerable<SicknessRecord> records,
        DateOnly windowStart,
        DateOnly windowEnd,
        DateOnly asOf,
        IReadOnlySet<DayOfWeek> workingDays,
        IReadOnlySet<DateOnly> holidays)
    {
        decimal[] perStep = new decimal[steps.Count];
        decimal used = 0m;

        foreach (SicknessRecord record in records.OrderBy(record => record.StartDate))
        {
            (DateOnly start, DateOnly end) = Absences.Span(record, asOf);

            // Waiting days are per spell, not per window: each new absence starts the
            // unpaid stretch again, which is what makes them a deterrent to short
            // repeated absences rather than a one-off.
            int waitingLeft = scheme.WaitingDays;

            for (DateOnly day = start; day <= end; day = day.AddDays(1))
            {
                // The working week first, then the scheme's own holiday rule — in that
                // order, and not through Absences.IsWorked, which drops every holiday
                // unconditionally. Asking it would make PublicHolidayDuringSickness.Ignore
                // unreachable, so a tenant who said "count bank holidays inside a sick
                // spell" would be quietly overruled. (The client's engine does exactly
                // that: its isWorkingDay removes holidays before the setting is read.)
                if (!workingDays.Contains(day.DayOfWeek))
                {
                    continue;
                }

                // A bank holiday inside a spell is not a sick day where the holiday
                // takes precedence, so it consumes nothing.
                if (scheme.PublicHolidays == PublicHolidayDuringSickness.HolidayPrecedence
                    && holidays.Contains(day))
                {
                    continue;
                }

                decimal portion = Absences.Weight(record, day, start, end, halfDaysAsHalf: true);

                if (waitingLeft > 0)
                {
                    waitingLeft--;
                    continue;
                }

                // Outside the window the day still spends the spell's waiting days —
                // they were served — but it does not count against this window's
                // entitlement.
                if (day < windowStart || day > windowEnd)
                {
                    continue;
                }

                int index = IndexOfStepAfter(scheme, steps, employee, used);

                if (index < 0)
                {
                    continue;
                }

                perStep[index] += portion;
                used += portion;
            }
        }

        return new SicknessUsage { Used = used, PerStep = perStep };
    }

    private static int IndexOfStepAfter(
        SicknessScheme scheme,
        IReadOnlyList<SicknessSchemeStep> steps,
        SicknessSchemeEmployee employee,
        decimal used)
    {
        decimal cursor = 0m;

        for (int index = 0; index < steps.Count; index++)
        {
            cursor += ToDays(scheme, steps[index], employee);

            if (used < cursor)
            {
                return index;
            }
        }

        return -1;
    }

    private static DateOnly LeaveYearStart(DateOnly on, int startMonth)
    {
        int month = Math.Clamp(startMonth, 1, 12);

        return new DateOnly(on.Month >= month ? on.Year : on.Year - 1, month, 1);
    }

    private static DateOnly AnniversaryOnOrBefore(DateOnly startDate, DateOnly on)
    {
        DateOnly thisYear = startDate.AddYears(on.Year - startDate.Year);

        return thisYear > on ? thisYear.AddYears(-1) : thisYear;
    }

    private static int CompletedMonthsBetween(DateOnly from, DateOnly to)
    {
        int months = ((to.Year - from.Year) * 12) + (to.Month - from.Month);

        return to.Day < from.Day ? months - 1 : months;
    }

    // Half a day is the smallest unit anybody records, so a pro-rated step of 6.3 days
    // is not a number somebody can be paid against. Rounded half up, matching the
    // client — .NET rounds midpoints to even by default, which would disagree with the
    // browser on exactly the values a part-time ratio produces.
    private static decimal HalfDay(decimal value) =>
        Math.Round(value * 2m, MidpointRounding.ToPositiveInfinity) / 2m;
}

// What a set of absences has spent: the total, and how it fell across the steps.
//
// PerStep runs parallel to the steps it was computed from, so a caller zips the two
// rather than matching on a label — two steps may share one, and "Sick at half pay"
// appearing twice is a configuration a tenant is allowed to make.
public sealed record SicknessUsage
{
    public required decimal Used { get; init; }

    public required IReadOnlyList<decimal> PerStep { get; init; }
}

// The employee facts the sick pay rules read. Passed in rather than loaded, so the
// rules stay pure arithmetic over declared facts.
public sealed record SicknessSchemeEmployee
{
    public required DateOnly StartDate { get; init; }

    public Guid? EmploymentTypeId { get; init; }

    public decimal DaysPerWeek { get; init; } = 5;

    public decimal WeeklyHours { get; init; } = 40;

    public bool OnProbation { get; init; }
}
