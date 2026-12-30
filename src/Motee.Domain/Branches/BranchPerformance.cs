using Motee.Domain.Common;

namespace Motee.Domain.Branches;

// The indicators a branch is measured on.
//
// Declared here rather than stored, for the same reason the report catalogue's datasets
// are: a company picks which of these make up its headline score and what each one's
// target is, but it does not invent indicators. Every one is derived from records the
// product already holds — tasks, attendance, learning, documents, sickness, helpdesk,
// grievances, reviews — which is the client's own constraint: no metric that existing
// data cannot support.
//
// The names match the frontend's KpiId exactly, because a saved target naming an
// indicator the screen does not know is a target nobody can see or change.
public enum BranchKpi
{
    TaskCompletion,
    OverdueTasks,
    Attendance,
    Punctuality,
    Training,
    Compliance,
    SicknessRate,
    Issues,
    Staffing,
    Rating,
}

// A company's own targets, and which indicators make up its headline score.
//
// One row per company, like the sickness settings: the targets only mean anything
// together with the score selection — a branch scoring 82 is 82 against these ten
// numbers and nothing else — and splitting them into a row per indicator would let a
// save half-apply.
public class BranchPerformanceSettings : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    // Every indicator's target, including the ones not in the headline score: a company
    // still measures attendance against 95% on the dashboard whether or not it counts
    // towards the score.
    //
    // A dictionary rather than ten columns because the set is the frontend's to extend,
    // and because an indicator missing from here reads as "use the product default"
    // rather than as nought — which is the difference between an unset target and a
    // target of zero on an indicator where higher is better.
    public Dictionary<BranchKpi, decimal> Targets { get; set; } = [];

    // Which indicators the headline score averages. A company that does not care about
    // punctuality should not have its branches marked down for it.
    public List<BranchKpi> ScoreKpis { get; set; } = [];

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? UpdatedAt { get; set; }
}

// How often a scheduled report goes out.
//
// Deliberately not DeliveryFrequency, which C8's report deliveries use. That one offers
// Daily and this one does not: a branch performance report covers a period, and a daily
// period on indicators that move weekly would send the same figures seven times. Sharing
// the enum would have meant one of the two screens offering a frequency it cannot honour.
public enum BranchReportFrequency
{
    Weekly,
    Monthly,
    Quarterly,
}

// Which day a weekly report goes out on. Monthly and quarterly runs go on the first of
// the period, so this is read only for Weekly.
//
// Weekdays only, matching the screen: a management report landing on Saturday is read on
// Monday with two days of its period already stale.
public enum BranchReportWeekday
{
    Monday,
    Tuesday,
    Wednesday,
    Thursday,
    Friday,
}

// What a recipient gets. PDF is deliberately absent for now — devaycon asked to start
// with the two C8 already produces and is taking the PDF question to the client.
public enum BranchReportFormat
{
    Xlsx,
    Csv,
}

// One person a scheduled report goes to.
//
// Either an employee here or a typed outside address, and the difference decides how the
// file reaches them. An employee gets a link that needs signing in, under their own
// permissions, exactly as C8 does. An outside address — a regional owner, a franchisee —
// gets a single-use link that expires, because there is no account to sign in to.
//
// C8 refuses outside addresses outright and that is still right there: a saved report can
// hold salaries, and an address has no permissions. A branch KPI summary is a different
// thing, and devaycon confirmed the exception is wanted.
public sealed class BranchReportRecipient : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid ScheduleId { get; set; }

    // Null for a typed address. Set means the file is theirs under their own reach, and
    // the address is read from their account rather than stored here.
    public Guid? EmployeeId { get; set; }

    // Held for a typed address, and for an employee it is what the screen showed when
    // they were added — displayed, never delivered to, so that a leaver's old personal
    // address cannot keep receiving a report because it was typed once.
    public string? Name { get; set; }

    public string? Email { get; set; }
}

