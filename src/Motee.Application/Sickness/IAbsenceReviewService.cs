using Motee.Domain.Authorization;
using Motee.Domain.Sickness;

namespace Motee.Application.Sickness;

// Each company's own absence rules.
//
// A company that has never opened the screen reads back the defaults the product has
// always used, so the page never opens blank and saving it unchanged never quietly
// changes how a score is worked out.
public interface ISicknessSettingsService
{
    Task<SicknessSettingsDto> SettingsAsync(CancellationToken cancellationToken = default);

    Task<SicknessSettingsResult> SaveSettingsAsync(
        SicknessSettingsDto settings,
        CancellationToken cancellationToken = default);

    // What a purge would take: how many absences, how many attachments, and the range of
    // dates. Read before the button is pressed, because what follows cannot be undone.
    Task<SicknessPurgeTally> RetentionPreviewAsync(
        CancellationToken cancellationToken = default);

    // Take it. Clears the written medical detail and deletes the attachments from every
    // absence past the company's retention period, keeping the person, the dates, the
    // kind and everything a published figure was derived from.
    //
    // Returns what it actually took, which is the preview's figures unless somebody
    // changed a record in between.
    Task<SicknessPurgeTally> PurgeRetainedDetailAsync(
        CancellationToken cancellationToken = default);
}

// Absence review cases: HR managing somebody's attendance.
//
// Every method takes a viewer, and it is not optional. A case names a person, a score, an
// outcome and whether disability was a factor — so who may read one is at least as
// sensitive as the absences it was opened over, which the sickness register already
// narrows. Out of reach reads as not found rather than as a refusal: "you may not see
// this review" confirms it exists, which on an attendance case is most of what somebody
// fishing wanted.
public interface IAbsenceReviewService
{
    Task<IReadOnlyList<AbsenceReviewDto>> ListAsync(
        AbsenceReviewQuery query,
        Viewer viewer,
        CancellationToken cancellationToken = default);

    Task<AbsenceReviewResult> OpenAsync(
        AbsenceReviewRequest request,
        Viewer viewer,
        CancellationToken cancellationToken = default);

    // A patch rather than a replacement: the screen saves one part of a case at a time —
    // a consideration ticked, a note written, a status moved — and sending the whole
    // case back on every one of those would make two officers working the same case
    // overwrite each other's fields.
    Task<AbsenceReviewResult> UpdateAsync(
        Guid id,
        AbsenceReviewUpdate update,
        Viewer viewer,
        CancellationToken cancellationToken = default);
}

public sealed record AbsenceReviewQuery
{
    public ReviewCaseStatus? Status { get; init; }

    public Guid? EmployeeId { get; init; }
}

public sealed record AbsenceReviewRequest
{
    public required Guid EmployeeId { get; init; }

    public required ReviewTrigger Trigger { get; init; }

    // The band and score as they stand now, so the case still reads correctly after the
    // person's absences change underneath it.
    public BradfordAction? Action { get; init; }

    public decimal? ScoreAtOpen { get; init; }

    public DateOnly? DueDate { get; init; }

    public IReadOnlyList<Guid> RecordIds { get; init; } = [];
}

// Every field optional: what is sent is what changes.
public sealed record AbsenceReviewUpdate
{
    public ReviewCaseStatus? Status { get; init; }

    public ReviewConsiderations? Considerations { get; init; }

    public ReviewOutcome? Outcome { get; init; }

    public string? OutcomeNotes { get; init; }

    public DateOnly? DueDate { get; init; }

    public IReadOnlyList<Guid>? RecordIds { get; init; }
}

public sealed record AbsenceReviewDto
{
    public required Guid Id { get; init; }

    public required Guid EmployeeId { get; init; }

    // Resolved on read, so a rename cannot leave a stale label on a case.
    public required string EmployeeName { get; init; }

    public required ReviewTrigger Trigger { get; init; }

    public BradfordAction? Action { get; init; }

    public decimal? ScoreAtOpen { get; init; }

    public required ReviewCaseStatus Status { get; init; }

    public required IReadOnlyList<Guid> RecordIds { get; init; }

    public required ReviewConsiderations Considerations { get; init; }

    public ReviewOutcome? Outcome { get; init; }

    public string? OutcomeNotes { get; init; }

    public DateOnly? DueDate { get; init; }

    // Who is carrying the case, by name.
    public string? Owner { get; init; }

    public required DateTimeOffset OpenedAt { get; init; }

    public string? ClosedBy { get; init; }

    public DateTimeOffset? ClosedAt { get; init; }
}

public enum AbsenceReviewOutcome
{
    Succeeded,
    NotFound,
    EmployeeNotFound,
    Refused,
}

public sealed record AbsenceReviewResult
{
    public required AbsenceReviewOutcome Outcome { get; init; }

    public AbsenceReviewRefusal Refusal { get; init; } = AbsenceReviewRefusal.None;

    public AbsenceReviewDto? Review { get; init; }

    public bool Succeeded => Outcome == AbsenceReviewOutcome.Succeeded;

    public static AbsenceReviewResult Failed(AbsenceReviewOutcome outcome) =>
        new() { Outcome = outcome };

    public static AbsenceReviewResult Refused(AbsenceReviewRefusal refusal) =>
        new() { Outcome = AbsenceReviewOutcome.Refused, Refusal = refusal };

    public static AbsenceReviewResult Ok(AbsenceReviewDto review) =>
        new() { Outcome = AbsenceReviewOutcome.Succeeded, Review = review };
}

public sealed record SicknessSettingsDto
{
    public required BradfordSettingsDto Bradford { get; init; }

    public required int LongTermDays { get; init; }

    public required int OhTriggerDays { get; init; }

    public required int RetentionMonths { get; init; }
}

public sealed record BradfordSettingsDto
{
    public required int WindowWeeks { get; init; }

    public required bool MergeAcrossNonWorkingDays { get; init; }

    public required bool HalfDaysAsHalf { get; init; }

    public required bool HonourExclusions { get; init; }

    public required IReadOnlyList<BradfordThreshold> Thresholds { get; init; }
}

public sealed record SicknessSettingsResult
{
    public SicknessSettingsRefusal Refusal { get; init; } = SicknessSettingsRefusal.None;

    public SicknessSettingsDto? Settings { get; init; }

    public bool Succeeded => Refusal == SicknessSettingsRefusal.None;

    public static SicknessSettingsResult Refused(SicknessSettingsRefusal refusal) =>
        new() { Refusal = refusal };

    public static SicknessSettingsResult Ok(SicknessSettingsDto settings) =>
        new() { Settings = settings };
}
