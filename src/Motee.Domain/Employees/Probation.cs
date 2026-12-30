using Motee.Domain.Common;

namespace Motee.Domain.Employees;

// One person's probation extended, and why.
//
// A row per extension rather than a date on the employee. Probation is extended more
// than once — three months, then another three while a concern is worked through — and
// each one is a decision somebody made for a reason that is asked about later, usually
// by somebody deciding whether the dismissal that followed it was fair. A column holds
// the last answer and loses every one before it.
//
// The company-wide length on EmploymentTypeConfig stays where it is. This overrides it
// for one person: the baseline is still derived from their start date, so correcting the
// company setting moves everybody who has never been extended, which is the behaviour
// that made it derived in the first place.
public class ProbationExtension : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid EmployeeId { get; set; }

    // What it was before this one. Copied in rather than derived back, for the same
    // reason a salary change carries its previous amount: the history is read as a
    // statement of what happened, and changing the company's probation length must not
    // silently rewrite what an extension says it extended.
    public DateOnly? PreviousEndDate { get; set; }

    public required DateOnly NewEndDate { get; set; }

    // Required. An extension is the step before a dismissal often enough that one with
    // no stated reason is the document nobody can defend.
    public required string Reason { get; set; }

    public Guid? DecidedByUserId { get; set; }

    public required DateTimeOffset CreatedAt { get; set; }
}

public enum ProbationRefusal
{
    None,
    EmployeeNotFound,

    // Not on probation. Somebody already confirmed in post has no probation to extend,
    // and recording one against them would put them back under review by a side door.
    NotOnProbation,

    // No start date, so there is nothing for a probation to run from and no way to
    // judge how long it has already run.
    NoStartDate,

    ReasonRequired,

    // The new date is not after the current end. Shortening a probation is confirming
    // somebody early, which is a different decision and not this one.
    NotAnExtension,

    // Past the longest probation the product allows, counted from their start date.
    // The same ceiling the company-wide setting is held to, applied per person so the
    // override cannot go anywhere the setting could not.
    TooLong,
}

// When somebody's probation ends.
//
// Derived from their start date and their employment type's length, unless an extension
// has moved it. Everything that asks "are they on probation" goes through here, so the
// answer cannot differ between the sickness scheme, the attrition score and the screen.
public static class Probation
{
    // Months, matching EmploymentTypes' own ceiling. A probation longer than two years
    // is not a probation.
    public const int LongestMonths = 24;

    // Null where there is no probation to end: no start date, or an employment type the
    // company runs none for.
    public static DateOnly? BaselineEnd(DateOnly? startDate, int probationMonths) =>
        startDate is DateOnly start && probationMonths > 0
            ? start.AddMonths(probationMonths)
            : null;

    // The date in force. An extension wins over the derived baseline, and the latest
    // extension wins over the ones before it.
    public static DateOnly? EndOf(
        DateOnly? startDate,
        int probationMonths,
        DateOnly? latestExtension) =>
        latestExtension ?? BaselineEnd(startDate, probationMonths);

    // Ends today means still on it: somebody's last day of probation is a day they are
    // on probation, and a review held that morning is held while it is still running.
    public static bool IsOn(DateOnly? endDate, DateOnly today) =>
        endDate is DateOnly end && today <= end;

    public static ProbationRefusal Check(
        DateOnly? startDate,
        DateOnly? currentEnd,
        DateOnly newEnd,
        string? reason)
    {
        if (startDate is not DateOnly start)
        {
            return ProbationRefusal.NoStartDate;
        }

        if (string.IsNullOrWhiteSpace(reason))
        {
            return ProbationRefusal.ReasonRequired;
        }

        // Against the current end where there is one, and against the start date where
        // there is not — an employment type with no probation can still be given one,
        // and it has to end after it began.
        DateOnly against = currentEnd ?? start;

        if (newEnd <= against)
        {
            return ProbationRefusal.NotAnExtension;
        }

        return newEnd > start.AddMonths(LongestMonths)
            ? ProbationRefusal.TooLong
            : ProbationRefusal.None;
    }
}