public sealed class BranchReportSchedule : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public required string Name { get; set; }

    public BranchReportFrequency Frequency { get; set; }

    public BranchReportWeekday Weekday { get; set; } = BranchReportWeekday.Monday;

    // The company's own clock. Stored as a time of day rather than a UTC instant because
    // "07:00" means seven in the morning where the company is, in both halves of the
    // year, and a stored instant would drift an hour every spring.
    public TimeOnly SendAt { get; set; } = new(7, 0);

    // Empty means every branch the recipient may see, which is not the same as none: a
    // report named for no branches would be an empty file, and the screen's own wording
    // is "every branch the recipient may see".
    public List<Guid> BranchIds { get; set; } = [];

    public List<BranchKpi> Kpis { get; set; } = [];

    public BranchReportFormat Format { get; set; } = BranchReportFormat.Xlsx;

    // Off without being deleted. A report paused for a quiet quarter keeps its recipients
    // and its indicators rather than being rebuilt from memory in the new year.
    public bool IsActive { get; set; } = true;

    public Guid? CreatedByUserId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? UpdatedAt { get; set; }

    public DateTimeOffset? LastSentAt { get; set; }

    // The company's own day this is next due on, in the same shape C8's deliveries use.
    // Held rather than derived, so a run can find what is due with an index instead of
    // walking every schedule and recomputing.
    public DateOnly NextRunOn { get; set; }

    public List<BranchReportRecipient> Recipients { get; } = [];
}

// What one run actually sent.
//
// Kept because "did the report go out" is the first thing anybody asks, and because a
// schedule's own LastSentAt cannot answer "to whom, covering what, and how many branches".
// Append-only: this is a record of something that happened.
public sealed class BranchReportDelivery : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid ScheduleId { get; set; }

    // Copied rather than joined. A delivery outlives the schedule it came from — somebody
    // deletes a report in March and the February send still has to read correctly — and a
    // row naming a schedule that no longer exists would show a blank in the log.
    public required string ScheduleName { get; set; }

    public DateTimeOffset SentAt { get; set; }

    // Who it reached, as names, for the same reason. A list of ids would render as
    // nothing once somebody leaves.
    public List<string> Recipients { get; set; } = [];

    // "1–7 December 2026", as the report itself put it. Stored rather than recomputed,
    // because the period a run covered is a fact about that run and the frequency can be
    // changed afterwards.
    public required string PeriodLabel { get; set; }

    public int BranchCount { get; set; }

    public string? Summary { get; set; }

    public BranchReportTrigger Trigger { get; set; }
}

// Whether a run was the schedule firing or somebody pressing Send now. Worth
// distinguishing in the log: "it went out on the 1st" and "somebody sent it by hand on
// the 3rd because the 1st did not go out" are different stories.
public enum BranchReportTrigger
{
    Scheduled,
    Manual,
}

public enum BranchReportRefusal
{
    None,
    NameRequired,
    NameTooLong,
    NoRecipients,
    TooManyRecipients,
    NoKpis,
    UnknownKpi,
    RecipientNeedsAnAddress,
    RecipientAddressInvalid,
    UnknownRecipient,
    UnknownBranch,
    ScheduleNotFound,
    TargetOutOfRange,
    NoScoreKpis,
}

public static class BranchReports
{
    public const int LongestName = 120;

    public const int LongestRecipientName = 120;

    public const int LongestEmail = 254;

    // Lower than C8's fifty. Each recipient is a separate file under their own reach, and
    // a branch report is a management summary rather than a circular — beyond this
    // somebody wants a shared dashboard, which is the screen they are already looking at.
    public const int MostRecipients = 25;

    // Both bounds matter. A target of nought on an indicator where higher is better
    // means nothing to aim at; a percentage above a hundred cannot be met. Ratings are
    // one to five, which the service checks per indicator rather than here.
    public const decimal HighestTarget = 1_000m;

