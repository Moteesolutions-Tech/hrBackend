using Motee.Application.Common;
using Motee.Domain.Authorization;
using Motee.Domain.Sickness;

namespace Motee.Application.Sickness;

// Sickness and absence.
//
// Sickness used to be one leave type among many. It has its own records now
// because it needs things leave does not: a fit-note clock, a return-to-work
// conversation, a Bradford score, and a confidentiality rule — a manager is
// entitled to know somebody is off, and not to know what is wrong with them.
//
// Three things are derived rather than stored, each because storing them was
// the bug:
//
//   Fit-note status. Written once when the absence is reported, it says
//   "self-certified" forever, so a three-day absence that becomes three weeks
//   never reaches the list of notes to chase.
//
//   The Bradford score. A stored score is one edit away from a number nobody
//   can reproduce from the absences underneath it — and this number gets
//   quoted at people in meetings.
//
//   Whether a return-to-work is overdue. A date and a policy, not a flag.
//
// canViewMedical is resolved at the API edge, from the module's own data
// scope: Edit on time-payroll.sickness with reach beyond the holder's own
// team. Without it the clinical category and the employee's own words are
// withheld, which is the §10.8 rule the frontend applies too.
//
// The Viewer every read takes answers the other half of the question, and the two are
// not interchangeable. canViewMedical decides what is shown of an absence; the Viewer
// decides whose absences there are to show. Only the first existed for a long time, so a
// line manager scoped to their own team could list every absence in the company and open
// any of them by id — without the reason, which is less comfort than it sounds when the
// person, the dates and the Bradford score are all there.
//
// Required rather than defaulted: a default would be read by every new call site that
// forgot it, and reading the whole company is the failure that would not announce itself.
public interface ISicknessService
{
    // includeReasonDetail is not the same question as canViewMedical, and the split is
    // the point of it. The category — flu, injury, a mental health absence — is on the
    // register, because a register that cannot be grouped by reason cannot be managed.
    // The employee's own words are not, on any list or any read by id: they come back
    // only from MedicalDetailAsync, which records who read them.
    //
    // True on exactly one path: somebody reading their own absences, where there is
    // nobody to account to.
    Task<PagedResult<SicknessRecordDto>> ListAsync(
        SicknessQuery query,
        Viewer viewer,
        bool canViewMedical = false,
        bool includeReasonDetail = false,
        CancellationToken cancellationToken = default);

    Task<SicknessRecordDto?> GetAsync(
        Guid id,
        Viewer viewer,
        bool canViewMedical = false,
        bool includeReasonDetail = false,
        CancellationToken cancellationToken = default);

    // What the employee wrote about why they were off, and a row in the audit trail
    // saying who read it.
    //
    // Its own endpoint rather than a field on the record, because an access that is
    // logged has to be an access somebody performed. When the detail rides along on
    // every list and every read, the log would say "HR opened the absence register" —
    // which is not a record of anybody reading anything in particular, and it is the only
    // field on this table where the question "who has read this" has a real answer
    // somebody may one day have to give.
    //
    // Null when the absence is out of reach or does not exist. The caller checks the
    // medical grant before asking; the reach check is here.
    Task<MedicalDetailDto?> MedicalDetailAsync(
        Guid id,
        Viewer viewer,
        CancellationToken cancellationToken = default);

    // The figures every sickness screen shows. One read, so the records page,
    // the dashboard tile and the alerts page cannot disagree about how many
    // days the company lost.
    // canViewMedical decides one thing only: whether the breakdown by reason comes back
    // at all. Every other figure is a count of days and people, which the module's own
    // permission already covers. The same rule the record read applies — see
    // SicknessRecordDto.MedicalDetailWithheld.
    Task<SicknessSummaryDto> SummaryAsync(
        SicknessSummaryQuery query,
        Viewer viewer,
        bool canViewMedical = false,
        CancellationToken cancellationToken = default);

    // What needs chasing: fit notes outstanding, return-to-works overdue,
    // absences that have become long-term.
    Task<IReadOnlyList<SicknessAlertDto>> AlertsAsync(
        Viewer viewer,
        CancellationToken cancellationToken = default);

    Task<SicknessResult> ReportAsync(
        SicknessRequest request,
        CancellationToken cancellationToken = default);

