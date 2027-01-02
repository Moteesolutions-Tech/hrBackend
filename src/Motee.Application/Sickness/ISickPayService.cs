using Motee.Domain.Authorization;

namespace Motee.Application.Sickness;

// What an absence is paid, and what a month of them costs payroll.
//
// Separate from ISicknessSchemeService, which answers entitlement: how many days somebody
// has left. This answers money — which needs their earnings and the statutory floor as
// well as their scheme — and is read by two screens with very different audiences. The
// absence page shows one person their own day-by-day figures; the monthly export is what
// somebody actually gets paid from, which is why it is narrowed to the caller's reach and
// leaves out schemes the company does not send to payroll.
//
// Until this existed the browser worked all of it out (src/lib/sickness/sick-pay.ts),
// statutory rates included, and the frontend had put its monthly download on hold because
// people could have been paid from a figure no server had ever agreed to.
public interface ISickPayService
{
    // One absence, day by day. Null where the record does not exist or is out of the
    // caller's reach — the same answer either way, because confirming that an id is real
    // is itself a fact about somebody's sickness.
    Task<AbsenceSickPayDto?> ForAbsenceAsync(
        Guid recordId,
        Viewer viewer,
        CancellationToken cancellationToken = default);

    // A pay period for everybody the caller can see, one line each with the day detail
    // behind it.
    Task<SickPayPeriodDto> ForPeriodAsync(
        SickPayPeriodQuery query,
        Viewer viewer,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<StatutorySickPayRateDto>> RatesAsync(
        CancellationToken cancellationToken = default);

    // Creates or replaces one version. Upsert rather than separate verbs because a rate
    // is identified by the day it starts: saving 6 April twice is a correction to one
    // figure, not a second figure for the same day.
    Task<StatutorySickPayRateResult> SaveRateAsync(
        StatutorySickPayRateRequest request,
        CancellationToken cancellationToken = default);

    Task<bool> DeleteRateAsync(Guid id, CancellationToken cancellationToken = default);
}

// One day of an absence, priced.
//
// StatutoryAmount is what statutory pay adds on top of company pay, not gross statutory
// pay: statutory counts towards what the company owes, so a day on full pay that
// comfortably beats the statutory daily figure adds nothing. The two add up to what is
// payable for the day, which is what a payslip needs.
public sealed record SickPayDayDto
{
    public required DateOnly Date { get; init; }

    // 1 for a full day, 0.5 for a half — the smallest unit anybody records.
    public required decimal Portion { get; init; }

    public required string StepLabel { get; init; }

    public required decimal PayPercent { get; init; }

    public required decimal CompanyAmount { get; init; }

    public required decimal StatutoryAmount { get; init; }

    // Why the day pays what it pays, in words somebody can repeat to the employee.
    public required string Basis { get; init; }
}

public sealed record AbsenceSickPayDto
{
    public required Guid RecordId { get; init; }

    public required Guid EmployeeId { get; init; }

    public required string EmployeeName { get; init; }

    public string? EmployeeNumber { get; init; }

    public required DateOnly StartDate { get; init; }

    // The day the absence ran to, or today where it is still running — a spell with no
    // end date is priced to date rather than left unpriced.
    public required DateOnly EndDate { get; init; }

    // Null where they are on no scheme, which is not an error: they get statutory pay
    // alone and no company scheme answers for them.
    public string? SchemeName { get; init; }

    public string? PayrollCode { get; init; }

    public required bool Eligible { get; init; }

    // Why the scheme pays nothing, where it does not.
    public string? Reason { get; init; }

    public required string Currency { get; init; }

    // The figure the day rate was worked out from, shown rather than implied so a
    // disputed amount can be traced to what it was derived from.
    public required decimal WeeklyEarnings { get; init; }

    // Whether there was a salary to work it out from, beside the same flag on a period
    // line. Zero earnings and no earnings price identically and mean opposite things.
    public required bool SalaryOnRecord { get; init; }

    public required IReadOnlyList<SickPayDayDto> Days { get; init; }

    public required decimal CompanyTotal { get; init; }

    public required decimal StatutoryTotal { get; init; }

    // Working days paid from a scheme step, at any rate, including a 0% one.
    public required decimal DaysPaid { get; init; }
}

public sealed record SickPayPeriodQuery
{
    // Defaults to the month containing today.
    public DateOnly? From { get; init; }

