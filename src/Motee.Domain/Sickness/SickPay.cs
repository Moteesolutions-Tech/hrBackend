using Motee.Domain.Common;

namespace Motee.Domain.Sickness;

// What each day of sickness is actually paid, and why.
//
// The pay side of sickness, and deliberately separate from the Bradford Factor, which
// is about frequency and has nothing to do with money.
//
// Two things make this its own file rather than more of SicknessSchemes. The entitlement
// walk answers "how many days has this person used"; pay answers "what is each of those
// days worth", which needs their earnings and the statutory floor as well as the scheme.
// And statutory pay is not the company's to set: its rates change by statute on a date,
// so they are stored per tenant and versioned, not compiled in.
//
// There is one day-walk, not two. SicknessSchemes.Consume is this walk with the money
// ignored — the alternative, a second loop over the same days, is two chances to
// disagree about a figure somebody is disputing on a payslip.

// A statutory sick pay rate, in force from a date until the next one supersedes it.
//
// Per tenant and stored rather than compiled in, because the rates are reviewed every
// April and an employer cannot wait for a release to pay the new figure. Versioned
// rather than overwritten, because last year's absence has to stay answerable at last
// year's rate: restating it would change what somebody was paid after the fact.
//
// Nigeria has no statutory sick pay to apply, so a Nigerian tenant has no rows here and
// its seeded scheme carries ApplyStatutory off. Both are needed: no rows means nothing
// to pay, and the flag means nothing is looked for.
public class StatutorySickPayRate : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public DateOnly EffectiveFrom { get; set; }

    // The flat weekly figure, in the tenant's own currency.
    public decimal WeeklyRate { get; set; }

    // Unpaid qualifying days at the start of each period of incapacity. Set by statute,
    // and distinct from a scheme's own waiting days, which the company chooses.
    public int WaitingDays { get; set; }

    // Weekly earnings needed to qualify at all. Null means no earnings test.
    public decimal? LowerEarningsLimit { get; set; }

    // Where set, the weekly figure is the lower of WeeklyRate and this percentage of
    // normal weekly earnings — the Employment Rights Act 2025 arrangement, which stops
    // somebody on very low earnings being paid more while sick than at work.
    public decimal? EarningsPercentCap { get; set; }

    // Calendar days within which two spells are one period of incapacity.
    public int LinkingDays { get; set; } = 56;

    public int MaxWeeks { get; set; } = 28;

    // What to check the figure against when the rates are reviewed. Shown on the day
    // line, so whoever queries a payslip can see which version answered.
    public string? Note { get; set; }

    public Guid? LastModifiedByUserId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

// One day of an absence, priced.
//
// Portion is 1 or 0.5 — half a day is the smallest unit anybody records, and a half day
// is paid at half.
//
// StatutoryAmount is what statutory pay adds *on top of* company pay, not gross
// statutory pay: statutory counts towards what the company owes, so a day on full pay
// that comfortably exceeds the statutory daily figure adds nothing. The two fields add
// up to what is payable for the day, which is what a payslip needs.
public sealed record SickPayDay
{
    public required DateOnly Date { get; init; }

    public required Guid RecordId { get; init; }

    public required decimal Portion { get; init; }

    // The scheme step the day fell in, or Unpaid where no step applies.
    public required string StepLabel { get; init; }

    public required decimal PayPercent { get; init; }

    public required decimal CompanyAmount { get; init; }

    public required decimal StatutoryAmount { get; init; }

    // Why the day pays what it pays, in words somebody can repeat to the employee.
    public required string Basis { get; init; }
}

// The days, and what they consumed. Both fall out of the same walk.
public sealed record SickPayRun
{
    public required IReadOnlyList<SickPayDay> Days { get; init; }

    public required SicknessUsage Usage { get; init; }
}

// Everything the walk reads. A record rather than fourteen parameters, and also the
// honest shape of the thing: every field here is a fact resolved elsewhere, so the walk
// itself stays arithmetic over declared facts and can be unit tested without a database.
public sealed record SickPayRequest
{
    // Null where the employee is on no scheme at all. Not an error: they get statutory
    // pay alone, and no company scheme answers for them.
    public SicknessScheme? Scheme { get; init; }

    // Resolved once, at the day the read is anchored on, rather than per day. A spell
    // that straddles a service-band anniversary is paid on the band it was assessed at,
    // which is both what a scheme document means by a band and what keeps PerStep
    // parallel to one list of steps.
    public required IReadOnlyList<SicknessSchemeStep> Steps { get; init; }

    public required SicknessSchemeEmployee Employee { get; init; }

    // Already filtered to one employee and to the statuses that count.
    public required IReadOnlyList<SicknessRecord> Records { get; init; }

    public required DateOnly WindowStart { get; init; }

    public required DateOnly WindowEnd { get; init; }

    public required DateOnly AsOf { get; init; }

    public required IReadOnlySet<DayOfWeek> WorkingDays { get; init; }

    public required IReadOnlySet<DateOnly> Holidays { get; init; }

