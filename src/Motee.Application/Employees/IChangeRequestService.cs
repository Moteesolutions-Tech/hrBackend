using Motee.Application.Common;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Domain.Skills;

namespace Motee.Application.Employees;

// Employees asking for their own details to be corrected, and HR deciding.
//
// Separate from IEmployeeService, which owns the record. This owns the asking: who may
// raise one, which fields may be named, and what approving actually does — which is to
// write the field through the ProfileFields whitelist rather than to remember a decision
// somewhere a later reader has to know to consult.
public interface IChangeRequestService
{
    // The fields an employee may ask about, with their labels and current values for
    // that employee. Served rather than hardcoded in the client, because a field the
    // form offers that the backend will refuse is a request somebody cannot finish.
    Task<IReadOnlyList<RequestableFieldDto>> FieldsAsync(
        CancellationToken cancellationToken = default);

    // The signed-in employee asking about their own record. There is no parameter for
    // whose record: an employee cannot raise one against somebody else, and leaving the
    // subject out of the signature is what makes that impossible rather than checked.
    // Asking for one of the profile's lists to change: a qualification added, a degree
    // grade corrected, a language removed. Their own profile only, like RaiseAsync.
    //
    // The proposed row is held as sent and applied at approval, which is also where it is
    // validated against its kind — so a reviewer sees what was asked for even when it
    // turns out to be unapplicable, rather than the request being refused at the point
    // somebody tried to explain themselves.
    Task<ChangeRequestResult> RaiseRecordAsync(
        RaiseRecordChangeRequest request,
        CancellationToken cancellationToken = default);

    Task<ChangeRequestResult> RaiseAsync(
        RaiseChangeRequest request,
        CancellationToken cancellationToken = default);

    // Taken back before anybody decided. Theirs to withdraw, so the service checks the
    // caller raised it.
    Task<ChangeRequestResult> WithdrawAsync(
        Guid id,
        CancellationToken cancellationToken = default);

    // The caller's own log, newest first. No parameter for whose, for the same reason
    // RaiseAsync has none.
    Task<IReadOnlyList<ChangeRequestDto>> MineAsync(
        CancellationToken cancellationToken = default);

    // One employee's log, for HR reading a profile. Reach is checked at the API edge,
    // the same way the profile and guarantors reads are — the module permission says
    // somebody may read an employee, not which one.
    Task<IReadOnlyList<ChangeRequestDto>> ForEmployeeAsync(
        Guid employeeId,
        CancellationToken cancellationToken = default);

    // The queue and the two decisions take a Viewer, and it is not optional.
    //
    // This module is gated on Edit of organization.employees, which the seeded Line
    // Manager level holds with reach over their own reports. Nothing used to narrow the
    // queue, so it listed every pending request in the company — and the requestable
    // fields include the bank and identity blocks, which makes that everybody's account
    // number waiting to be changed.
    //
    // The decisions needed it more than the queue did: approving writes the field onto
    // the employee's record, so an unnarrowed approve is a write to somebody else's bank
    // details by anybody holding the module.
    //
    // The queue. Pending by default, because that is the only status anybody has to
    // act on.
    Task<PagedResult<ChangeRequestDto>> ListAsync(
        ChangeRequestQuery query,
        Viewer viewer,
        CancellationToken cancellationToken = default);

    // Applies the change to the employee record, then marks the request decided. In one
    // transaction: a request recorded as approved whose field never changed is worse
    // than a failure, because nothing afterwards will notice.
    Task<ChangeRequestResult> ApproveAsync(
        Guid id,
        Viewer viewer,
        string? note = null,
        CancellationToken cancellationToken = default);

    Task<ChangeRequestResult> RejectAsync(
        Guid id,
        string reason,
        Viewer viewer,
        CancellationToken cancellationToken = default);
}

public enum ChangeRequestOutcome
{
    Succeeded,
    NotFound,

