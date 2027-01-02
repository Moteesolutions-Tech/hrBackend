using Motee.Domain.Common;
using Motee.Domain.Notifications;

namespace Motee.Domain.Settings;

// Which notifications reach somebody, and on which channel.
//
// NotificationKind's own comment says the kind is "what preferences,
// deduplication and 'stop telling me about this' all hang off". Deduplication
// was built; preferences were not, so every switch on the notifications panel
// was decoration and the bell told everybody everything.
//
// Grouped rather than one row per kind. The panel's rows are modules, a person
// thinks "stop telling me about documents" rather than about
// AcknowledgementOutstanding, and a new kind joins an existing group without
// needing a preference nobody has set.
public enum NotificationChannel
{
    InApp,
    Email,
    Push,
}

public enum ChannelAvailability
{
    // Delivers today.
    Available,

    // The product can send email, but notifications do not use it yet: the
    // nightly sweep writes rows and nothing turns them into messages. Reported
    // so the screen can say so rather than showing a switch that silently does
    // nothing.
    NotWired,

    // No delivery mechanism exists at all. There is no device registration, no
    // push certificate and nothing to send to.
    Unavailable,
}

public sealed record NotificationGroup
{
    public required string Key { get; init; }

    public required string Label { get; init; }

    public required IReadOnlyList<NotificationKind> Kinds { get; init; }

    // On by default, except where a group is noisy enough that the sensible
    // starting point is off.
    public bool EmailByDefault { get; init; }
}

public static class NotificationGroups
{
    public static readonly IReadOnlyList<NotificationGroup> All =
    [
        new()
        {
            Key = "documents",
            Label = "Documents & Contracts",
            Kinds =
            [
                NotificationKind.ContractExpiring,
                NotificationKind.DocumentExpiring,
                NotificationKind.AcknowledgementOutstanding,
            ],
            EmailByDefault = true,
        },
        new()
        {
            Key = "attendance",
            Label = "Attendance & Timesheets",
            Kinds = [NotificationKind.TimesheetDue, NotificationKind.OpenClockSession],
            EmailByDefault = true,
        },
        new()
        {
            Key = "performance",
            Label = "Performance",
            Kinds = [NotificationKind.ReviewOverdue, NotificationKind.GoalOverdue],
        },

        // Its own group rather than folded into another, because this is the
        // one kind somebody asked for personally. Burying a reminder you set
        // yourself inside a group you silenced for other reasons is how a
        // reminder goes missing.
        new()
        {
            Key = "reminders",
            Label = "My Reminders",
            Kinds = [NotificationKind.NoteReminderDue],
            EmailByDefault = true,
        },

        // Absence events, told to whoever the employee's scheme names. One
        // group for leave and sickness together: a manager who wants to know
        // when their team is off wants both, and splitting them would make the
        // panel two switches people set identically.
        //
        // Not emailed by default. These fire on a request rather than on a
        // sweep, so a busy team generates several a day, and an inbox rule is
        // how the ones that matter get missed. The bell carries them; a company
        // that wants them in email can say so.
        new()
        {
            Key = "absence",
            Label = "Leave & Sickness",
            Kinds =
            [
                NotificationKind.LeaveRequested,
                NotificationKind.LeaveDecided,
                NotificationKind.SicknessReported,
                NotificationKind.SicknessReturned,
            ],
        },

        // Its own group, separate from absence, because they are different
        // wishes: "tell me when my team is off" and "tell me when something is
        // waiting on me" are set by different people for different reasons, and
        // folding them together would make silencing one silence the other.
        //
        // Emailed by default, and the only event group that is. Everything else
        // here is news; this is work, and work that sits unseen is the thing
        // the group exists to prevent. A company whose approvers live in the
        // product can turn it off.
        new()
        {
            Key = "approvals",
            Label = "Approvals & Requests",
            Kinds = [NotificationKind.ApprovalRequested],
            EmailByDefault = true,
        },

        // Work handed to you, as opposed to work waiting on your decision.
        //
        // Not folded into approvals, even though both are "something needs you":
        // approving a request is a minute's reading and a button, and being given
        // a step on a risk action plan is a fortnight's work with a due date. A
        // person who silences approval chatter has not said they want to stop
        // being told what they have been assigned.
        //
        // Emailed by default, for the reason approvals is: this is work rather
        // than news, and the people on a branch's action plan are often the ones
        // who open the product least.
        new()
        {
            Key = "actions",
            Label = "Assigned Work",
            Kinds =
            [
                NotificationKind.RiskActionAssigned,

                // A ticket or a case handed to a named person is the same wish as a
                // step on an action plan: somebody has given me this to do. Joining
                // the group rather than starting one means a person who already said
                // "tell me what I have been given" does not have to say it twice.
                NotificationKind.TicketAssigned,
                NotificationKind.CaseAssigned,

                // And a task somebody wrote onto your list, which is the same wish
                // again and the most ordinary form of it.
                NotificationKind.TaskAssigned,
            ],
            EmailByDefault = true,
        },

        // The help desk queue, and what happens to a ticket somebody raised.
        //
        // Not emailed by default. A busy service desk raises several a day and the
        // agents live in the queue screen, so email here is how the ones that matter
        // get filtered away. The ask that is genuinely somebody's — a ticket assigned
        // to them — sits in Assigned Work above, which is emailed.
        new()
        {
            Key = "helpdesk",
            Label = "Help Desk",
            Kinds = [NotificationKind.TicketRaised, NotificationKind.TicketUpdated],
        },

        // Grievance and disciplinary cases.
        //
        // Its own group rather than folded into the help desk: the two look alike from
        // here and are nothing alike to the people in them. Somebody who silences
        // ticket chatter has not asked to stop hearing that a disciplinary case they
        // raised has reached its outcome.
        //
        // Emailed by default, against the grain of the other event groups. These are
        // rare and consequential, and a case sitting past its target date is the thing
        // the module exists to prevent.
        new()
        {
            Key = "cases",
            Label = "Employee Relations",
            Kinds = [NotificationKind.CaseOverdue, NotificationKind.CaseUpdated],
            EmailByDefault = true,
        },

        // What happened to a claim somebody filed.
        //
        // Emailed by default: this is somebody's own money, the events are few, and
        // the filer is often not in the product on the day finance pays them.
        new()
        {
            Key = "expenses",
            Label = "Expenses",
            Kinds = [NotificationKind.ExpenseDecided],
            EmailByDefault = true,
        },

        // Being congratulated by a colleague.
        //
        // Its own group rather than folded into anything above, because somebody who
        // silences work notifications has not asked to stop being wished a happy
        // birthday — and somebody who finds birthday cards noise should be able to say
        // so without missing an approval.
        //
        // Not emailed. A birthday card is read where it was sent, and an inbox is not
        // where anybody wants fourteen of them.
        new()
        {
            Key = "celebrations",
            Label = "Celebrations",
            Kinds = [NotificationKind.Congratulated],
        },
    ];

