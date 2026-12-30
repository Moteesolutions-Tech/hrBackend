using Motee.Domain.Common;

namespace Motee.Domain.Reports;

// How often a scheduled report goes out. The four the Studio offers and no more: an
// arbitrary cron expression on a screen is a support ticket waiting to happen, and
// nobody has asked for one.
public enum DeliveryFrequency
{
    Daily,
    Weekly,
    Monthly,
    Quarterly,
}

// A saved report that goes out on its own, to named people, as a file.
//
// One row per saved report, enforced by a unique index. The Studio models the schedule as
// a single nullable object on the report, and a second row would be a second answer to
// "when does this go out" with nothing to say which wins.
//
// What is not here is the report itself. The delivery points at a SavedReport and nothing
// is copied — so correcting a column on the report corrects what everybody receives next
// time, rather than leaving the schedule sending last month's definition for ever.
public class ReportDelivery : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid SavedReportId { get; set; }

    public DeliveryFrequency Frequency { get; set; }

    // CSV or a workbook. PDF is deliberately absent — a report is a table, and a PDF of
    // a table is a picture of one. See ReportExportFormat, which says it at length.
    public ReportFileFormat Format { get; set; } = ReportFileFormat.Xlsx;

    // The company's own day, not UTC. A delivery due "the first of the month" has to go
    // out on the first of the month where the company is, and a date computed in UTC puts
    // a Lagos company's monthly report out on the last day of the previous month.
    public DateOnly NextRunOn { get; set; }

    // Stopped without being deleted, so the recipients and the frequency survive. A
    // company pausing a weekly report for August should not have to rebuild it in
    // September.
    public bool IsPaused { get; set; }

    public DateTimeOffset? LastRunAt { get; set; }

    public Guid? CreatedByUserId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

// Which file a scheduled delivery produces.
//
// A narrower echo of ReportExportFormat, which also has Json. Json is for whoever is
// loading an export into something else, which is not a thing anybody schedules to a
// colleague's inbox — and offering it here would put a format on the screen that nobody
// receiving it could open.
public enum ReportFileFormat
{
    Csv,
    Xlsx,
}

// One person a delivery goes to.
//
// An employee, not an email address. The whole point of the feature is that each
// recipient receives the report under their own permissions, and an address on its own
// has no permissions — it is a stranger with a copy of somebody else's salary report.
// C13's outside addresses are a different thing and will be modelled as one.
public class ReportDeliveryRecipient : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid DeliveryId { get; set; }

    public Guid EmployeeId { get; set; }

    public DateTimeOffset AddedAt { get; set; }
}

public enum ReportDeliveryRefusal
{
    None,

    SavedReportNotFound,

    // Nobody to send it to. Refused rather than saved dormant: a schedule with no
    // recipients looks live on the screen and delivers to nobody, which is the one
    // failure a user cannot see.
    NoRecipients,

    // More recipients than anybody sends a report to. A cap because each one is a
    // separate run of the report, so a list of five hundred is five hundred exports.
    TooManyRecipients,

    // A recipient who is not an employee here.
    UnknownRecipient,

    // A recipient with no account to sign in with. The file is delivered as a link that
    // needs signing in, so somebody without an account would receive a link they can
    // never open.
    RecipientHasNoAccount,

    // Scheduling an archived report. It is out of the way on purpose, and a schedule
    // would keep delivering it.
    ReportArchived,

    // A recipient who is not in post: somebody who has not started, or who has left.
    //
    // Its own refusal rather than UnknownRecipient, which would say "not an employee
    // here" about somebody whose record is plainly here. Refused when the schedule is set
    // rather than skipped on the first of the month, which is the same argument as the
    // account check above — the two now agree, having disagreed once: setup took anybody
    // with a row and the delivery wanted Active exactly, so probation and sick leave were
    // accepted and then quietly dropped.
    RecipientNotInPost,

    // The report asks something a delivered file cannot ask.
    //
    // A file is built from the saved report's plain Filters — equality, AND, one per
    // column — and a report filtered on "over 5,000,000" would be delivered as everybody.
    // Refused rather than sent, because the failure is invisible at the other end: the
    // file arrives, it is the right shape, it has the right title, and it is the wrong
    // report. See ReportFilters.CannotBeDelivered for the three ways to get here.
    ReportHasRicherFilters,
}

public static class ReportDeliveries
{
    // Each recipient is a separate run of the report under their own permissions, so this
    // is a cap on work as much as on taste. Fifty is more than any real distribution list
    // for a single report; beyond that somebody wants a shared screen, not an inbox.
    public const int MostRecipients = 50;

    // The next delivery date, in the company's own day.
    //
    // Deliberately identical to nextRunOf in src/lib/reports/studio.ts, so the date the
    // screen shows before saving is the date the server will use. Where they disagree the
    // user is told one thing and gets another, and nobody would ever find out why.
    public static DateOnly NextRun(DeliveryFrequency frequency, DateOnly from) =>
        frequency switch
        {
            DeliveryFrequency.Daily => from.AddDays(1),

            // The coming Monday, and never today: a weekly report saved on a Monday goes
            // out next Monday rather than within the hour.
            DeliveryFrequency.Weekly => from.AddDays(DaysToMonday(from)),

            DeliveryFrequency.Monthly => new DateOnly(from.Year, from.Month, 1).AddMonths(1),

            // The first day of the next quarter.
            DeliveryFrequency.Quarterly =>
                new DateOnly(from.Year, (((from.Month - 1) / 3) * 3) + 1, 1).AddMonths(3),
            _ => from.AddDays(1),
        };

    private static int DaysToMonday(DateOnly from)
    {
        int days = (8 - (int)from.DayOfWeek) % 7;

        return days == 0 ? 7 : days;
    }

    // Whether this delivery is due. Not "is the date today" but "is the date today or
    // behind us": a company whose instance was down for a day should receive the report
    // late rather than never, and a schedule that only fires on an exact match silently
    // skips whatever it missed.
    public static bool IsDue(ReportDelivery delivery, DateOnly today) =>
        !delivery.IsPaused && delivery.NextRunOn <= today;

    public static ReportDeliveryRefusal Check(IReadOnlyCollection<Guid> recipients)
    {
        if (recipients.Count == 0)
        {
            return ReportDeliveryRefusal.NoRecipients;
        }

        return recipients.Distinct().Count() > MostRecipients
            ? ReportDeliveryRefusal.TooManyRecipients
            : ReportDeliveryRefusal.None;
    }
}
