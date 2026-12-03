using Motee.Domain.Authorization;
using Motee.Domain.Sickness;

namespace Motee.Application.Sickness;

// Occupational sick pay schemes: the entitlement packages employees are enrolled on.
//
// Separate from leave schemes on purpose. A leave scheme grants days per leave year and
// the question is what is left; a sick pay scheme grants steps consumed in order — "22
// days at full pay, then 22 at half" — over a window that may be rolling, a leave year,
// each spell, or a service year. Nobody books sickness, so there is no carry-over and
// no notice; the question is which step today's absence falls in.
public interface ISicknessSchemeService
{
    Task<IReadOnlyList<SicknessSchemeDto>> ListAsync(
        CancellationToken cancellationToken = default);

    Task<SicknessSchemeDto?> GetAsync(Guid id, CancellationToken cancellationToken = default);

    Task<SicknessSchemeResult> CreateAsync(
        SicknessSchemeRequest request,
        CancellationToken cancellationToken = default);

    Task<SicknessSchemeResult> UpdateAsync(
        Guid id,
        SicknessSchemeRequest request,
        CancellationToken cancellationToken = default);

    // Archived rather than deleted while anybody is enrolled: an employee pointing at a
    // deleted scheme has no computable entitlement, and last year's sick pay has to stay
    // answerable on the scheme they were on.
    Task<SicknessSchemeResult> ArchiveAsync(
        Guid id,
        CancellationToken cancellationToken = default);

    // Putting somebody on a scheme from a date. Closes any enrolment still open, so a
    // move reads as a move rather than two overlapping truths.
    Task<SicknessSchemeResult> AssignAsync(
        AssignSicknessSchemeRequest request,
        CancellationToken cancellationToken = default);

    // Which scheme covers an employee on a day, and how much of it they have left.
    //
    // Null for an employee out of the viewer's reach and for one who does not exist —
    // the same answer to both, because telling somebody an id is real but none of their
    // business is itself a fact about the directory. Being on no scheme is a result with
    // a null Scheme inside it, which means they get statutory pay alone.
    Task<EmployeeSicknessSchemeDto?> ForEmployeeAsync(
        Viewer viewer,
        Guid employeeId,
        DateOnly? on = null,
        CancellationToken cancellationToken = default);
}

public enum SicknessSchemeOutcome
{
    Succeeded,
    NotFound,
    EmployeeNotFound,
    NameRequired,

    // Two schemes with one name is a picker nobody can use.
    DuplicateName,

    // A step with no label, a negative amount, or a pay percentage outside 0 to 100.
    InvalidStep,

    // An active scheme with no steps and no statutory pay either, which grants nothing
    // at all. Allowed as a draft; refused on the way to Active.
    GrantsNothing,

    // A rolling period of zero or negative months, which is not a window.
    InvalidRollingMonths,

    // A full-time week of zero, which makes every pro-rata a division by zero, or one
    // longer than a week is, which makes every part-time ratio read low.
    InvalidFullTimeBasis,

    // Service bands on a scheme whose period is not LengthOfService, or a
    // LengthOfService scheme with no bands — in both cases the bands and the period
    // disagree about where the entitlement comes from.
    ServiceBandsMismatch,

    // Two bands at the same length of service, so which one applies is ambiguous.
    DuplicateServiceBand,

    // A negative waiting or linking period.
    InvalidSpellRule,

    // Archiving one that people are still on, without moving them first.
    StillEnrolled,

    // Editing or assigning a scheme that has been archived.
    Archived,

    // A seeded scheme's name is fixed.
    NotEditable,
}

public sealed record SicknessSchemeStepDto
{
    public required string Label { get; init; }

    public required decimal Amount { get; init; }

    public required decimal PayPercent { get; init; }

    // The amount in the employee's own working days. Only filled where the read is
    // about one employee — on the scheme register there is nobody to convert for.
    public decimal? Days { get; init; }
}

public sealed record SicknessServiceBandDto
{
    public required int MinServiceMonths { get; init; }

    public required IReadOnlyList<SicknessSchemeStepDto> Steps { get; init; }
}

public sealed record SicknessSchemeRequest
{
    public required string Name { get; init; }

    public string? Description { get; init; }

    public string? Reference { get; init; }

    public SicknessSchemeStatus Status { get; init; } = SicknessSchemeStatus.Draft;

    public EntitlementPeriod Period { get; init; } = EntitlementPeriod.Rolling;

    public int RollingMonths { get; init; } = 12;

    public EntitlementUnit Unit { get; init; } = EntitlementUnit.ContractedDays;

    public IReadOnlyList<SicknessSchemeStep>? Steps { get; init; }

    public IReadOnlyList<SicknessServiceBand>? ServiceBands { get; init; }

    public PublicHolidayDuringSickness PublicHolidays { get; init; } =
        PublicHolidayDuringSickness.HolidayPrecedence;

    public decimal FullTimeDaysPerWeek { get; init; } = 5;

    public decimal FullTimeWeeklyHours { get; init; } = 40;

    public SicknessPartTimeFormula PartTimeFormula { get; init; } =
        SicknessPartTimeFormula.DaysRatio;

    public int MinServiceDays { get; init; }

    public IReadOnlyList<Guid>? EmploymentTypeIds { get; init; }

    public bool ExcludeProbation { get; init; }

    public int WaitingDays { get; init; }