    private static readonly IReadOnlyDictionary<NotificationKind, string> GroupByKind =
        BuildGroups();

    public static readonly IReadOnlyDictionary<NotificationChannel, ChannelAvailability> Channels =
        new Dictionary<NotificationChannel, ChannelAvailability>
        {
            [NotificationChannel.InApp] = ChannelAvailability.Available,
            [NotificationChannel.Email] = ChannelAvailability.NotWired,
            [NotificationChannel.Push] = ChannelAvailability.Unavailable,
        };

    public static NotificationGroup? Find(string? key) =>
        string.IsNullOrWhiteSpace(key)
            ? null
            : All.FirstOrDefault(group =>
                string.Equals(group.Key, key.Trim(), StringComparison.OrdinalIgnoreCase));

    // Which group a kind belongs to. Every kind belongs to exactly one, checked
    // on start-up: a kind in no group would be a notification nobody can turn
    // off, and one in two groups would be a switch that half works.
    public static string GroupOf(NotificationKind kind) => GroupByKind[kind];

    private static IReadOnlyDictionary<NotificationKind, string> BuildGroups()
    {
        Dictionary<NotificationKind, string> map = [];

        foreach (NotificationGroup group in All)
        {
            foreach (NotificationKind kind in group.Kinds)
            {
                if (map.TryGetValue(kind, out string? existing))
                {
                    throw new InvalidOperationException(
                        $"Notification kind '{kind}' is in both '{existing}' and '{group.Key}'.");
                }

                map[kind] = group.Key;
            }
        }

        foreach (NotificationKind kind in Enum.GetValues<NotificationKind>())
        {
            if (!map.ContainsKey(kind))
            {
                throw new InvalidOperationException(
                    $"Notification kind '{kind}' belongs to no group, so nobody could turn it off.");
            }
        }

        return map;
    }
}

