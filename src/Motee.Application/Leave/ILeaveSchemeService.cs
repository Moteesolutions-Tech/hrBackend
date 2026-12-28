using Motee.Domain.Authorization;
using Motee.Domain.Leave;

namespace Motee.Application.Leave;

// Leave schemes: the entitlement packages employees are enrolled on.
//
// A scheme owns the allowance, which is the decision that makes schemes worth having —
// two groups can be given different amounts. LeavePolicy keeps its DaysPerYear as the
// fallback for anybody not enrolled, so a tenant that has never made a scheme is
// unaffected and nothing had to be migrated.
public interface ILeaveSchemeService
{
    Task<IReadOnlyList<LeaveSchemeDto>> ListAsync(CancellationToken cancellationToken = default);

    Task<LeaveSchemeDto?> GetAsync(Guid id, CancellationToken cancellationToken = default);

    Task<LeaveSchemeResult> CreateAsync(
        LeaveSchemeRequest request,
        CancellationToken cancellationToken = default);

    Task<LeaveSchemeResult> UpdateAsync(
        Guid id,
        LeaveSchemeRequest request,
        CancellationToken cancellationToken = default);

    // Archived rather than deleted when anybody is enrolled, and that is not a
    // convenience: an employee pointing at a deleted scheme has no computable balance,
    // and last year's figures have to stay answerable on the scheme they were on.
    Task<LeaveSchemeResult> ArchiveAsync(Guid id, CancellationToken cancellationToken = default);

    // Putting somebody on a scheme from a date. Closes any enrolment still open, so a
    // move is recorded as a move rather than two overlapping truths.
    Task<LeaveSchemeResult> AssignAsync(
        AssignLeaveSchemeRequest request,
        CancellationToken cancellationToken = default);

    // Which scheme covers an employee on a day.
    //
    // Null for an employee out of the viewer's reach, and for one who does not exist —
    // the same answer to both, because telling somebody an id is real but none of
    // their business is itself a fact about the directory. Being on no scheme is a
    // result with a null Scheme inside it, which is a different statement: it means
    // the policy default answers for them.
    Task<EmployeeLeaveSchemeDto?> ForEmployeeAsync(
        Viewer viewer,
        Guid employeeId,
        DateOnly? on = null,
        CancellationToken cancellationToken = default);
}

public enum LeaveSchemeOutcome
{
    Succeeded,
    NotFound,
    EmployeeNotFound,
    NameRequired,

    // Two schemes with one name is a picker nobody can use.
    DuplicateName,

    // A month outside 1 to 12.
    InvalidLeaveYearStart,

    // A leave year that disagrees with the company's own. Leave requests and carry-over
    // rows are filed against the company leave year, so a scheme computing its
    // allowance against a different twelve months would produce a figure that never
    // lines up with the days spent out of it. Refused rather than half-applied.
    LeaveYearMismatch,

    // An entitlement naming a leave type the tenant does not have, or naming the same
    // type twice — the second would make "how much annual leave" ambiguous.
    UnknownLeaveType,
    DuplicateLeaveType,

    // A negative allowance, or a carry-over cap above the allowance itself, which
    // would let somebody carry days they never had.
    InvalidAmount,

    // A full-time week of zero, which makes every pro-rata and every week-to-days
    // conversion a division by zero — or one longer than a week actually is, which
    // makes every part-time ratio read as less than it should.
    InvalidFullTimeBasis,

    // Activating a scheme that grants nothing. Allowed while it is a draft, because
    // somebody building one has to be able to save half of it; refused on the way to
    // Active, where it would enrol people on an entitlement of nothing at all.
    NoEntitlements,

    // Archiving one that people are still on, without moving them first.
    StillEnrolled,

    // Editing or assigning a scheme that has been archived.
    Archived,

    // A system scheme's name and identity are fixed.
    NotEditable,

    // The scheme moved on after the form was loaded.
    StaleVersion,
}

public sealed record LeaveSchemeRequest
{
    public required string Name { get; init; }

    public string? Description { get; init; }

    public string? Reference { get; init; }

    public LeaveSchemeStatus Status { get; init; } = LeaveSchemeStatus.Draft;

    public int LeaveYearStartMonth { get; init; } = 1;

    public IReadOnlyList<LeaveSchemeEntitlement>? Entitlements { get; init; }

    public IReadOnlyList<LeaveServiceIncrement>? ServiceIncrements { get; init; }

    public decimal MaxServiceExtraDays { get; init; }

    public PublicHolidayTreatment PublicHolidays { get; init; } = PublicHolidayTreatment.InAddition;

    public decimal FullTimeDaysPerWeek { get; init; } = 5;

    public decimal FullTimeWeeklyHours { get; init; } = 40;

    public LeavePartTimeFormula PartTimeFormula { get; init; } = LeavePartTimeFormula.DaysRatio;

    public int MinNoticeDays { get; init; }

    public int MaxConsecutiveDays { get; init; }