    public static BranchReportRefusal Check(
        string? name,
        IReadOnlyList<BranchKpi> kpis,
        IReadOnlyList<BranchReportRecipient> recipients)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return BranchReportRefusal.NameRequired;
        }

        if (name.Trim().Length > LongestName)
        {
            return BranchReportRefusal.NameTooLong;
        }

        if (kpis.Count == 0)
        {
            return BranchReportRefusal.NoKpis;
        }

        if (recipients.Count == 0)
        {
            return BranchReportRefusal.NoRecipients;
        }

        if (recipients.Count > MostRecipients)
        {
            return BranchReportRefusal.TooManyRecipients;
        }

        foreach (BranchReportRecipient recipient in recipients)
        {
            // An employee's address is read from their account at send time, so only a
            // typed recipient has to carry one. Checked here rather than at the edge
            // because "a recipient with neither an employee nor an address" is a
            // recipient who cannot be sent anything.
            if (recipient.EmployeeId is not null)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(recipient.Email))
            {
                return BranchReportRefusal.RecipientNeedsAnAddress;
            }

            if (!EmailAddress.LooksReal(recipient.Email) || recipient.Email.Length > LongestEmail)
            {
                return BranchReportRefusal.RecipientAddressInvalid;
            }
        }

        return BranchReportRefusal.None;
    }

    // The next date this schedule is due, in the company's own day.
    //
    // Weekly lands on the chosen weekday; monthly and quarterly on the first of the next
    // period, which is what the screen says and what the frontend's own nextRun computes.
    // Always strictly after `from`, so a schedule that has just run cannot be due again
    // the same day.
    public static DateOnly NextRun(
        BranchReportFrequency frequency,
        BranchReportWeekday weekday,
        DateOnly from) => frequency switch
        {
            BranchReportFrequency.Weekly => NextWeekday(from, weekday),
            BranchReportFrequency.Monthly => new DateOnly(from.Year, from.Month, 1).AddMonths(1),
            _ => StartOfNextQuarter(from),
        };

    public static bool IsDue(BranchReportSchedule schedule, DateOnly today) =>
        schedule.IsActive && schedule.NextRunOn <= today;

    private static DateOnly NextWeekday(DateOnly from, BranchReportWeekday weekday)
    {
        // Monday is 1 in DayOfWeek and 0 in the enum, so the enum's order is the offset.
        int wanted = (int)weekday + 1;
        int current = (int)from.DayOfWeek;

        // Strictly after today: 7 rather than 0 when it is already that day.
        int ahead = ((wanted - current) + 7) % 7;

        return from.AddDays(ahead == 0 ? 7 : ahead);
    }

    private static DateOnly StartOfNextQuarter(DateOnly from)
    {
        int quarter = ((from.Month - 1) / 3) + 1;

        return quarter == 4
            ? new DateOnly(from.Year + 1, 1, 1)
            : new DateOnly(from.Year, (quarter * 3) + 1, 1);
    }

    // Whether a target is a figure this indicator can take.
    //
    // Per indicator rather than one rule, because the units differ: a percentage cannot
    // exceed a hundred, a rating runs one to five, and a count of overdue tasks has no
    // ceiling worth enforcing beyond the absurd.
    public static bool TargetIsSensible(BranchKpi kpi, decimal target)
    {
        if (target < 0m || target > HighestTarget)
        {
            return false;
        }

        return kpi switch
        {
            BranchKpi.Rating => target is >= 1m and <= 5m,

            BranchKpi.TaskCompletion
                or BranchKpi.Attendance
                or BranchKpi.Punctuality
                or BranchKpi.Training
                or BranchKpi.Compliance
                or BranchKpi.SicknessRate
                or BranchKpi.Staffing => target <= 100m,

            // OverdueTasks and Issues are counts, bounded only by HighestTarget above.
            _ => true,
        };
    }
}
