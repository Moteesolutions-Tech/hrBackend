using Motee.Domain.Common;

namespace Motee.Domain.Recruitment;

// What was said to a candidate, and when.
//
// A log, not a sender. The product does not send these — recruiters email and ring
// people from their own accounts, as they always have, and pretending to own that
// conversation would mean a mail client nobody asked for. What the product owns is the
// record: "we told them on the 3rd that we were holding the role" is what somebody asks
// six weeks later when the candidate rings back, and what an employment tribunal asks for
// if a rejection is ever challenged.
//
// Which is also why a row is never edited or deleted once written. A log you can rewrite
// answers the question "what do we say we said", not "what did we say".
public enum CommunicationChannel
{
    Email,
    Phone,

    // Not a message at all: a recruiter's own note about the conversation. Kept in the
    // same list because the thread is what somebody reads, and splitting notes out would
    // mean reading two lists side by side to reconstruct one exchange.
    Note,
}

public class CandidateCommunication : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid CandidateId { get; set; }

    public CommunicationChannel Channel { get; set; }

    public string? Subject { get; set; }

    public required string Body { get; set; }

    // When it was said, which is not when it was logged. A recruiter writing up Friday's
    // calls on Monday is the normal case, so the date is the recruiter's to set and the
    // timestamp below is ours.
    public DateOnly SaidOn { get; set; }

    // Taken from the session, never from the body.
    //
    // The client sends a display name on its own model. Trusting it would mean a log
    // whose author is whatever the sender typed, which is the one field in an audit
    // record that has to be beyond the author's reach.
    public Guid? LoggedByUserId { get; set; }

    public DateTimeOffset LoggedAt { get; set; }
}

public enum CommunicationRefusal
{
    None,

    CandidateNotFound,

    // Nothing to log. A blank entry in a thread is noise that looks like a fact.
    BodyRequired,

    BodyTooLong,

    SubjectTooLong,

    // Dated after today, in the company's own day. A conversation that has not happened
    // yet is not a log entry — it is a reminder, which is a different feature.
    SaidOnInTheFuture,

    // More candidates than anybody logs one message against in a single action.
    TooManyCandidates,
}

public static class CandidateCommunications
{
    public const int LongestBody = 8_000;

    public const int LongestSubject = 300;

    // The bulk case is real — "sent the rejection to everybody still at screening" is one
    // action, and logging it one candidate at a time is how it ends up not logged at all.
    // Bounded because each one is a row and a round trip.
    public const int MostCandidates = 200;

    public static CommunicationRefusal Check(
        string? body,
        string? subject,
        DateOnly saidOn,
        DateOnly today,
        int candidates)
    {
        if (candidates == 0 || candidates > MostCandidates)
        {
            return CommunicationRefusal.TooManyCandidates;
        }

        if (string.IsNullOrWhiteSpace(body))
        {
            return CommunicationRefusal.BodyRequired;
        }

        if (body.Trim().Length > LongestBody)
        {
            return CommunicationRefusal.BodyTooLong;
        }

        if (subject is not null && subject.Trim().Length > LongestSubject)
        {
            return CommunicationRefusal.SubjectTooLong;
        }

        return saidOn > today
            ? CommunicationRefusal.SaidOnInTheFuture
            : CommunicationRefusal.None;
    }

    public static string? Tidy(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
