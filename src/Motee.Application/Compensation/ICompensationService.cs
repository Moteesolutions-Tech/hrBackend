using Motee.Application.Common;
using Motee.Domain.Authorization;
using Motee.Domain.Compensation;

namespace Motee.Application.Compensation;

public enum CompensationOutcome
{
    Succeeded,
    NoEmployeeRecord,

    // One change at a time. A second request while the first is still with an
    // approver would leave the record with two live chains and no way to say which
    // of them is their pay.
    AlreadyPending,

    NotPending,
    NotFound,
    AmountNotPositive,
    CurrencyMissing,

    // Nobody is configured to decide it. Refused rather than left standing, unlike
    // onboarding: nothing waits on this but somebody's pay, and a change stuck
    // pending with no approver reads on their record as a raise in progress that no
    // one can finish.
    NoApprovalChain,

    // The pay chain asks the person proposing the change to sign a declaration and none
    // was sent. Split out of NoApprovalChain, which it used to be reported as: that sent
    // somebody to configure a chain they already had, when what was missing was a
    // signature they could have given on the spot.
    SignatureRequired,

    // A starting salary raised against a record that already has history.
    //
    // "Starting" means the figure they were hired on, so it is the first entry or it is
    // nothing. A second one would land after changes that already happened and leave
    // the record claiming somebody started twice, on different money.
    //
    // Allowed where there is no history, which is not the same case: intake writes the
    // only other starting salary there is, and everybody already on the system joined
    // before any of this existed.
    NotAStartingSalary,

    // A raise cannot be backdated past the figure it replaces. The history would
    // then disagree with itself: two approved changes, and the older one in force.
    EffectiveBeforeCurrent,
}

public sealed record SalaryChangeDto
{
    public required Guid Id { get; init; }

    public decimal? PreviousAmount { get; init; }

    public SalaryPeriod? PreviousPeriod { get; init; }

    public required decimal NewAmount { get; init; }

    public required string Currency { get; init; }

    public required SalaryPeriod Period { get; init; }

    public required DateOnly EffectiveDate { get; init; }

    public required SalaryChangeType ChangeType { get; init; }

    public string? Reason { get; init; }

    public required SalaryChangeStatus Status { get; init; }

    public Guid? RequestedByUserId { get; init; }

    // Resolved at read time rather than snapshotted, so somebody who changes their
    // name is not two different people across one employee's history.
    public string? RequestedByName { get; init; }

    public DateTimeOffset? RequestedAt { get; init; }

    public string? DecidedByName { get; init; }

    public DateTimeOffset? DecidedAt { get; init; }

    public Guid? ApprovalInstanceId { get; init; }
}

// What one employee is paid, for whoever may see it.
public sealed record CompensationDto
{
    public SalaryChangeDto? Current { get; init; }

    // Approved, but not started yet. A raise signed off in April to begin in July is
    // not what they earn in June, and showing it as current would overstate the
    // company's payroll by every pending start date at once.
    public SalaryChangeDto? Upcoming { get; init; }

    public SalaryChangeDto? Pending { get; init; }
}

// One's own pay. Approved entries only: an employee should not learn from this
// screen that somebody asked for a raise on their behalf and was refused.
public sealed record MyCompensationDto
{
    public SalaryChangeDto? Current { get; init; }

    public required IReadOnlyList<SalaryChangeDto> History { get; init; }
}

public sealed record CompensationRecordDto
{
    public required Guid EmployeeId { get; init; }

    public required string EmployeeName { get; init; }

    public string? EmployeeNumber { get; init; }

    public string? JobTitle { get; init; }

    public string? DepartmentName { get; init; }

    public string? BranchName { get; init; }

    public string? EmploymentType { get; init; }

    public required IReadOnlyList<SalaryChangeDto> Changes { get; init; }
}

public sealed record SalaryChangeRequest
{
    public required decimal NewAmount { get; init; }

    public required string Currency { get; init; }

    public required SalaryPeriod Period { get; init; }

    public required DateOnly EffectiveDate { get; init; }

    public required SalaryChangeType ChangeType { get; init; }

    public string? Reason { get; init; }

    // Whoever is proposing the change, signing it, where the chain asks for one. An
    // uploaded ApprovalSignature file, as POST /approvals takes, and required only by
    // the chain rather than by this request.
    public Guid? SignatureFileId { get; init; }
}

public sealed record SalaryChangeResult
{
    public required CompensationOutcome Outcome { get; init; }

    public SalaryChangeDto? Change { get; init; }

    // Why it was refused, when the approval engine knows something the outcome alone
    // cannot say. Not the business reason for the change — that is on the request and on
    // SalaryChangeDto, and this one only ever appears on a failure.
    public string? FailureReason { get; init; }

    public bool Succeeded => Outcome == CompensationOutcome.Succeeded;

    public static SalaryChangeResult Failed(
        CompensationOutcome outcome,
        string? failureReason = null) =>
        new() { Outcome = outcome, FailureReason = failureReason };

    public static SalaryChangeResult Ok(SalaryChangeDto change) =>
        new() { Outcome = CompensationOutcome.Succeeded, Change = change };
}

// Pay, as a history rather than a figure.
//
// Nothing here stores "the current salary". It is derived from the approved changes
// and the day it is asked for, which is what makes a future-dated raise possible at
// all: the row exists and is approved, and simply is not in force yet.
public interface ICompensationService
{
    // Null when this viewer may not see that person's pay — the same answer as an
    // employee who does not exist, so an id cannot be confirmed by guessing it.
    Task<CompensationDto?> ForAsync(
        Guid employeeId, Viewer viewer, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SalaryChangeDto>?> HistoryAsync(
        Guid employeeId, Viewer viewer, CancellationToken cancellationToken = default);

    Task<MyCompensationDto?> MineAsync(CancellationToken cancellationToken = default);

    // Everyone whose pay this viewer may see. Narrowed by the same employee-reach
    // rule the rest of the product uses, so a line manager sees their own team and
    // nobody else's.
    Task<PagedResult<CompensationRecordDto>> ListAsync(
        PagedQuery query, Viewer viewer, CancellationToken cancellationToken = default);

    Task<SalaryChangeResult> RequestAsync(
        Guid employeeId,
        SalaryChangeRequest request,
        Viewer viewer,
        CancellationToken cancellationToken = default);

    Task<SalaryChangeResult> WithdrawAsync(
        Guid employeeId,
        Guid changeId,
        Viewer viewer,
        CancellationToken cancellationToken = default);

    // The figure somebody was hired on, written at intake. Not approved by anybody:
    // the offer was the decision, and there is nobody left to ask.
    //
    // A null currency takes the company's own, so the two intake paths do not each
    // keep a copy of that lookup.
    Task<SalaryChangeResult> RecordStartingAsync(
        Guid employeeId,
        decimal amount,
        string? currency,
        SalaryPeriod period,
        DateOnly effectiveDate,
        CancellationToken cancellationToken = default);
}