    // The signed-in account has no employee record, so it cannot raise one. The owner
    // is permanently in this state.
    NoEmployeeRecord,

    // Not the person who raised it.
    NotTheRequester,

    // Already decided. A second decision would record two people ruling on one thing.
    AlreadyDecided,

    // A field outside ProfileFields.Catalogue. Covers both a typo and an attempt to
    // name something nobody may request, and says the same thing to each — the catalogue
    // is public, so there is nothing to learn from a sharper message.
    FieldNotRequestable,

    // Already a pending request on that field for that employee. Two would leave the
    // queue with a decision to make twice and the second silently overwriting the first.
    AlreadyPending,

    // The requested value is the one already on the record.
    NoChange,

    ReasonRequired,

    ReasonTooLong,

    // A rejection with nothing said. Being told no without being told why sends
    // somebody to HR to ask.
    NoteRequired,

    // The file id is not this tenant's, or not a change-request attachment.
    UnknownFile,

    // The value cannot go in the column: too long, not a date, a date that cannot be
    // true, or a required field being cleared. Caught at approval, which is the moment
    // it would otherwise reach the record.
    ValueRefused,

    // A record request whose payload does not describe the kind it claims — a
    // qualification with no title, a skill naming no skill, a language with no language.
    RecordRefused,

    // The row a change or removal names is not on this employee's profile. Checked at
    // approval as well as at raising: HR or the employee may have deleted it meanwhile,
    // and applying to a row that is gone would silently create one.
    RecordNotFound,

    // The proposed row is past the size cap. The payload is held opaquely until approval,
    // so nothing else would notice a large one going in.
    PayloadTooLarge,
}

public sealed record ChangeRequestQuery : PagedQuery
{
    public ChangeRequestStatus? Status { get; init; } = ChangeRequestStatus.Pending;

    public Guid? EmployeeId { get; init; }
}

public sealed record RaiseChangeRequest
{
    public required string Field { get; init; }

    // Null clears an optional field, which is a legitimate request: a preferred name or
    // a second phone number can stop being true.
    public string? RequestedValue { get; init; }

    public required string Reason { get; init; }

    public Guid? FileId { get; init; }
}

// Asking for a row on one of the profile's lists to be added, changed or removed.
//
// Separate from RaiseChangeRequest because the two have almost nothing in common beyond
// the reason and the attachment: one names a field and a value, the other a list, an
// action and a row. Folding them into one record would mean six properties of which
// three are always null, and no way to say which three.
public sealed record RaiseRecordChangeRequest
{
    public required ProfileRecordKind Kind { get; init; }

    public required ProfileRecordAction Action { get; init; }

    // The row to change or remove. Left null on an addition.
    public Guid? RecordId { get; init; }

    // The proposed row. Only the fields an employee may set — never an id, a tenant or an
    // employee, which the server fills in. Left null on a removal.
    public ProfileRecordPayload? Record { get; init; }

    public required string Reason { get; init; }

    public Guid? FileId { get; init; }
}

// The proposed row, as the employee may describe it.
//
// One record for all four kinds rather than four, because what reaches the API is one
// JSON object and the kind beside it says which fields matter. Each is validated against
// its kind at approval — a qualification needs a title, a skill needs a skill id — so an
// irrelevant field being set is ignored rather than refused.
//
// Deliberately carries no Id, TenantId or EmployeeId. A payload that could name its own
// employee would be a way to write onto somebody else's profile through the approval,
// which is the one thing this whole path must not allow.
public sealed record ProfileRecordPayload
{
    // ── qualification ──
    public QualificationKind? QualificationKind { get; init; }

    public string? Title { get; init; }

    public string? Institution { get; init; }

    public string? FieldOfStudy { get; init; }

    public string? Grade { get; init; }

    public DateOnly? AwardedOn { get; init; }

    public DateOnly? ExpiresOn { get; init; }