// The interface languages the screen offers.
//
// The two halves of the frontend disagree about what they are: the type allows
// en, fr, es, pt and ar, and the dropdown lists en, fr, pt, ar and sw. So
// picking Kiswahili sets a value the type does not permit, and Spanish is
// permitted and never offered. The union is accepted here so neither half
// silently fails to save, and Translated says which of them the product can
// actually render — which is one.
public sealed record LanguageOption
{
    public required string Code { get; init; }

    public required string Label { get; init; }

    public bool Translated { get; init; }
}

public static class Languages
{
    public static readonly IReadOnlyList<LanguageOption> All =
    [
        new() { Code = "en", Label = "English", Translated = true },
        new() { Code = "fr", Label = "Français" },
        new() { Code = "es", Label = "Español" },
        new() { Code = "pt", Label = "Português" },
        new() { Code = "ar", Label = "العربية" },
        new() { Code = "sw", Label = "Kiswahili" },
    ];

    public const string Default = "en";

    public static bool IsKnown(string? code) =>
        string.IsNullOrWhiteSpace(code)
            || All.Any(option => string.Equals(option.Code, code.Trim(), StringComparison.OrdinalIgnoreCase));

    public static string? Normalise(string? code) =>
        string.IsNullOrWhiteSpace(code)
            ? null
            : All.FirstOrDefault(option =>
                string.Equals(option.Code, code.Trim(), StringComparison.OrdinalIgnoreCase))?.Code;
}

public enum DigestFrequency
{
    // Each notification as it is raised.
    Realtime,

    Daily,

    Weekly,
}

// One person's notification settings. One row per user, read and written whole
// because that is how the panel saves: every switch at once, behind one button.
public class NotificationPreference : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid UserId { get; set; }

    // group key -> channels. jsonb, because the shape is the panel's grid and
    // nothing queries by cell.
    public Dictionary<string, ChannelChoice> Groups { get; set; } = [];

    public DigestFrequency DigestFrequency { get; set; } = DigestFrequency.Daily;

    // The person's own zone and language, distinct from the company's
    // TenantSettings.TimeZoneId. Attendance files a punch against the company
    // clock whatever this says; this is what a digest is timed by and what the
    // interface is rendered in.
    public string? TimeZoneId { get; set; }

    public string? Language { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed record ChannelChoice
{
    public bool InApp { get; init; } = true;

    public bool Email { get; init; }

    public bool Push { get; init; }
}

public static class NotificationPreferenceRules
{
    // Only what the product can deliver. Switching on a channel that does not
    // deliver stores a true that means nothing, and the next person to read the
    // row believes somebody is being emailed.
    public static ChannelChoice Possible(ChannelChoice choice) => new()
    {
        InApp = choice.InApp && Delivers(NotificationChannel.InApp),
        Email = choice.Email && Delivers(NotificationChannel.Email),
        Push = choice.Push && Delivers(NotificationChannel.Push),
    };

    public static bool Delivers(NotificationChannel channel) =>
        NotificationGroups.Channels[channel] == ChannelAvailability.Available;

    public static ChannelChoice DefaultFor(NotificationGroup group) => Possible(new ChannelChoice
    {
        InApp = true,
        Email = group.EmailByDefault,
    });

    // What somebody who has never opened the panel gets. Written out rather than
    // stored on first read: a row created by looking at a screen is a row that
    // disagrees with the defaults as soon as the defaults change.
    public static NotificationPreference Defaults() => new()
    {
        Groups = NotificationGroups.All.ToDictionary(
            group => group.Key,
            DefaultFor,
            StringComparer.Ordinal),
    };

    // Whether a notification of this kind should reach this person in the bell.
    //
    // Absent preferences mean the default, not silence. Somebody who has never
    // opened the panel still has to hear that their contract is lapsing.
    public static bool AllowsInApp(NotificationPreference? preference, NotificationKind kind)
    {
        string groupKey = NotificationGroups.GroupOf(kind);

        bool byDefault = NotificationGroups.Find(groupKey) is NotificationGroup group
            && DefaultFor(group).InApp;

        if (preference is null)
        {
            return byDefault;
        }

        return preference.Groups.TryGetValue(groupKey, out ChannelChoice? choice)
            ? choice.InApp
            : byDefault;
    }

    // An IANA zone or nothing. A stored "GMT+1" or a typo would throw wherever
    // it is first used, which is a background digest rather than the screen that
    // set it.
    public static bool IsKnownZone(string? zoneId)
    {
        if (string.IsNullOrWhiteSpace(zoneId))
        {
            return true;
        }

        return TimeZoneInfo.TryFindSystemTimeZoneById(zoneId.Trim(), out _);
    }
}
