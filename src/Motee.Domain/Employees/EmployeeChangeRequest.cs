using Motee.Domain.Common;

namespace Motee.Domain.Employees;

// An employee asking for one of their own details to be corrected.
//
// The thing this replaces is worth recording. The profile screen kept change requests
// in a JSON file on the web server — one file, no tenant, no account behind it,
// whole-snapshot writes — and applied an approved change as a client-side "override"
// laid over the employee it had loaded. So a request never reached the employee record
// at all: HR approved it, the browser remembered, and the next person to open the
// profile saw the old value. Two people approving at once lost one of the decisions.
//
// Here the approval writes the field, through the ProfileFields whitelist, and the
// override map stops being needed.
public class EmployeeChangeRequest : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    // Whose record it is about. Always the requester's own — an employee cannot raise
    // one against somebody else, which the service enforces rather than this type.
    public Guid EmployeeId { get; set; }

    // A key from ProfileFields.Catalogue. Stored as the key rather than a label, so a
    // change to the wording does not orphan the history.
    //
    // Null on a record request, where the subject is a whole row rather than one field —
    // see RecordKind below. Exactly one of the two is set, which ChangeRequests.IsCoherent
    // states and the service enforces.
    public string? Field { get; set; }

    public string? RequestedValue { get; set; }

    // ── a request about a whole row, rather than one field ──────────────────
    //
    // A qualification, a language, a career aspiration, a skill. These are lists on
    // somebody's profile, not fields on it, so "change my degree grade" cannot be said as
    // a field key and a value — there is no key for "the grade of the third one down".
    //
    // Null together on a field request. Kept in this table rather than a second one
    // because they are the same thing to everybody who handles them: one queue HR works
    // through, one history an employee reads, one set of decision columns below.

    public ProfileRecordKind? RecordKind { get; set; }

    public ProfileRecordAction? RecordAction { get; set; }

    // Which row, for a change or a removal. Null on an addition, where it does not exist
    // yet. Checked at approval rather than trusted: the row may have gone in the meantime.
    public Guid? RecordId { get; set; }

    // The proposed row, as JSON. Null on a removal, which proposes nothing.
    //
    // Opaque here and parsed at approval, into a shape per kind that carries only the
    // fields an employee may set — never Id, TenantId or EmployeeId. A payload that could
    // name its own employee id would be a way to write onto somebody else's profile.
    public string? RecordPayload { get; set; }

    // What the field held when the request was raised.
    //
    // A snapshot, and deliberately not re-read at approval: it is the record of what the
    // employee was looking at when they said "this is wrong". If HR corrects the field
    // another way in the meantime, the approval still applies the requested value — the
    // request means "make it this", not "change it from that" — and the snapshot shows
    // the reviewer what the employee saw.
    public string? CurrentValue { get; set; }

    public required string Reason { get; set; }

    // Evidence, where the change needs it: a deed poll for a name, a bill for an
    // address. Referenced rather than posted as bytes, like every other attachment.
    public Guid? FileId { get; set; }

    public ChangeRequestStatus Status { get; set; } = ChangeRequestStatus.Pending;

    // The account that raised it, not the employee id. The employee is on the row
    // already, and this answers "who was signed in" — which is the auditable fact.
    public Guid? RequestedByUserId { get; set; }

    public DateTimeOffset RequestedAt { get; set; }

    public Guid? DecidedByUserId { get; set; }

    public DateTimeOffset? DecidedAt { get; set; }

    // Why it was refused, or a note on the approval. Required on a rejection: being
    // told no without being told why sends somebody to HR to ask, which is the cost
    // the field exists to avoid.
    public string? DecisionNote { get; set; }
}

// Which list on the profile a record request is about.
//
// Only the lists that are the employee's own claims about themselves. Background checks
// are deliberately absent: those are the company's evidence about somebody, and letting
// the subject request a change to their own right-to-work result is the one thing the
// record exists to prevent.
public enum ProfileRecordKind
{
    Qualification,
    Language,
    CareerAspiration,
    Skill,

    // The hours somebody is held to. Not a list on their profile like the four above,
    // but here for the same reason they are: it cannot be said as a field key and a
    // value, because a week of start and end times is not something somebody types into
    // a box. There is exactly one per person, so a request about it names no row.
    WorkPattern,
}

public enum ProfileRecordAction
{
    Add,
    Change,
    Remove,
}

public enum ChangeRequestStatus
{
    Pending,
    Approved,
    Rejected,

    // Taken back by the employee before anybody decided. Distinct from rejected: the
    // log should not read as though HR refused something nobody ever ruled on.
    Withdrawn,
}

public static class ChangeRequests
{
    public const int LongestReason = 1000;

    public const int LongestNote = 1000;

    // A decision can only be made on something still waiting for one. Without this,
    // approving twice applies the change twice — harmless for a name, not harmless for
    // the audit trail, which would record two different people deciding the same thing.
    public static bool IsOpen(ChangeRequestStatus status) =>
        status == ChangeRequestStatus.Pending;

    public const int LongestPayload = 8 * 1024;

    // A request is about one field or about one row, never both and never neither.
    //
    // Stated here so a reader of the type can see the rule the two halves above are
    // subject to. The service refuses an incoherent request; this is what it refuses by.
    public static bool IsCoherent(EmployeeChangeRequest request) =>
        (request.Field is not null) ^ (request.RecordKind is not null)
        && (request.RecordKind is null || request.RecordAction is not null)

        // A change or a removal names a row; an addition does not have one yet.
        //
        // A work pattern names none either way. There is one per person, so "which one"
        // has no answer to give, and a request that had to invent a row id would be
        // naming something nothing else in the system knows by that name.
        && (request.RecordAction is not ProfileRecordAction.Add || request.RecordId is null)
        && (request.RecordAction is ProfileRecordAction.Add || request.RecordKind is null
            || request.RecordKind is ProfileRecordKind.WorkPattern
            || request.RecordId is not null)
        && (request.RecordKind is not ProfileRecordKind.WorkPattern
            || request.RecordId is null)

        // And it is always a change. Nobody has no hours to begin with, and nobody may
        // ask to have none: clearing them is HR putting somebody on a shared pattern.
        && (request.RecordKind is not ProfileRecordKind.WorkPattern
            || request.RecordAction is ProfileRecordAction.Change)

        // A removal proposes nothing; the other two propose a row.
        && (request.RecordAction is not ProfileRecordAction.Remove
            || request.RecordPayload is null)
        && (request.RecordAction is ProfileRecordAction.Remove || request.RecordKind is null
            || request.RecordPayload is not null);
}
