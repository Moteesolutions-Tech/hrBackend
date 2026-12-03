using Motee.Domain.Attendance;
using Motee.Domain.Authorization;

namespace Motee.Application.Attendance;

// The two attendance settings and the prompts one of them produces.
//
// Both reads answer with defaults rather than nothing for a company that has never
// opened the screen: an empty response would render the form blank instead of showing
// what currently applies, and "nothing is configured" is itself a configuration worth
// displaying.
public interface IAttendancePolicyService
{
    Task<DeductionPolicyDto> DeductionPolicyAsync(CancellationToken cancellationToken = default);

    Task<AttendancePolicyResult<DeductionPolicyDto>> SaveDeductionPolicyAsync(
        DeductionPolicyRequest request,
        CancellationToken cancellationToken = default);

    Task<PresenceSettingsDto> PresenceSettingsAsync(CancellationToken cancellationToken = default);

    Task<AttendancePolicyResult<PresenceSettingsDto>> SavePresenceSettingsAsync(
        PresenceSettingsRequest request,
        CancellationToken cancellationToken = default);

    // Prompts awaiting an answer from the signed-in employee. Anything already past its
    // window is marked missed on the way out, because nothing else will go back and do
    // it — a prompt nobody closed would sit pending for ever and keep the stretch out
    // of both the active and inactive columns.
    Task<IReadOnlyList<PresencePromptDto>> MyPromptsAsync(
        Guid employeeId,
        CancellationToken cancellationToken = default);

    Task<AttendancePolicyResult<PresencePromptDto>> RespondAsync(
        Guid employeeId,
        Guid promptId,
        CancellationToken cancellationToken = default);

    // What happened across a day, per employee, narrowed to the viewer's reach: a
    // presence log is a record of who was at their desk, which is as much a fact about
    // people as their attendance.
    Task<IReadOnlyList<PresenceDayDto>> LogAsync(
        Viewer viewer,
        DateOnly? on = null,
        CancellationToken cancellationToken = default);
}

public enum AttendancePolicyOutcome
{
    Succeeded,
    NotFound,
    Refused,

    // Responding to somebody else's prompt.
    NotYours,

    // Responding to one already answered, or one whose window has closed. Not an error
    // worth hiding: the screen should say the prompt expired rather than appear to
    // accept a late answer.
    AlreadyClosed,
}

public sealed record DeductionRuleDto
{
    public required bool Enabled { get; init; }

    public required DeductionBasis Basis { get; init; }

    public required decimal Amount { get; init; }
}

public sealed record DeductionPolicyRequest
{
    public int GraceMinutes { get; init; } = 10;

    public string? Currency { get; init; }

    public DeductionRuleDto? Late { get; init; }

    public DeductionRuleDto? Absence { get; init; }

    public DeductionRuleDto? EarlyDeparture { get; init; }
}

public sealed record DeductionPolicyDto
{
    public required int GraceMinutes { get; init; }

    public string? Currency { get; init; }

    public required DeductionRuleDto Late { get; init; }

    public required DeductionRuleDto Absence { get; init; }

    public required DeductionRuleDto EarlyDeparture { get; init; }

    // Whether anybody has set this, so the screen can say "defaults" rather than
    // implying somebody chose them.
    public required bool Saved { get; init; }

    public DateTimeOffset? UpdatedAt { get; init; }
}

public sealed record PresenceSettingsRequest
{
    public bool Enabled { get; init; }

    public int IntervalMinMinutes { get; init; } = 15;

    public int IntervalMaxMinutes { get; init; } = 30;

    public int ResponseWindowSeconds { get; init; } = 60;

    public int MissThreshold { get; init; } = 2;

    public bool PauseDuringBreaks { get; init; } = true;
}

public sealed record PresenceSettingsDto
{
    public required bool Enabled { get; init; }

    public required int IntervalMinMinutes { get; init; }

    public required int IntervalMaxMinutes { get; init; }

    public required int ResponseWindowSeconds { get; init; }

    public required int MissThreshold { get; init; }

    public required bool PauseDuringBreaks { get; init; }

    public required bool Saved { get; init; }

    public DateTimeOffset? UpdatedAt { get; init; }
}

public sealed record PresencePromptDto
{
    public required Guid Id { get; init; }

    public required Guid EmployeeId { get; init; }

    public string? EmployeeName { get; init; }

    public required DateOnly SessionDate { get; init; }

    public required DateTimeOffset TriggeredAt { get; init; }

    public DateTimeOffset? RespondedAt { get; init; }

    public required PresencePromptOutcome Outcome { get; init; }

    public required int ResponseWindowSeconds { get; init; }

    // When it stops being answerable, so a client can count down rather than compute
    // the deadline itself and disagree by a second.
    public required DateTimeOffset ExpiresAt { get; init; }
}

public sealed record PresenceDayDto
{
    public required Guid EmployeeId { get; init; }

    public string? EmployeeName { get; init; }

    public required DateOnly SessionDate { get; init; }

    public required int TotalPrompts { get; init; }

    public required int Confirmed { get; init; }

    public required int Missed { get; init; }

    // Still waiting on an answer — neither confirmed nor missed, which is a third
    // column the screen has to show rather than fold into one of the others.
    public required int Pending { get; init; }

    // The longest unbroken run of missed prompts, and whether it reached the threshold.
    // Reported rather than a bare "inactive" flag, because "three in a row" is what a
    // manager needs to decide whether to ask about it.
    public required int LongestMissedRun { get; init; }

    public required bool LoggedInactive { get; init; }
}

public sealed record AttendancePolicyResult<T>
{
    public required AttendancePolicyOutcome Outcome { get; init; }

    public T? Value { get; init; }

    public AttendancePolicyRefusal Refusal { get; init; }

    public bool Succeeded => Outcome == AttendancePolicyOutcome.Succeeded;

    public static AttendancePolicyResult<T> Failed(AttendancePolicyOutcome outcome) =>
        new() { Outcome = outcome };

    public static AttendancePolicyResult<T> Refused(AttendancePolicyRefusal refusal) =>
        new() { Outcome = AttendancePolicyOutcome.Refused, Refusal = refusal };

    public static AttendancePolicyResult<T> Ok(T value) =>
        new() { Outcome = AttendancePolicyOutcome.Succeeded, Value = value };
}
