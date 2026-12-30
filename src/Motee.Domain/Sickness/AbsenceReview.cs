using Motee.Domain.Common;

namespace Motee.Domain.Sickness;

// A company's own absence rules.
//
// One row per company, holding what the product used to compile in: a Bradford window
// of 52 weeks, the four default bands, and a long-term threshold of 28 days. Every
// company had those whether their written policy agreed or not, and a monitoring
// indicator that disagrees with the policy it is quoted under is worse than no
// indicator.
public class SicknessSettings : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    // Read with the row, written with it, never filtered on. One value object rather
    // than eight columns, because the bands only mean anything together: a window
    // without its thresholds is half a rule.
    public BradfordSettings Bradford { get; set; } = BradfordSettings.Default;

    // Calendar days in one spell before the absence is long-term. Not a scheme setting:
    // this is when an illness to cover for becomes a case to manage, which is the
    // product's own threshold rather than a term of anybody's sick pay.
    public int LongTermDays { get; set; } = 28;

    // Continuous days before an occupational health referral is suggested.
    public int OhTriggerDays { get; set; } = 28;

    // Months to keep a closed absence before anonymising it. Stored and not yet acted
    // on: the sweep that would honour it does not exist, and inventing one that deletes
    // health records is not something to do quietly.
    public int RetentionMonths { get; set; } = 72;

    public Guid? UpdatedByUserId { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

public enum SicknessSettingsRefusal
{
    None,

    // A window of nothing scores nothing; a window of a decade is not a rolling window.
    WindowOutOfRange,

    ThresholdsRequired,

    // A score below the lowest band would have no band, and the screen would show
    // nothing beside it.
    LowestThresholdMustBeZero,

    DuplicateThreshold,

    // Long-term, OH trigger and retention are all counts of days or months. None of
    // them means anything at nought.
    DayCountOutOfRange,
}

public static class SicknessPolicies
{
    // A fortnight to two years. Below that the score is noise; above it the window stops
    // being rolling and the figure never falls.
    public const int ShortestWindowWeeks = 2;

    public const int LongestWindowWeeks = 104;

    public static SicknessSettingsRefusal Check(
        int windowWeeks,
        IReadOnlyList<BradfordThreshold> thresholds,
        int longTermDays,
        int ohTriggerDays,
        int retentionMonths)
    {
        if (windowWeeks is < ShortestWindowWeeks or > LongestWindowWeeks)
        {
            return SicknessSettingsRefusal.WindowOutOfRange;
        }

        if (thresholds.Count == 0)
        {
            return SicknessSettingsRefusal.ThresholdsRequired;
        }

        if (thresholds.Min(threshold => threshold.Min) != 0)
        {
            return SicknessSettingsRefusal.LowestThresholdMustBeZero;
        }

        if (thresholds.Select(threshold => threshold.Min).Distinct().Count() != thresholds.Count)
        {
            return SicknessSettingsRefusal.DuplicateThreshold;
        }

        return longTermDays < 1 || ohTriggerDays < 1 || retentionMonths < 1
            ? SicknessSettingsRefusal.DayCountOutOfRange
            : SicknessSettingsRefusal.None;
    }
}

// ── review cases ────────────────────────────────────────────────────────────

public enum ReviewCaseStatus
{
    Open,
    InReview,
    Closed,
}

public enum ReviewTrigger
{
    BradfordThreshold,
    RtwInterview,
    PolicyReview,
    LongTerm,
    FitNote,
}

public enum ReviewOutcome
{
    NoAction,
    InformalDiscussion,
    SupportPlan,
    OhReferral,
    Adjustments,

    // The one with consequences attached, and the only one held behind the four checks.
    FormalAttendanceMeeting,
}

// HR managing somebody's attendance, and the record of them doing it.
//
// The Bradford score is a prompt for a conversation and never a decision — a number that
// counts disability-related absence like any other cannot be allowed to drive a sanction
// on its own. Considerations is what makes that real rather than stated: a formal
// attendance meeting is refused until HR has confirmed they looked at disability,
// pregnancy, adjustments and the person's other circumstances.
public class AbsenceReviewCase : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid EmployeeId { get; set; }

    public ReviewTrigger Trigger { get; set; }

    // The band and the score as they stood when the case was opened, so a case still
    // reads correctly after the person's absences change underneath it. Null where the
    // case was opened for a reason other than a score.
    public BradfordAction? Action { get; set; }

    public decimal? ScoreAtOpen { get; set; }

    public ReviewCaseStatus Status { get; set; } = ReviewCaseStatus.Open;

    // The absences this case is about. jsonb: read with the case, replaced with it, and
    // never queried across.
    public List<Guid> RecordIds { get; set; } = [];

    public ReviewConsiderations Considerations { get; set; } = new();

    public ReviewOutcome? Outcome { get; set; }

    public string? OutcomeNotes { get; set; }

    public DateOnly? DueDate { get; set; }

    public Guid? OwnerUserId { get; set; }

    public DateTimeOffset OpenedAt { get; set; }

    public Guid? ClosedByUserId { get; set; }

    public DateTimeOffset? ClosedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

// What HR confirms they considered before any outcome that carries consequences.
//
// Four booleans, each meaning "we looked at this", not "this applies". A tick is a
// record that the question was asked.
public sealed record ReviewConsiderations
{
    public bool Disability { get; init; }

    public bool Pregnancy { get; init; }

    public bool Adjustments { get; init; }

    public bool OtherCircumstances { get; init; }

    public bool Complete =>
        Disability && Pregnancy && Adjustments && OtherCircumstances;
}

public enum AbsenceReviewRefusal
{
    None,

    // A case about one person carrying another's absence would put their dates on the
    // wrong file.
    RecordIsNotTheirs,

    // Two live cases is two officers writing up one conversation, and no way to say
    // which outcome counts.
    AlreadyUnderReview,

    // A case closed with nothing decided is a case nobody can account for.
    OutcomeRequiredToClose,

    // The safeguard.
    ConsiderationsIncomplete,

    AlreadyClosed,

    // Their own case, opened or closed by themselves.
    //
    // EmployeeReach counts somebody as one of their own direct reports, which is right
    // for the list a manager works from and wrong here: a manager could open a review
    // into their own absence, record its outcome, and close it. An attendance review is
    // a conversation about somebody, held by somebody else, and a case whose subject and
    // reviewer are one person is not a review of anything.
    //
    // Company-wide reach is the exception, as it is on an employee write: HR acts on
    // everybody, and a company whose only officer could not record their own case would
    // have no way to record it at all.
    TheirOwnCase,
}

public static class AbsenceReviews
{
    // Which outcomes may only be recorded once everything has been considered.
    //
    // One, deliberately. The others are support, a referral, an adjustment or leaving
    // somebody alone, and holding those behind four tick-boxes would mean the only way
    // to take no action was to complete a form first.
    public static bool NeedsEverythingConsidered(ReviewOutcome outcome) =>
        outcome == ReviewOutcome.FormalAttendanceMeeting;
}