    public bool AllowHalfDays { get; init; } = true;

    public bool AllowNegativeBalance { get; init; }

    public int MinServiceDays { get; init; }

    public IReadOnlyList<Guid>? EmploymentTypeIds { get; init; }

    public IReadOnlyList<string>? NotifyOnRequest { get; init; }

    public IReadOnlyList<string>? NotifyOnApproval { get; init; }

    // The version the form was opened at, from the DTO. Optional: a form that does not
    // send one is still saved.
    public string? RowVersion { get; init; }
}

public sealed record AssignLeaveSchemeRequest
{
    public required Guid EmployeeId { get; init; }

    public required Guid SchemeId { get; init; }

    // Defaults to today in the tenant's own zone when omitted, which is what "put them
    // on this scheme" means without a date picker.
    public DateOnly? EffectiveFrom { get; init; }
}

public sealed record LeaveSchemeDto
{
    public required Guid Id { get; init; }

    public required string Name { get; init; }

    public string? Description { get; init; }

    public string? Reference { get; init; }

    public required LeaveSchemeStatus Status { get; init; }

    // Whether the tenant may rename or remove it.
    public required bool IsSystem { get; init; }

    public required int LeaveYearStartMonth { get; init; }

    public required IReadOnlyList<LeaveSchemeEntitlementDto> Entitlements { get; init; }

    public required IReadOnlyList<LeaveServiceIncrement> ServiceIncrements { get; init; }

    public required decimal MaxServiceExtraDays { get; init; }

    public required PublicHolidayTreatment PublicHolidays { get; init; }

    public required decimal FullTimeDaysPerWeek { get; init; }

    public required decimal FullTimeWeeklyHours { get; init; }

    public required LeavePartTimeFormula PartTimeFormula { get; init; }

    public required int MinNoticeDays { get; init; }

    public required int MaxConsecutiveDays { get; init; }

    public required bool AllowHalfDays { get; init; }

    public required bool AllowNegativeBalance { get; init; }

    public required int MinServiceDays { get; init; }

    public required IReadOnlyList<Guid> EmploymentTypeIds { get; init; }

    public required IReadOnlyList<string> NotifyOnRequest { get; init; }

    public required IReadOnlyList<string> NotifyOnApproval { get; init; }

    // How many people are on it, so the list screen can say so before somebody tries
    // to archive one.
    public required int EnrolledCount { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? UpdatedAt { get; init; }

    // Which version of this row you are looking at. Send it back on a save and a save
    // against a version that has moved on is refused rather than silently overwriting
    // whoever got there first. Opaque: compare it, do not read it.
    public string? RowVersion { get; init; }
}

// The entitlement with its leave type's name resolved, so a scheme reads as "Annual
// leave — 25 days" without the client holding its own copy of the type list.
public sealed record LeaveSchemeEntitlementDto
{
    public required Guid LeaveTypeId { get; init; }

    public string? LeaveTypeName { get; init; }

    // The seeded code — "annual", "maternity" — which is what the client matches a
    // type to a kind by, for the colour and the icon. Null for a type a tenant made
    // themselves: a custom type has nothing to be recognised as.
    public string? LeaveTypeCode { get; init; }

    public required decimal Amount { get; init; }

    public required LeaveUnit Unit { get; init; }

    // The allowance in days whatever unit it was written in, so a client does not
    // repeat the weeks conversion and reach a different number.
    public required decimal Days { get; init; }

    public required AccrualMethod Accrual { get; init; }

    public required bool ProRataJoiners { get; init; }

    public required decimal CarryOverMax { get; init; }

    public required int CarryOverExpiryMonths { get; init; }

    public required bool Paid { get; init; }
}

// An employee's scheme on a day, with the enrolment's own dates — so the screen can
// say "on the Standard Scheme since 1 April" rather than just naming it.
public sealed record EmployeeLeaveSchemeDto
{
    public required Guid EmployeeId { get; init; }

    public required DateOnly On { get; init; }

    // Null when they are enrolled on nothing, which is not an error: the leave policy's
    // own DaysPerYear answers for them.
    public LeaveSchemeDto? Scheme { get; init; }

    public DateOnly? EffectiveFrom { get; init; }

    public DateOnly? EffectiveTo { get; init; }
}

public sealed record LeaveSchemeResult
{
    public required LeaveSchemeOutcome Outcome { get; init; }

    public LeaveSchemeDto? Scheme { get; init; }

    // Which leave type or field was refused, so the message can name it.
    public string? Offending { get; init; }

    public bool Succeeded => Outcome == LeaveSchemeOutcome.Succeeded;

    public static LeaveSchemeResult Failed(
        LeaveSchemeOutcome outcome,
        string? offending = null) =>
        new() { Outcome = outcome, Offending = offending };

    public static LeaveSchemeResult Ok(LeaveSchemeDto scheme) =>
        new() { Outcome = LeaveSchemeOutcome.Succeeded, Scheme = scheme };
}
