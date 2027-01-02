using Motee.Domain.Common;

namespace Motee.Domain.Notifications;

// What kind of thing happened, in business terms.
//
// Distinct from severity, which is how it looks. The kind is what preferences,
// deduplication and "stop telling me about this" all hang off — and none of those
// can hang off an icon.
public enum NotificationKind
{
    ContractExpiring,
    DocumentExpiring,

    // A policy somebody has been given and not yet agreed to.
    AcknowledgementOutstanding,

    // A week that has finished and not been handed in.
    TimesheetDue,

    // A review past its date and unfinished.
    ReviewOverdue,

    // A goal past its date and still open.
    GoalOverdue,

    // Clocked in and never out. The day keeps accruing hours against the clock
    // until somebody corrects it.
    OpenClockSession,

    // An HR note somebody set a reminder date on. Addressed to whoever wrote
    // it rather than to everybody holding the module: "remind me to follow this
    // up" is a note to oneself, and sending it to the whole HR team would make
    // people stop setting them.
    NoteReminderDue,

    // The four below are events rather than standing conditions, which makes
    // them the first of their sort here. Everything above is something that is
    // still true tomorrow — a contract expiring, a timesheet not handed in —
    // raised by the nightly sweep and worth re-raising until it is dealt with.
    // These happened once, at a moment, and the recipients are whoever the
    // employee's leave or sickness scheme says should hear about them.
    //
    // Idempotence still carries: the key is kind, recipient and subject, and
    // the subject is the record. Reporting the same absence twice tells the
    // same person once, which is what saves a retried request from doubling
    // somebody's bell.
    SicknessReported,

    SicknessReturned,

    LeaveRequested,

    // Approved, rejected or withdrawn. One kind rather than three because a
    // company silencing "leave decisions" means all of them, and three
    // switches that are always set together are two switches too many.
    LeaveDecided,

    // Something is waiting on you to decide it.
    //
    // One kind for every request type, not one per module. A company does not
    // want to be told about leave approvals and not expense approvals — what it
    // wants is to be told when something is in its queue, and the request type
    // is in the title. Thirteen switches for one wish is thirteen switches
    // nobody sets.
    //
    // Raised by the approvals engine rather than by the modules, because every
    // way a step starts waiting on somebody belongs to the engine: a
    // submission, a decision carrying the chain to the next step, a
    // resubmission after a return, a re-resolution finding somebody for a step
    // that had nobody. Per-module notices cover the first of those and miss the
    // rest, which is how a request ages in a queue nobody knew they had.
    //
    // Unlike everything above it, the ask expires: once the step is decided,
    // "this needs your approval" is false, so the engine clears it rather than
    // leaving a queue that reports work already done. See ApprovalNotices.
    ApprovalRequested,

    // A step on a workforce risk action plan is yours.
    //
    // An ask, like ApprovalRequested above, and cleared the same way: the moment the step
    // is done, skipped or the plan is cancelled, "this is yours to do" is false. It also
    // covers the two prompts HR sends by hand — a reminder to the owner and an escalation
    // to the verifier — because all three say the same thing to the person reading them,
    // and splitting them would be three bell switches for one wish.
    RiskActionAssigned,

    // A colleague congratulated you on a birthday, an anniversary or a first day.
    //
    // Never cleared, and deliberately the only kind here that is neither a standing
    // condition nor an ask. It is the message itself: taking it back once it is read
    // would delete the thing somebody sent.
    Congratulated,

    // A ticket has arrived in the help desk queue.
    //
    // Addressed to whoever can act on the queue rather than to a named role: a company
    // that routes IT tickets to its IT administrator has said so by granting the module,
    // and a notice keyed on "HR" would miss them.
    TicketRaised,

    // A ticket is yours to answer.
    //
    // An ask, and grouped with the other assigned work rather than with the two kinds
    // above: being handed a ticket is work, while a ticket landing in a shared queue is
    // news. Cleared when it is settled or handed to somebody else.
    TicketAssigned,

    // Your ticket moved on — somebody replied, or its status changed.
    //
    // One kind for both because the person reading it asks one question, "what is
    // happening with my ticket", and two switches for that is one too many. Unlike
    // everything above, this one is re-raised: a ticket is answered several times and
    // the submitter needs to hear each time, so the newest replaces the last rather
    // than being swallowed as a duplicate. See HelpdeskNotices.
    TicketUpdated,

    // An employee relations case is yours to run.
    //
    // The case owner, on being given it — whether at the moment it was raised or later.
    // An ask, cleared when the case closes or the owner changes. Never the employee the
    // case is about: see B36.
    CaseAssigned,