    // Somebody reporting their own absence, which is how most absences start: the
    // person phones in ill, or opens the app at seven in the morning to say so.
    //
    // Recorded as Source.Self and against the caller's own record - the id is never an
    // argument, so there is no shape of this call that reports somebody else sick.
    // Every other rule is the one HR's own route applies: an overlapping spell is still
    // refused, and the return-to-work still opens.
    Task<SicknessResult> ReportMineAsync(
        SelfSicknessRequest request,
        CancellationToken cancellationToken = default);

    // Their own absences, and only theirs.
    //
    // The self-service screen filtered the whole company's register in the browser and
    // was gated on the module's View permission to do it — so an employee could report
    // themselves ill and then not see the record, and the only way to let them see it was
    // to hand them everybody else's medical history. The id is never an argument, so
    // there is no shape of this call that reads somebody else's.
    //
    // Medical detail comes back in full. It is theirs: they typed it, about themselves,
    // and withholding it from the person it is about would be theatre.
    Task<PagedResult<SicknessRecordDto>> ListMineAsync(
        SicknessQuery query,
        CancellationToken cancellationToken = default);

    // Their own fit note, sent by them.
    //
    // A fit note comes from the employee's GP and is chased from the employee, so needing
    // Edit on the whole sickness module to attach one meant the person holding the note
    // had to email it to somebody who could. Refused unless the absence is their own.
    Task<SicknessResult> AddMyDocumentAsync(
        Guid id,
        SicknessDocumentRequest request,
        CancellationToken cancellationToken = default);

    // "I am back." Closes their own absence and opens the return-to-work.
    //
    // The person who knows they have returned is the person who returned, and making them
    // wait for somebody with Edit on the module means the absence reads as ongoing —
    // which is what drives the chasing, the fit-note reminders and the sick-pay figures.
    //
    // Only the closing. Whether the return-to-work conversation happened stays with the
    // manager: somebody recording their own interview as held is the one thing this must
    // not allow.
    Task<SicknessResult> ReturnMineAsync(
        Guid id,
        ReturnRequest request,
        CancellationToken cancellationToken = default);

    Task<SicknessResult> UpdateAsync(
        Guid id,
        SicknessRequest request,
        CancellationToken cancellationToken = default);

    Task<SicknessResult> ApproveAsync(Guid id, CancellationToken cancellationToken = default);

    Task<SicknessResult> RejectAsync(
        Guid id,
        string reason,
        CancellationToken cancellationToken = default);

    Task<SicknessResult> CancelAsync(
        Guid id,
        string reason,
        CancellationToken cancellationToken = default);

    // They are back. Closes the absence and opens the return-to-work.
    Task<SicknessResult> ReturnAsync(
        Guid id,
        ReturnRequest request,
        CancellationToken cancellationToken = default);

    Task<SicknessResult> CompleteReturnToWorkAsync(
        Guid id,
        ReturnToWorkRequest request,
        CancellationToken cancellationToken = default);

    Task<SicknessResult> AddDocumentAsync(
        Guid id,
        SicknessDocumentRequest request,
        CancellationToken cancellationToken = default);

    // Take an absence out of the Bradford score, with a reason and a name
    // against it. Required by the Equality Act for disability- and
    // pregnancy-related absence, and recorded rather than silently applied so
    // the decision can be reviewed.
    Task<SicknessResult> ExcludeAsync(
        Guid id,
        ExclusionRequest request,
        CancellationToken cancellationToken = default);

    Task<SicknessResult> ClearExclusionAsync(
        Guid id,
        CancellationToken cancellationToken = default);

    // ── Bradford ────────────────────────────────────────────────────────────

    Task<BradfordDto> BradfordAsync(
        Guid employeeId,
        Viewer viewer,
        CancellationToken cancellationToken = default);

    // Everybody with a score, worst first. The board HR works from.
    Task<IReadOnlyList<BradfordRowDto>> BradfordBoardAsync(
        BradfordBoardQuery query,
        Viewer viewer,
        CancellationToken cancellationToken = default);
}

public sealed record SicknessRecordDto
{
    public required Guid Id { get; init; }

    public required Guid EmployeeId { get; init; }

    public required string EmployeeName { get; init; }

    public string? DepartmentName { get; init; }

    public Guid? ManagerId { get; init; }

