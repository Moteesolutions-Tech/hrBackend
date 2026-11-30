using Motee.Domain.Common;

namespace Motee.Domain.Leave;

// How much leave a group of employees gets, and the rules around taking it.
//
// The distinction from LeavePolicy matters and is easy to get backwards. A policy
// describes one leave type — whether it needs a fit note, what may be attached, how
// much notice. A scheme says how much of each type a *group* of people gets, and
// different groups get different amounts: that is the entire reason schemes exist, and
// it is why the allowance lives here rather than on the policy.
//
// The policy keeps its DaysPerYear as the fallback for anybody not enrolled on a
// scheme, so a tenant that has never made one is unaffected. Balances read the
// enrolment first and the policy second.
public enum LeaveUnit
{
    Days,

    // Entitlement expressed in weeks, converted using FullTimeDaysPerWeek. Common in
    // UK contracts, where "5.6 weeks" is the statutory minimum rather than 28 days.
    Weeks,
}

public enum AccrualMethod
{
    // The whole allowance on the first day of the leave year.
    Upfront,

    // Earned through the year, which is what makes a mid-year leaver's final
    // entitlement answerable.
    Monthly,
}

public enum LeavePartTimeFormula
{
    // Full-time entitlement × (days worked / full-time days).
    DaysRatio,

    // Full-time entitlement × (weekly hours / full-time hours). The fairer one where
    // somebody works five short days rather than three long ones.
    HoursRatio,

    NoProration,
}

public enum PublicHolidayTreatment
{
    // Given on top of the allowance.
    InAddition,

    // Counted within it, so booking the day between Christmas and New Year spends an
    // allowance day.
    Included,
}

public enum LeaveSchemeStatus
{
    Draft,
    Active,
    Archived,
}

// One leave type's allowance inside a scheme.
//
// A value owned by the scheme rather than a row of its own: it is never read apart
// from the scheme that holds it, and it has no identity outside it.
public sealed record LeaveSchemeEntitlement
{
    public required Guid LeaveTypeId { get; init; }

    public required decimal Amount { get; init; }

    public LeaveUnit Unit { get; init; } = LeaveUnit.Days;

    public AccrualMethod Accrual { get; init; } = AccrualMethod.Upfront;

    // Pro-rate for somebody joining or leaving part-way through the leave year.
    public bool ProRataJoiners { get; init; } = true;

    // Most days that carry into the next leave year. Zero means none, which is
    // different from "unlimited" — there is deliberately no way to express unlimited,
    // because an uncapped carry-over is how an employer accrues a liability nobody
    // chose.
    public decimal CarryOverMax { get; init; }

    // Months into the new year before carried days expire. Zero means they do not.
    public int CarryOverExpiryMonths { get; init; }

    public bool Paid { get; init; } = true;
}

// Extra annual leave for length of service: +1 day after 2 years, and so on.
public sealed record LeaveServiceIncrement
{
    public required int AfterYears { get; init; }

    public required decimal ExtraDays { get; init; }
}