    // A case has passed its target resolution date.
    //
    // The one standing condition of the three modules here, so it is raised by the
    // nightly sweep rather than by a request, and cleared when the case closes —
    // whatever the verdict. The figures still report that it ran over; the bell stops
    // once nobody can act on it.
    CaseOverdue,

    // The case you raised has moved to a new stage, or its outcome has been issued.
    //
    // Re-raised like TicketUpdated, and for the same reason: a case passes through
    // several stages and the person who raised it is entitled to hear about each.
    CaseUpdated,

    // Your expense claim was approved, rejected, sent back or paid.
    //
    // One kind for all four, as LeaveDecided is one kind for three: a company silencing
    // "what happened to my claim" means all of them. Re-raised, because approved and
    // paid are two things that happen to one claim and the second is the one the filer
    // is waiting for.
    ExpenseDecided,

    // Somebody put a task on your list.
    //
    // The plainest ask in this enum, and the last one with nothing behind it: a manager
    // wrote work onto somebody's list and the only way that person found out was by
    // opening the tasks screen and noticing a row that was not there yesterday.
    //
    // Only for work somebody gave you. A task written for yourself raises nothing —
    // being told about a note you have just typed is noise, and it is the single most
    // common thing either task screen does.
    //
    // A row mirroring a risk action plan never raises this, structurally rather than by
    // a check: those rows are written by WorkforceRiskNotices straight onto the list, not
    // through the task service, and they carry RiskActionAssigned instead. Two bells for
    // one piece of work is how people learn to ignore both.
    TaskAssigned,
}

// How it reads, which is the icon and colour the client picks.
public enum NotificationSeverity
{
    Info,
    Success,
    Warning,
}

// One thing one person needs to know.
//
// Addressed to a user rather than an employee or a role. The bell belongs to
// whoever signs in: the owner has no employee record and holds no access level
// since the separation, yet absolutely needs to hear that a contract is lapsing —
// and somebody with no account cannot see a notification whatever it says.
//
// Resolving role to user happens when the notification is raised, not when it is
// read. That means who was told is a recorded fact rather than a query that
// quietly changes answer when somebody's access level is edited.
public class Notification : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid UserId { get; set; }

    public NotificationKind Kind { get; set; }

    public NotificationSeverity Severity { get; set; } = NotificationSeverity.Info;

    public required string Title { get; set; }

    public required string Body { get; set; }

    // Where to go to deal with it. Without one a notification is an observation
    // rather than something somebody can act on.
    public string? Href { get; set; }

    // What it is about. The pair that makes a repeat sweep a no-op rather than a
    // second copy — "contract expiring" about contract X is one notification,
    // however many nights the job runs.
    public string? SubjectType { get; set; }

    public Guid? SubjectId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? ReadAt { get; set; }

    // Put away deliberately. Distinct from read: read is "I have seen this",
    // dismissed is "stop showing me". A standing condition like an expiring
    // contract is still true after it is read, so without dismissal it would sit
    // in the panel until the contract ended.
    public DateTimeOffset? DismissedAt { get; set; }
}

public static class Notifications
{
    // What the columns hold. Named here rather than only in the EF configuration
    // because the thing that has to respect them is whoever writes the text.
    public const int LongestTitle = 200;

    public const int LongestBody = 1000;

    // Still worth showing. Read ones stay until dismissed, because a condition
    // that is still true should not disappear because somebody glanced at it.
    public static bool IsVisible(Notification notification) =>
        notification.DismissedAt is null;

    // Cut to fit, on a word boundary where there is one nearby.
    //
    // Notices quote things people typed — a help desk subject is allowed 200 characters
    // on its own, so "New ticket: " in front of one overflows a 200-character column by
    // twelve. The insert then throws, and because notices are raised after the save and
    // swallow their own failures, the result is not an error anybody sees: it is a
    // person who is simply never told, and only ever about the tickets with the longest
    // subjects. Truncating is the lesser harm, and a notice is a prompt to go and look
    // rather than the record itself.
    public static string Fit(string text, int longest)
    {
        string trimmed = (text ?? string.Empty).Trim();

        if (trimmed.Length <= longest)
        {
            return trimmed;
        }

        // Room for the ellipsis, then back up to the last space so a sentence does not
        // end mid-word.
        string cut = trimmed[..(longest - 1)];
        int space = cut.LastIndexOf(' ');

        return (space > longest / 2 ? cut[..space] : cut.TrimEnd()) + "…";
    }
}