    public required SicknessKind Kind { get; init; }

    public required DateOnly StartDate { get; init; }

    public required DayPortion StartPortion { get; init; }

    public TimeOnly? LeftWorkAt { get; init; }

    public DateOnly? EndDate { get; init; }

    public required DayPortion EndPortion { get; init; }

    public required bool OvernightShift { get; init; }

    public DateOnly? ExpectedReturnDate { get; init; }

    // Null when the caller may not see medical detail. Not "Other": a redacted
    // category that looks like a recorded one is worse than an absent field,
    // because a report would count it.
    public SicknessReason? Reason { get; init; }

    // The employee's own words, and only on their own read of their own absences.
    //
    // Everybody else asks GET /sickness/{id}/medical for them, which writes an audit row.
    // A field that comes back on every list cannot be accounted for: the log would say
    // somebody opened the register, which is not a record of reading anything.
    public string? ReasonDetail { get; init; }

    // Whether the category was withheld. Says nothing about ReasonDetail, which is
    // withheld on this read whatever the caller holds.
    public required bool MedicalDetailWithheld { get; init; }

    // Whether there is anything behind the separate read: the employee wrote something.
    // Sent so a screen offers "read what they said" only where there is something to
    // read, rather than logging an access that returns nothing.
    public required bool HasReasonDetail { get; init; }

    public required bool Hospitalised { get; init; }

    public required DateTimeOffset NotifiedAt { get; init; }

    public required SicknessSource Source { get; init; }

    public string? ReportedByName { get; init; }

    public required DateTimeOffset ReportedAt { get; init; }

    public required SicknessApprovalStatus ApprovalStatus { get; init; }

    public required AbsenceState AbsenceState { get; init; }

    // Derived from the length of the absence and the notes on file, so it is
    // right today rather than right on the day it was reported.
    public required FitNoteStatus FitNoteStatus { get; init; }

    public required IReadOnlyList<SicknessDocumentDto> Documents { get; init; }

    // Calendar days, inclusive, running to today while the absence is open.
    public required int SpellDays { get; init; }

    public required decimal WorkingDaysLost { get; init; }

    public required bool LongTerm { get; init; }

    public ProtectedCategory? ExclusionCategory { get; init; }

    public string? ExclusionReason { get; init; }

    public required ReturnToWorkDto ReturnToWork { get; init; }

    public required DateTimeOffset UpdatedAt { get; init; }
}

public sealed record SicknessDocumentDto
{
    public required Guid Id { get; init; }

    public required SicknessDocumentKind Kind { get; init; }

    public required string Name { get; init; }

    public Guid? FileId { get; init; }

    public DateOnly? ValidFrom { get; init; }

    public DateOnly? ValidTo { get; init; }

    public required DateTimeOffset UploadedAt { get; init; }
}

public sealed record ReturnToWorkDto
{
    public required RtwStatus Status { get; init; }

    public DateOnly? ReturnDate { get; init; }

    public DateOnly? LastSickDay { get; init; }

    public required bool InterviewRequired { get; init; }

    public required bool InterviewHeld { get; init; }

    public DateOnly? InterviewDate { get; init; }

    public Guid? InterviewerEmployeeId { get; init; }

    public string? InterviewerName { get; init; }

    public required bool SafeToReturn { get; init; }

    public string? Notes { get; init; }

    public required bool AdjustmentsRecommended { get; init; }

    public required bool OhReferralRecommended { get; init; }

    public DateTimeOffset? CompletedAt { get; init; }

    // Waiting on somebody, and has been for longer than the policy allows.
    public required bool Overdue { get; init; }
}

public sealed record SicknessQuery : PagedQuery
{
    public Guid? EmployeeId { get; init; }

    public Guid? DepartmentId { get; init; }

    public SicknessApprovalStatus? ApprovalStatus { get; init; }

    public AbsenceState? AbsenceState { get; init; }

    public SicknessKind? Kind { get; init; }

    // Absences touching this window, not only those starting in it — a
    // fortnight already under way belongs in this month's list.
    public DateOnly? From { get; init; }

    public DateOnly? To { get; init; }

    public bool? FitNoteOutstanding { get; init; }

    public bool? ReturnToWorkPending { get; init; }

    public bool? LongTerm { get; init; }

    public string? Search { get; init; }
}