    public DateOnly? To { get; init; }

    public Guid? DepartmentId { get; init; }

    public Guid? BranchId { get; init; }

    // Off by default: the export is read as a list of people and amounts, and the day
    // detail is twenty or thirty rows per person behind it.
    public bool IncludeDays { get; init; }
}

public sealed record SickPayPersonDto
{
    public required Guid EmployeeId { get; init; }

    public required string EmployeeName { get; init; }

    public string? EmployeeNumber { get; init; }

    // The scheme's payroll code, which is what the figure is posted against.
    public string? PayrollCode { get; init; }

    public string? SchemeName { get; init; }

    // The id as well as the name, so a caller grouping these against its own department
    // rows joins on the key rather than on a string two departments could share.
    public Guid? DepartmentId { get; init; }

    public string? DepartmentName { get; init; }

    // The figure the day rates were worked out from, shown rather than implied so a
    // disputed amount can be traced to what it was derived from — the same field the
    // single-absence read already sends.
    public required decimal WeeklyEarnings { get; init; }

    // Whether there was a salary to work it out from. False means nothing is recorded
    // for this person, which prices every day at nothing and is otherwise
    // indistinguishable on the line from a week the scheme genuinely does not pay.
    //
    // Sent as its own flag rather than inferred from a weekly figure of zero, because a
    // starting salary that is genuinely zero is a different thing from an absent one and
    // only one of them is somebody's job to fix.
    public required bool SalaryOnRecord { get; init; }

    public required decimal DaysPaid { get; init; }

    public required decimal CompanyAmount { get; init; }

    public required decimal StatutoryAmount { get; init; }

    // Empty unless the query asked for it.
    public required IReadOnlyList<SickPayDayDto> Days { get; init; }
}

public sealed record SickPayPeriodDto
{
    public required DateOnly From { get; init; }

    public required DateOnly To { get; init; }

    public required string Currency { get; init; }

    public required IReadOnlyList<SickPayPersonDto> People { get; init; }

    public required decimal CompanyTotal { get; init; }

    public required decimal StatutoryTotal { get; init; }

    public required decimal DaysPaid { get; init; }

    // People with something to pay in the period, which is what the export's own header
    // counts — not the headcount the caller can see.
    public required int PeopleCount { get; init; }
}

public sealed record StatutorySickPayRateDto
{
    public required Guid Id { get; init; }

    public required DateOnly EffectiveFrom { get; init; }

    public required decimal WeeklyRate { get; init; }

    public required int WaitingDays { get; init; }

    public decimal? LowerEarningsLimit { get; init; }

    public decimal? EarningsPercentCap { get; init; }

    public required int LinkingDays { get; init; }

    public required int MaxWeeks { get; init; }

    public string? Note { get; init; }

    public required DateTimeOffset UpdatedAt { get; init; }
}

public sealed record StatutorySickPayRateRequest
{
    public required DateOnly EffectiveFrom { get; init; }

    public required decimal WeeklyRate { get; init; }

    public int WaitingDays { get; init; }

    public decimal? LowerEarningsLimit { get; init; }

    public decimal? EarningsPercentCap { get; init; }

    public int LinkingDays { get; init; } = 56;

    public int MaxWeeks { get; init; } = 28;

    public string? Note { get; init; }
}

public enum SickPayRateOutcome
{
    Succeeded,

    NotFound,

    // A negative rate, a cap outside 1–100, or a maximum of no weeks at all. Refused
    // rather than stored, because the next thing that reads it is payroll.
    InvalidFigures,
}

public sealed record StatutorySickPayRateResult
{
    public required SickPayRateOutcome Outcome { get; init; }

    public StatutorySickPayRateDto? Rate { get; init; }

    // Which figure was refused, so the message can name it.
    public string? Offending { get; init; }

    public bool Succeeded => Outcome == SickPayRateOutcome.Succeeded;

    public static StatutorySickPayRateResult Failed(
        SickPayRateOutcome outcome,
        string? offending = null) =>
        new() { Outcome = outcome, Offending = offending };

    public static StatutorySickPayRateResult Ok(StatutorySickPayRateDto rate) =>
        new() { Outcome = SickPayRateOutcome.Succeeded, Rate = rate };
}