    // Normal weekly earnings. Zero prices every day at nothing, which is the right
    // answer for somebody with no salary on record — and a visible one, rather than a
    // figure quietly invented from a default.
    public decimal WeeklyEarnings { get; init; }

    public IReadOnlyList<StatutorySickPayRate> StatutoryRates { get; init; } = [];

    // Eligibility is the scheme's own question, answered by SicknessSchemes.
    // IneligibleBecause before the walk, because it does not vary by day.
    public bool Eligible { get; init; } = true;

    public string? IneligibleBecause { get; init; }
}

public static class SickPay
{
    public const string Unpaid = "Unpaid";

    // Four consecutive calendar days make a period of incapacity. Below that statutory
    // pay does not arise at all, however ill somebody was.
    public const int IncapacityDays = 4;

    private const int WeeksInAYear = 52;

    // The version in force on a day: the latest one that had already started. Nothing
    // before the first version, which is the truthful answer — a company that has not
    // recorded a rate for 2019 cannot be told what 2019 paid.
    public static StatutorySickPayRate? RateOn(
        IEnumerable<StatutorySickPayRate> rates,
        DateOnly on) =>
        rates
            .Where(rate => rate.EffectiveFrom <= on)
            .OrderByDescending(rate => rate.EffectiveFrom)
            .FirstOrDefault();

    // A week of somebody's pay, from an annual or monthly figure. Fifty-two rather than
    // 52.18: it is the divisor every UK payroll and the statutory guidance use, and
    // agreeing with the payslip matters more here than the extra day.
    public static decimal WeeklyFrom(decimal amount, bool monthly) =>
        monthly ? amount * 12m / WeeksInAYear : amount / WeeksInAYear;

    public static decimal Money(decimal value) =>
        Math.Round(value, 2, MidpointRounding.AwayFromZero);

    // Day by day, in date order, so an earlier absence uses up entitlement before a
    // later one.
    //
    // The state that survives from record to record is the statutory side: a period of
    // incapacity is not the same thing as an absence record, and two spells a few days
    // apart are one period — which is what stops somebody's waiting days being served
    // twice, and what carries the 28-week cap across the spells of one illness.
    public static SickPayRun Walk(SickPayRequest request)
    {
        SicknessScheme? scheme = request.Scheme;
        IReadOnlyList<SicknessSchemeStep> steps = request.Steps;
        SicknessSchemeEmployee employee = request.Employee;

        decimal[] perStep = new decimal[steps.Count];
        decimal used = 0m;
        List<SickPayDay> days = [];

        // A day of their week, which is what both sides of the arithmetic divide by.
        decimal week = employee.DaysPerWeek > 0 ? employee.DaysPerWeek : 1m;
        decimal dailyPay = request.WeeklyEarnings / week;

        DateOnly? incapacityEnd = null;
        decimal statutoryWeeksUsed = 0m;
        int statutoryWaitingLeft = 0;

        foreach (SicknessRecord record in request.Records.OrderBy(record => record.StartDate))
        {
            (DateOnly start, DateOnly end) = Absences.Span(record, request.AsOf);

            // Waiting days are per spell, not per window: each absence starts the unpaid
            // stretch again, which is what makes them a deterrent to repeated short
            // absences rather than a one-off.
            int waitingLeft = scheme?.WaitingDays ?? 0;

            StatutorySickPayRate? opening = RateOn(request.StatutoryRates, start);

            // The statute's linking period, not the scheme's. A company may link its own
            // entitlement over a different stretch; it does not get to redefine when two
            // illnesses are one for statutory purposes.
            int linking = opening?.LinkingDays ?? 0;

            bool linked = incapacityEnd is DateOnly previous
                && start.DayNumber - previous.DayNumber <= linking;

            bool incapacity = end.DayNumber - start.DayNumber + 1 >= IncapacityDays || linked;

            // A fresh period starts the waiting days and the 28 weeks again. A linked one
            // does neither, which is the whole point of linking.
            if (incapacity && !linked)
            {
                statutoryWeeksUsed = 0m;
                statutoryWaitingLeft = opening?.WaitingDays ?? 0;
            }

            if (incapacity)
            {
                incapacityEnd = end;
            }

            for (DateOnly day = start; day <= end; day = day.AddDays(1))
            {
                // The working week first, then the scheme's own holiday rule — in that
                // order, and not through Absences.IsWorked, which drops every holiday
                // unconditionally and would make PublicHolidayDuringSickness.Ignore
                // unreachable.
                if (!request.WorkingDays.Contains(day.DayOfWeek))
                {
                    continue;
                }

                // With no scheme to say otherwise, a bank holiday is not a sick day.
                PublicHolidayDuringSickness holidayRule =
                    scheme?.PublicHolidays ?? PublicHolidayDuringSickness.HolidayPrecedence;

                if (holidayRule == PublicHolidayDuringSickness.HolidayPrecedence
                    && request.Holidays.Contains(day))
                {
                    continue;
                }

                decimal portion = Absences.Weight(
                    record, day, start, end, halfDaysAsHalf: true);

                (decimal statutory, string? statutoryBasis) = Statutory(
                    request,
                    scheme,
                    day,
                    portion,
                    week,
                    incapacity,
                    statutoryWeeksUsed,
                    ref statutoryWaitingLeft);

                if (statutory > 0m)
                {
                    statutoryWeeksUsed += portion / week;
                }

                string label = Unpaid;
                decimal payPercent = 0m;
                string? basis;

                if (!request.Eligible)
                {
                    basis = request.IneligibleBecause;
                }
                else if (scheme is null)
                {
                    basis = "Not enrolled on a sick pay scheme.";
                }
                else if (waitingLeft > 0)
                {
                    // Unpaid, and it consumes nothing: charging somebody for a day the
                    // scheme deliberately withheld would inflate what they have used.
                    waitingLeft--;
                    basis = $"{scheme.Name}: waiting day.";
                }
                else if (day < request.WindowStart || day > request.WindowEnd)
                {
                    // The day still spent the spell's waiting days — they were served —
                    // but it does not count against this window's entitlement.
                    basis = "Outside the entitlement window.";
                }
                else
                {
                    int index = IndexOfStep(scheme, steps, employee, used);

                    if (index < 0)
                    {
                        // Past the last step. Unpaid for want of entitlement, and it
                        // consumes nothing either, or "used" would climb past what was
                        // ever granted.
                        basis = $"{scheme.Name}: entitlement used up.";
                    }
                    else
                    {
                        label = steps[index].Label;
                        payPercent = steps[index].PayPercent;
                        perStep[index] += portion;
                        used += portion;
                        basis = $"{scheme.Name}: {steps[index].Label}.";
                    }
                }

                decimal company = Money(dailyPay * payPercent * portion / 100m);

                days.Add(new SickPayDay
                {
                    Date = day,
                    RecordId = record.Id,
                    Portion = portion,
                    StepLabel = label,
                    PayPercent = payPercent,
                    CompanyAmount = company,

                    // Statutory pay counts towards company pay, so only the part that
                    // beats it is owed on top.
                    StatutoryAmount = Money(Math.Max(0m, statutory - company)),
                    Basis = Join(basis, statutoryBasis),
                });
            }
        }

        return new SickPayRun
        {
            Days = days,
            Usage = new SicknessUsage { Used = used, PerStep = perStep },
        };
    }