// What the figures are asked about. Both ends of the window, and the two ways a company
// divides itself up.
//
// The window is an overlap, like the register: a spell that began in December and ran
// into January is January absence. A spell crossing either edge is counted whole — the
// figures are about absences, and half an absence is not one.
public sealed record SicknessSummaryQuery
{
    public DateOnly? From { get; init; }

    // Defaults to today. A window with no end would report next month's booked
    // appointments as absence already lost.
    public DateOnly? To { get; init; }

    public Guid? DepartmentId { get; init; }

    public Guid? BranchId { get; init; }
}

// Why somebody was off, in their own words, read deliberately and recorded.
public sealed record MedicalDetailDto
{
    public required Guid Id { get; init; }

    public required Guid EmployeeId { get; init; }

    public required string EmployeeName { get; init; }

    public required SicknessReason? Reason { get; init; }

    public required string? ReasonDetail { get; init; }

    public required bool Hospitalised { get; init; }

    // Said back to the caller, so a screen can tell somebody that opening this was
    // recorded rather than leaving them to find out from an audit report.
    public bool AccessRecorded => true;
}

public sealed record SicknessSummaryDto
{
    public required DateOnly AsOf { get; init; }

    public DateOnly? From { get; init; }

    public DateOnly? To { get; init; }

    public required int Episodes { get; init; }

    // How many different people, which is the figure that says whether an
    // absence problem is widespread or one person having a hard year.
    public required int People { get; init; }

    public required decimal DaysLost { get; init; }

    public required decimal AverageSpellDays { get; init; }

    // Days lost ÷ (headcount × working days in the period).
    public required decimal AbsenceRatePercent { get; init; }

    public required int Ongoing { get; init; }

    public required int AwaitingApproval { get; init; }

    public required int FitNotesOutstanding { get; init; }

    public required int ReturnToWorkDue { get; init; }

    public required CountAndDaysDto LongTerm { get; init; }

    public required CountAndDaysDto ShortTerm { get; init; }

    // ── added for the figures the absence screens draw ──────────────────────

    // The company's currency, once, rather than on every amount below it.
    public required string Currency { get; init; }

    // What the absence actually cost, from the sick-pay engine rather than estimated
    // from a day rate: company scheme pay plus the statutory pay on top of it, over the
    // same window and the same people as every figure above. An estimate from an average
    // salary would be a different number from the one payroll is given, and a cost
    // report that disagrees with payroll is worse than none.
    public required SicknessCostDto Cost { get; init; }

    // Every month an absence touches, in order. Sums to DaysLost, because it is the same
    // walk bucketed as it goes.
    public required IReadOnlyList<SicknessMonthDto> DaysByMonth { get; init; }

    // Null, not empty, for a caller who may not read medical detail — the same rule the
    // record read applies, and empty would read as "no absence had a reason recorded".
    public IReadOnlyList<SicknessReasonDto>? DaysByReason { get; init; }

    // The same figures again, one row per department the caller can see, plus the people
    // in none when there are any. Departments with nobody off are kept at zero: the
    // department that has had no absence at all is the one somebody is looking for, and
    // a missing row reads as a department that does not exist.
    public required IReadOnlyList<SicknessDepartmentDto> ByDepartment { get; init; }
}

public sealed record CountAndDaysDto
{
    public required int Count { get; init; }

    public required decimal Days { get; init; }
}

public sealed record SicknessCostDto
{
    // Paid by the company's own scheme.
    public required decimal CompanyAmount { get; init; }

    // Statutory pay on top of it, not gross statutory pay — see SickPayDayDto.
    public required decimal StatutoryAmount { get; init; }

    public required decimal Total { get; init; }

    // Working days that attracted pay from a scheme step, at any rate including 0%.
    // Lower than DaysLost wherever somebody is off a scheme or past their entitlement,
    // which is the gap that explains the cost.
    public required decimal DaysPaid { get; init; }
}

public sealed record SicknessMonthDto
{
    // "2026-03", sortable as text.
    public required string Month { get; init; }

    // "Mar 2026", for an axis.
    public required string Label { get; init; }

    public required decimal Days { get; init; }
}

public sealed record SicknessReasonDto
{
    public required SicknessReason Reason { get; init; }

    public required string Label { get; init; }