public class LeaveScheme : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public required string Name { get; set; }

    public string? Description { get; set; }

    // The tenant's own label, for a scheme referred to in a contract.
    public string? Reference { get; set; }

    public LeaveSchemeStatus Status { get; set; } = LeaveSchemeStatus.Draft;

    // Whether the tenant may delete it. A scheme seeded with the tenant is kept so
    // that an employee enrolled on it never points at nothing.
    public bool IsSystem { get; set; }

    // 1 to 12. Not necessarily January: a company whose leave year starts in April
    // computes every accrual and carry-over against that month.
    public int LeaveYearStartMonth { get; set; } = 1;

    // Owned collections, stored as jsonb. They are read only with the scheme and have
    // no identity outside it, so child tables would buy nothing but joins.
    //
    // The known cost, which bites elsewhere in this codebase: jsonb behind a value
    // converter cannot be filtered in SQL. That is fine here — resolving an
    // entitlement means loading one scheme and picking a leave type out of it, never
    // querying across every scheme's entitlements.
    public List<LeaveSchemeEntitlement> Entitlements { get; set; } = [];

    // Annual leave only. Applying service increments to compassionate leave would be
    // nobody's intention.
    public List<LeaveServiceIncrement> ServiceIncrements { get; set; } = [];

    // A ceiling on the service extras, so a thirty-year employee does not accrue an
    // allowance the company never meant to offer.
    public decimal MaxServiceExtraDays { get; set; }

    public PublicHolidayTreatment PublicHolidays { get; set; } = PublicHolidayTreatment.InAddition;

    // The basis part-time entitlement is pro-rated against. Both are needed: the days
    // formula uses one and the hours formula the other.
    public decimal FullTimeDaysPerWeek { get; set; } = 5;

    public decimal FullTimeWeeklyHours { get; set; } = 40;

    public LeavePartTimeFormula PartTimeFormula { get; set; } = LeavePartTimeFormula.DaysRatio;

    // ── booking ─────────────────────────────────────────────────────────────

    public int MinNoticeDays { get; set; }

    public int MaxConsecutiveDays { get; set; }

    public bool AllowHalfDays { get; set; } = true;

    // Booking into next year's allowance. Off by default: a negative balance is a
    // decision an employer makes rather than a default anybody should inherit.
    public bool AllowNegativeBalance { get; set; }

    // ── eligibility ─────────────────────────────────────────────────────────

    // A waiting period before any of this applies.
    public int MinServiceDays { get; set; }

    // Which employment types the scheme is offered to. Empty means all of them, which
    // is the ordinary case — an allowlist here is for a scheme that exists only for
    // contractors or only for permanent staff.
    public List<Guid> EmploymentTypeIds { get; set; } = [];

    // Who to tell, by role rather than by person: "the line manager" survives the
    // manager changing, where a named list does not.
    public List<string> NotifyOnRequest { get; set; } = [];

    public List<string> NotifyOnApproval { get; set; } = [];

    public Guid? LastModifiedByUserId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

// Who is on which scheme, and from when.
//
// Dated rather than a column on the employee, because moving somebody between schemes
// mid-year is a fact with a date attached: last year's balance has to stay computable
// on the scheme they were actually on. An overwrite would quietly restate history.
public class LeaveSchemeEnrolment : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid EmployeeId { get; set; }

    public Guid SchemeId { get; set; }

    public DateOnly EffectiveFrom { get; set; }

    // Open-ended until they move to another scheme or leave.
    public DateOnly? EffectiveTo { get; set; }

    public Guid? EnrolledByUserId { get; set; }

    public DateTimeOffset EnrolledAt { get; set; }
}

public static class LeaveSchemes
{
    // The entitlement for one leave type, or null when the scheme says nothing about
    // it — which is not zero. A scheme that does not mention study leave is a scheme
    // with no opinion on it, and the policy default should answer instead.
    public static LeaveSchemeEntitlement? EntitlementFor(LeaveScheme scheme, Guid leaveTypeId) =>
        scheme.Entitlements.FirstOrDefault(rule => rule.LeaveTypeId == leaveTypeId);

    // The allowance in days, whatever unit it was written in.
    public static decimal DaysOf(LeaveScheme scheme, LeaveSchemeEntitlement entitlement) =>
        entitlement.Unit == LeaveUnit.Weeks
            ? entitlement.Amount * scheme.FullTimeDaysPerWeek
            : entitlement.Amount;

    // Extra days for length of service, capped.
    //
    // The highest band reached rather than the sum of the bands passed: "+1 after 2
    // years, +2 after 5" means five years earns two days, not three. Reading it as
    // cumulative is the obvious mistake and it silently inflates every long server's
    // allowance.
    public static decimal ServiceExtraDays(LeaveScheme scheme, int completedYears)
    {
        decimal earned = scheme.ServiceIncrements
            .Where(increment => completedYears >= increment.AfterYears)
            .Select(increment => increment.ExtraDays)
            .DefaultIfEmpty(0m)
            .Max();

        return scheme.MaxServiceExtraDays > 0
            ? Math.Min(earned, scheme.MaxServiceExtraDays)
            : earned;
    }

    // The enrolment covering a day, or null. Dated, so a balance asked about last year
    // resolves against the scheme they were on then.
    public static LeaveSchemeEnrolment? CoveringOn(
        IEnumerable<LeaveSchemeEnrolment> enrolments,
        DateOnly on) =>
        enrolments
            .Where(enrolment =>
                enrolment.EffectiveFrom <= on
                && (enrolment.EffectiveTo is null || enrolment.EffectiveTo >= on))

            // Newest first, so a correction recorded later wins over the row it
            // replaced where two overlap.
            .OrderByDescending(enrolment => enrolment.EffectiveFrom)
            .FirstOrDefault();
}