    // Statutory pay for one day, and the sentence explaining it. The waiting counter is
    // spent here rather than by the caller because a waiting day is the reason nothing is
    // paid, and splitting the two would let one be decremented without the other.
    private static (decimal Amount, string? Basis) Statutory(
        SickPayRequest request,
        SicknessScheme? scheme,
        DateOnly day,
        decimal portion,
        decimal week,
        bool incapacity,
        decimal weeksUsed,
        ref int waitingLeft)
    {
        if (RateOn(request.StatutoryRates, day) is not StatutorySickPayRate rate)
        {
            // No rate recorded for the day. Silent rather than apologetic: a company
            // with no statutory pay to apply should not see a line about it on every day
            // of every absence.
            return (0m, null);
        }

        if (scheme is not null && !scheme.ApplyStatutory)
        {
            return (0m, null);
        }

        if (!incapacity)
        {
            return (0m, $"Under {IncapacityDays} days, so not a period of incapacity.");
        }

        if (rate.LowerEarningsLimit is decimal floor && request.WeeklyEarnings < floor)
        {
            return (0m, "Earnings below the statutory lower earnings limit.");
        }

        if (weeksUsed >= rate.MaxWeeks)
        {
            return (0m, $"Statutory pay ends after {rate.MaxWeeks} weeks.");
        }

        if (waitingLeft > 0)
        {
            waitingLeft--;

            return (0m, "Statutory waiting day.");
        }

        decimal weekly = rate.EarningsPercentCap is decimal cap
            ? Math.Min(rate.WeeklyRate, request.WeeklyEarnings * cap / 100m)
            : rate.WeeklyRate;

        string note = rate.Note is { Length: > 0 } text
            ? $"Statutory sick pay ({text})."
            : "Statutory sick pay.";

        return (Money(weekly / week * portion), note);
    }

    // Which step a day falls in, given what has been used, or -1 once every step is
    // exhausted. Consumed by total rather than per step, because that is what "22 days
    // at full pay then 22 at half" means: the twenty-third day is a half-pay day.
    private static int IndexOfStep(
        SicknessScheme scheme,
        IReadOnlyList<SicknessSchemeStep> steps,
        SicknessSchemeEmployee employee,
        decimal used)
    {
        decimal cursor = 0m;

        for (int index = 0; index < steps.Count; index++)
        {
            cursor += SicknessSchemes.ToDays(scheme, steps[index], employee);

            if (used < cursor)
            {
                return index;
            }
        }

        return -1;
    }

    private static string Join(string? company, string? statutory) =>
        (company, statutory) switch
        {
            (null or "", null or "") => "No sick pay.",
            (null or "", string only) => only,
            (string only, null or "") => only,
            (string left, string right) => $"{left} {right}",
        };
}
