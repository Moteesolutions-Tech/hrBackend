namespace Motee.Domain.Sickness;

// Permanently removing the written medical detail from absences old enough to have
// passed the company's retention period.
//
// What is removed and what is kept is the whole of this feature. An absence is also a
// pay record and a monitoring record: delete the row and sick pay no longer reconciles,
// a Bradford score changes retroactively, and a disability-related exclusion stops
// excluding anything. So the row stays and the writing goes.
//
// Kept: who, when, how long, what kind of absence, whether it was approved, whether it
// was excluded from scoring and under which protected category. All of it structured,
// none of it a free-text account of somebody's health, and every one of them load-
// bearing for a figure the company has already published.
//
// Removed: what the employee said about their condition, the return-to-work interview
// notes, the written case for a Bradford exclusion, and every attached document — a fit
// note names a diagnosis on its face.
//
// Never automatic. The retention period is a company's own answer and acting on it
// unprompted would delete health records on a timer nobody watched; a sweep that gets it
// wrong cannot be undone. HR press the button, and the preview tells them what it will
// take before they do.
public static class SicknessRetention
{
    // An absence is eligible once it has ended and the retention period has run from the
    // end of it. Dated from the end rather than the start, because the period a company
    // commits to keeping a record for runs from when the record was finished.
    //
    // Still-open absences are never eligible, however old: an absence with no end date is
    // one somebody has not come back from.
    public static bool IsEligible(
        AbsenceState state,
        DateOnly? endDate,
        DateOnly today,
        int retentionMonths) =>
        state == AbsenceState.Returned
        && retentionMonths > 0
        && endDate is DateOnly ended
        && ended.AddMonths(retentionMonths) <= today;

    // Whether there is anything left to take. A record already cleared is reported as
    // nothing to do rather than counted again, so the preview's figure is honest and
    // pressing the button twice is not a second deletion of nothing.
    public static bool HasDetailToClear(
        string? reasonDetail,
        string? rtwNotes,
        string? exclusionReason,
        int documentCount) =>
        documentCount > 0
        || !string.IsNullOrWhiteSpace(reasonDetail)
        || !string.IsNullOrWhiteSpace(rtwNotes)
        || !string.IsNullOrWhiteSpace(exclusionReason);
}

// What a purge took, or would take.
public sealed record SicknessPurgeTally
{
    // Absences with detail still on them that are past the retention period.
    public required int Records { get; init; }

    // Attachments on those absences. Counted separately because deleting a stored file
    // is the part that cannot be reversed by any means at all.
    public required int Documents { get; init; }

    // The oldest end date in the set, so HR can see at a glance how far back the button
    // reaches. Null when there is nothing to take.
    public DateOnly? Oldest { get; init; }

    // The newest. Together with Oldest it is the range being cleared, which is the thing
    // to check before pressing a button that cannot be undone.
    public DateOnly? Newest { get; init; }

    // The company's own period, echoed back so the confirmation can quote it rather than
    // the screen holding its own copy.
    public required int RetentionMonths { get; init; }

    public static SicknessPurgeTally Nothing(int retentionMonths) => new()
    {
        Records = 0,
        Documents = 0,
        RetentionMonths = retentionMonths,
    };
}