    public required int Episodes { get; init; }

    public required decimal Days { get; init; }
}

// One department's figures, named exactly as the top level names them so a table can be
// drawn from either without a second mapping.
public sealed record SicknessDepartmentDto
{
    // Null for the people in no department.
    public Guid? DepartmentId { get; init; }

    public required string Name { get; init; }

    public required int Episodes { get; init; }

    public required int People { get; init; }

    public required decimal DaysLost { get; init; }

    public required decimal AverageSpellDays { get; init; }

    // Against this department's own headcount, not the company's.
    public required decimal AbsenceRatePercent { get; init; }

    public required int Ongoing { get; init; }

    public required int AwaitingApproval { get; init; }

    public required int FitNotesOutstanding { get; init; }

    public required int ReturnToWorkDue { get; init; }

    public required CountAndDaysDto LongTerm { get; init; }

    public required CountAndDaysDto ShortTerm { get; init; }

    public required SicknessCostDto Cost { get; init; }

    public required IReadOnlyList<SicknessMonthDto> DaysByMonth { get; init; }

    public IReadOnlyList<SicknessReasonDto>? DaysByReason { get; init; }
}

public enum SicknessAlertKind
{
    FitNoteOutstanding,
    ReturnToWorkOverdue,
    LongTermAbsence,
    AwaitingApproval,
}

public sealed record SicknessAlertDto
{
    public required Guid RecordId { get; init; }

    public required Guid EmployeeId { get; init; }

    public required string EmployeeName { get; init; }

    public required SicknessAlertKind Kind { get; init; }

    // A sentence, because it is shown as written.
    public required string Message { get; init; }

    public required bool Urgent { get; init; }

    public required DateOnly StartDate { get; init; }
}

public sealed record BradfordDto
{
    public required Guid EmployeeId { get; init; }

    public required string EmployeeName { get; init; }

    public required DateOnly WindowStart { get; init; }

    public required DateOnly WindowEnd { get; init; }

    public required int Spells { get; init; }

    public required decimal Days { get; init; }

    public required decimal Score { get; init; }

    public required BradfordAction Action { get; init; }

    public required string Band { get; init; }

    public required IReadOnlyList<BradfordEpisodeDto> Episodes { get; init; }

    // What was left out and why. Shown, not hidden: somebody asked about their
    // score deserves the working, and an exclusion that nobody can see is an
    // exclusion nobody can check.
    public required IReadOnlyList<BradfordExclusionDto> Excluded { get; init; }
}

public sealed record BradfordEpisodeDto
{
    public required DateOnly Start { get; init; }

    public required DateOnly End { get; init; }

    public required decimal Days { get; init; }

    public required bool Clipped { get; init; }
}

public sealed record BradfordExclusionDto
{
    public required Guid RecordId { get; init; }

    public required string Reason { get; init; }
}

public sealed record BradfordRowDto
{
    public required Guid EmployeeId { get; init; }

    public required string EmployeeName { get; init; }

    public string? DepartmentName { get; init; }

    public required int Spells { get; init; }

    public required decimal Days { get; init; }

    public required decimal Score { get; init; }

    public required BradfordAction Action { get; init; }

    public required string Band { get; init; }
}

public sealed record BradfordBoardQuery
{
    public Guid? DepartmentId { get; init; }

    // Only people at or above a band, for the "who needs a conversation" list.
    public BradfordAction? AtLeast { get; init; }

    public int Limit { get; init; } = 50;
}

public sealed record SicknessRequest
{
    public required Guid EmployeeId { get; init; }

    public SicknessKind Kind { get; init; } = SicknessKind.Sickness;

    public required DateOnly StartDate { get; init; }

    public DayPortion StartPortion { get; init; } = DayPortion.Full;

    public TimeOnly? LeftWorkAt { get; init; }

    // Set only when they are already back by the time it is logged.
    public DateOnly? EndDate { get; init; }

    public DayPortion EndPortion { get; init; } = DayPortion.Full;

    public bool OvernightShift { get; init; }

    public DateOnly? ExpectedReturnDate { get; init; }

    public SicknessReason Reason { get; init; } = SicknessReason.Other;

    public string? ReasonDetail { get; init; }

    public bool Hospitalised { get; init; }

    public DateTimeOffset? NotifiedAt { get; init; }