    // The certificate. Not the verification status, which is HR's judgement of the
    // evidence and never the claimant's to set.
    public Guid? DocumentFileId { get; init; }

    // ── language ──
    public string? Language { get; init; }

    public LanguageProficiency? LanguageProficiency { get; init; }

    // ── career aspiration ──
    public string? Aspiration { get; init; }

    public string? TargetRole { get; init; }

    public AspirationTimeframe? Timeframe { get; init; }

    public AspirationMobility? Mobility { get; init; }

    public string? DevelopmentNeeds { get; init; }

    // ── skill ──
    public Guid? SkillId { get; init; }

    public SkillProficiency? SkillProficiency { get; init; }

    // ── work pattern ──
    //
    // Either one of the company's patterns by id, or a week of their own hours. Both set
    // is refused at approval rather than silently preferring one: somebody asking for
    // the late shift and for half past nine on Mondays has asked two different things.

    public Guid? WorkScheduleId { get; init; }

    public IReadOnlyDictionary<string, Attendance.WorkingHoursDto>? Days { get; init; }

    public int? BreakMinutes { get; init; }

    public int? GraceMinutes { get; init; }

    // ── shared ──
    public string? Notes { get; init; }
}

public sealed record RequestableFieldDto
{
    public required string Key { get; init; }

    public required string Label { get; init; }

    // personal, contact, address, emergency — matching the groups the profile screen
    // already draws.
    public required ProfileFieldGroup Group { get; init; }

    // What the field holds for the caller right now, so the form can show it beside the
    // box without a second read per field.
    public string? CurrentValue { get; init; }
}

public sealed record ChangeRequestDto
{
    public required Guid Id { get; init; }

    public required Guid EmployeeId { get; init; }

    public required string EmployeeName { get; init; }

    // Null on a record request, which is about a list rather than a field.
    public string? Field { get; init; }

    // Resolved from the catalogue on the way out, so the log reads "Preferred name"
    // rather than "preferredName" and the wording lives in one place. On a record
    // request it reads from the kind and action — "Add a qualification".
    public required string Label { get; init; }

    public string? CurrentValue { get; init; }

    public string? RequestedValue { get; init; }

    // ── set on a record request, null on a field request ──

    public ProfileRecordKind? RecordKind { get; init; }

    public ProfileRecordAction? RecordAction { get; init; }

    public Guid? RecordId { get; init; }

    // The proposed row, parsed back out for the reviewer. Null on a removal, and null if
    // the stored JSON cannot be read — a payload nobody can parse should leave the
    // request reviewable rather than make the queue unopenable.
    public ProfileRecordPayload? Record { get; init; }

    public required string Reason { get; init; }

    public Guid? FileId { get; init; }

    // Signed on read, like every other file link here. The bucket is private, so a URL
    // kept in the database would be a broken link with a delay on it.
    public string? FileUrl { get; init; }

    public required ChangeRequestStatus Status { get; init; }

    public string? RequestedByName { get; init; }

    public required DateTimeOffset RequestedAt { get; init; }

    public string? DecidedByName { get; init; }

    public DateTimeOffset? DecidedAt { get; init; }

    public string? DecisionNote { get; init; }
}

public sealed record ChangeRequestResult
{
    public required ChangeRequestOutcome Outcome { get; init; }

    public ChangeRequestDto? Request { get; init; }

    // Why a value was refused, in words, when the outcome alone cannot say — "Date of
    // birth cannot be in the future" rather than "value refused". Whoever has to fix it
    // needs the sentence, not the category.
    public string? Reason { get; init; }

    public bool Succeeded => Outcome == ChangeRequestOutcome.Succeeded;

    public static ChangeRequestResult Failed(
        ChangeRequestOutcome outcome,
        string? reason = null) =>
        new() { Outcome = outcome, Reason = reason };

    public static ChangeRequestResult Ok(ChangeRequestDto request) =>
        new() { Outcome = ChangeRequestOutcome.Succeeded, Request = request };
}
