using Motee.Domain.Common;

namespace Motee.Domain.Helpdesk;

// A question answered once, so it stops being a ticket.
//
// Deliberately not a knowledge article. An article is a document somebody reads; an FAQ
// is a question attached to the help desk's own categories, which is what makes "how
// many of our payroll questions could have been self-served" answerable. Folding the
// two together would lose that and put policy documents in a ticket form's dropdown.
public class HelpdeskFaq : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public TicketCategory Category { get; set; } = TicketCategory.Other;

    public required string Question { get; set; }

    public required string Answer { get; set; }

    // Ordering within a category, so the common questions come first rather than the
    // oldest.
    public int Sequence { get; set; }

    // Unpublished drafts, so somebody can write one and have it reviewed before the
    // whole company reads it.
    public bool IsPublished { get; set; } = true;

    public int Views { get; set; }

    // How many people said it answered them. The only signal there is about whether an
    // FAQ is doing its job.
    public int HelpfulCount { get; set; }

    public Guid? CreatedByUserId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

public enum FaqRefusal
{
    None,
    QuestionRequired,
    AnswerRequired,

    // The same question twice in one category is two answers to it, and whichever the
    // screen reads first wins.
    DuplicateQuestion,

    // Longer than the column holds. Refused with a reason rather than truncated: an
    // answer cut off mid-sentence is worse than one that would not save.
    QuestionTooLong,
}

public static class HelpdeskFaqs
{
    public const int LongestQuestion = 300;

    public static FaqRefusal Refusal(string? question, string? answer)
    {
        if (string.IsNullOrWhiteSpace(question))
        {
            return FaqRefusal.QuestionRequired;
        }

        // An FAQ with no answer is a question nobody has answered, which is what the
        // help desk is for.
        if (string.IsNullOrWhiteSpace(answer))
        {
            return FaqRefusal.AnswerRequired;
        }

        return question.Trim().Length > LongestQuestion
            ? FaqRefusal.QuestionTooLong
            : FaqRefusal.None;
    }

    // Whether an FAQ has earned its place: read often enough to matter, and said to
    // help by enough of the people who read it.
    //
    // Both halves, because either alone misleads. An FAQ read a thousand times and
    // marked helpful twice is answering the wrong question; one marked helpful by both
    // the people who read it is not yet evidence of anything.
    public static bool IsEffective(int views, int helpfulCount, int minimumViews = 10) =>
        views >= minimumViews && helpfulCount * 2 >= views;
}