    public int LinkingDays { get; init; } = 56;

    public bool ApplyStatutory { get; init; } = true;

    public int SelfCertDays { get; init; } = 7;

    public ReturnToWorkTrigger ReturnToWork { get; init; } = ReturnToWorkTrigger.Always;

    public int ReturnToWorkAfterDays { get; init; }

    public int OccupationalHealthAfterDays { get; init; }

    public string? PayrollCode { get; init; }

    public bool ExportToPayroll { get; init; } = true;

    public IReadOnlyList<string>? NotifyOnSick { get; init; }

    public IReadOnlyList<string>? NotifyOnReturn { get; init; }
}

public sealed record AssignSicknessSchemeRequest
{
    public required Guid EmployeeId { get; init; }

    public required Guid SchemeId { get; init; }

    // Defaults to today in the tenant's own zone, which is what "put them on this
    // scheme" means without a date picker.
    public DateOnly? EffectiveFrom { get; init; }
}

public sealed record SicknessSchemeDto
{
    public required Guid Id { get; init; }

    public required string Name { get; init; }

    public string? Description { get; init; }

    public string? Reference { get; init; }

    public required SicknessSchemeStatus Status { get; init; }

    public required bool IsSystem { get; init; }

    public required EntitlementPeriod Period { get; init; }

    public required int RollingMonths { get; init; }

    public required EntitlementUnit Unit { get; init; }

    public required IReadOnlyList<SicknessSchemeStepDto> Steps { get; init; }

    public required IReadOnlyList<SicknessServiceBandDto> ServiceBands { get; init; }

    public required PublicHolidayDuringSickness PublicHolidays { get; init; }

    public required decimal FullTimeDaysPerWeek { get; init; }

    public required decimal FullTimeWeeklyHours { get; init; }

    public required SicknessPartTimeFormula PartTimeFormula { get; init; }

    public required int MinServiceDays { get; init; }

    public required IReadOnlyList<Guid> EmploymentTypeIds { get; init; }

    public required bool ExcludeProbation { get; init; }

    public required int WaitingDays { get; init; }

    public required int LinkingDays { get; init; }

    public required bool ApplyStatutory { get; init; }

    public required int SelfCertDays { get; init; }

    public required ReturnToWorkTrigger ReturnToWork { get; init; }

    public required int ReturnToWorkAfterDays { get; init; }

    public required int OccupationalHealthAfterDays { get; init; }

    public string? PayrollCode { get; init; }

    public required bool ExportToPayroll { get; init; }

    public required IReadOnlyList<string> NotifyOnSick { get; init; }

    public required IReadOnlyList<string> NotifyOnReturn { get; init; }

    // How many people are on it, so the list screen can say so before somebody tries to
    // archive one and is refused for a reason they could not see coming.
    public required int EnrolledCount { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? UpdatedAt { get; init; }
}

// One employee's sick pay entitlement under their scheme, as at a day.
public sealed record EmployeeSicknessSchemeDto
{
    public required Guid EmployeeId { get; init; }

    public required DateOnly On { get; init; }

    // Null when they are enrolled on nothing, which is not an error: they get statutory
    // pay alone, and no company scheme answers for them.
    public SicknessSchemeDto? Scheme { get; init; }

    public DateOnly? EffectiveFrom { get; init; }

    public DateOnly? EffectiveTo { get; init; }

    public required bool Eligible { get; init; }

    // Why not, in words somebody reads on the screen. A figure of zero with no reason
    // leaves people guessing whether it is a waiting period, probation, the wrong
    // scheme, or a fault.
    public string? Reason { get; init; }

    // The window the entitlement is measured over, so "10 days in any rolling 12
    // months" is answerable rather than asserted.
    public DateOnly? PeriodStart { get; init; }

    public DateOnly? PeriodEnd { get; init; }

    // The steps as they apply to this employee — service band chosen, part-time ratio
    // applied — with how much of each is spent.
    public required IReadOnlyList<SicknessEntitlementLineDto> Lines { get; init; }

    // Days of sickness already paid from the scheme inside the window.
    public required decimal Used { get; init; }

    public required decimal Remaining { get; init; }
}

public sealed record SicknessEntitlementLineDto
{
    public required string Label { get; init; }

    public required decimal PayPercent { get; init; }

    // The step's own figure, in the scheme's unit.
    public required decimal Entitled { get; init; }

    // The same figure in this employee's working days, which is what a spell is counted
    // in. Both, because "4 weeks" is what the scheme says and "12 days" is what they
    // can actually take.
    public required decimal EntitledDays { get; init; }

    public required decimal Used { get; init; }

    public required decimal Remaining { get; init; }
}

public sealed record SicknessSchemeResult
{
    public required SicknessSchemeOutcome Outcome { get; init; }

    public SicknessSchemeDto? Scheme { get; init; }

    // Which step or field was refused, so the message can name it.
    public string? Offending { get; init; }

    public bool Succeeded => Outcome == SicknessSchemeOutcome.Succeeded;

    public static SicknessSchemeResult Failed(
        SicknessSchemeOutcome outcome,
        string? offending = null) =>
        new() { Outcome = outcome, Offending = offending };

    public static SicknessSchemeResult Ok(SicknessSchemeDto scheme) =>
        new() { Outcome = SicknessSchemeOutcome.Succeeded, Scheme = scheme };
}