    public SicknessSource Source { get; init; } = SicknessSource.Hr;

    public Guid? LinkedRecordId { get; init; }

    // The reporter's own signature, where the absence chain asks for one. An uploaded
    // ApprovalSignature file, as POST /approvals takes, and required only by the chain.
    public Guid? SignatureFileId { get; init; }
}

// Somebody telling the company they are ill.
//
// Deliberately smaller than SicknessRequest. No employee id, because it is always the
// caller; no Source, because it is always Self; and nothing HR decides on a record -
// whether to treat it as hospitalisation, which absence it links to, when it was
// notified - because those are judgements about somebody's absence rather than the
// report of it.
public sealed record SelfSicknessRequest
{
    public SicknessKind Kind { get; init; } = SicknessKind.Sickness;

    public required DateOnly StartDate { get; init; }

    public DayPortion StartPortion { get; init; } = DayPortion.Full;

    // The time they went home, for an absence that began mid-shift.
    public TimeOnly? LeftWorkAt { get; init; }

    // Set only where somebody logs an absence after they are already back.
    public DateOnly? EndDate { get; init; }

    public DayPortion EndPortion { get; init; } = DayPortion.Full;

    public bool OvernightShift { get; init; }

    public DateOnly? ExpectedReturnDate { get; init; }

    public SicknessReason Reason { get; init; } = SicknessReason.Other;

    public string? ReasonDetail { get; init; }

    // Their own signature, where the absence chain asks for one.
    public Guid? SignatureFileId { get; init; }
}

public sealed record ReturnRequest
{
    public required DateOnly LastSickDay { get; init; }

    public DayPortion LastDayPortion { get; init; } = DayPortion.Full;

    // The day they were actually back at a desk. Not always the next day — a
    // Friday finish means a Monday return.
    public DateOnly? ReturnDate { get; init; }
}

public sealed record ReturnToWorkRequest
{
    public bool InterviewHeld { get; init; }

    public DateOnly? InterviewDate { get; init; }

    public Guid? InterviewerEmployeeId { get; init; }

    public required bool SafeToReturn { get; init; }

    public string? Notes { get; init; }

    public bool AdjustmentsRecommended { get; init; }

    public bool OhReferralRecommended { get; init; }
}

public sealed record SicknessDocumentRequest
{
    public required SicknessDocumentKind Kind { get; init; }

    public required string Name { get; init; }

    public Guid? FileId { get; init; }

    public DateOnly? ValidFrom { get; init; }

    public DateOnly? ValidTo { get; init; }
}

public sealed record ExclusionRequest
{
    public required ProtectedCategory Category { get; init; }

    public required string Reason { get; init; }
}

public enum SicknessOutcome
{
    Succeeded,
    NotFound,
    EmployeeNotFound,

    // The draft broke a domain rule; Refusal says which.
    Refused,

    StartDateRequired,
    EndBeforeStart,
    ReasonRequired,
    DocumentNameRequired,

    // An absence over the same days for the same person. Two records for one
    // illness double the days on every figure and square the spell count.
    OverlapsAnother,

    // The sickness chain asks the person reporting the absence to sign a declaration and
    // none was sent. Nothing was recorded: sign and report it again.
    SignatureRequired,

    // The chain asked for evidence the report did not carry — a fit note, in practice.
    // Distinct from SignatureRequired because the two ask for different things, and from
    // every other outcome here because the reporter can fix both.
    CouldNotStartApproval,
}

public sealed record SicknessResult
{
    public required SicknessOutcome Outcome { get; init; }

    public SicknessRecordDto? Record { get; init; }

    public SicknessRefusal Refusal { get; init; }

    // The approval engine's own sentence when it has one, which names the requirement
    // that was not met rather than the category.
    public string? Reason { get; init; }

    public bool Succeeded => Outcome == SicknessOutcome.Succeeded;

    public static SicknessResult Failed(SicknessOutcome outcome, string? reason = null) =>
        new() { Outcome = outcome, Reason = reason };

    public static SicknessResult Refused(SicknessRefusal refusal) =>
        new() { Outcome = SicknessOutcome.Refused, Refusal = refusal };

    public static SicknessResult Ok(SicknessRecordDto record) =>
        new() { Outcome = SicknessOutcome.Succeeded, Record = record };
}
