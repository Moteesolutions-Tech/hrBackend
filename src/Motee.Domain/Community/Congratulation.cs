using Motee.Domain.Common;

namespace Motee.Domain.Community;

// One person congratulating another on an occasion the calendar already knows about.
//
// Lighter than a kudos post on purpose. Kudos is a public message about somebody's
// work, written and read on a wall; a congratulation is one click on a birthday card
// — no category, no values, and nothing that belongs in a feed. Making people write a
// paragraph to say happy birthday is how nobody says happy birthday.
//
// Stored rather than kept in the browser, which is where it was: the web app held a Set
// of ids in component state, so the button reset on every refresh, two people could not
// see each other's, and the person being congratulated was never told at all.
public class Congratulation : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    // Who it is for.
    public Guid PersonEmployeeId { get; set; }

    public CelebrationOccasion Occasion { get; set; }

    // Which occurrence. A birthday comes round every year, so without the date somebody
    // could congratulate a colleague once and never again.
    public DateOnly OccasionOn { get; set; }

    public Guid FromEmployeeId { get; set; }

    public Guid? FromUserId { get; set; }

    // Optional, and usually empty. The click is the message.
    public string? Message { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

public enum CelebrationOccasion
{
    Birthday,
    Anniversary,

    // Somebody's first day — a welcome rather than a congratulation, but the same
    // gesture and the same card.
    NewHire,

    // Not drawn by the calendar yet. Here because the web app's filter offers it and a
    // promotion is the occasion people most want to mark.
    Promotion,
}

public static class Celebrations
{
    public const int LongestMessage = 500;

    // The id the calendar gives a celebration, rebuilt here so a congratulation can be
    // matched to the card it was sent from without the client inventing a second
    // format. One place, because two readings of this would come apart silently: the
    // only symptom is a card whose count never moves.
    public static string KeyOf(CelebrationOccasion occasion, Guid personId, DateOnly on) =>
        occasion switch
        {
            // A first day happens once, so the calendar does not date its id.
            CelebrationOccasion.NewHire => $"starter:{personId:D}",
            CelebrationOccasion.Promotion => $"promotion:{personId:D}:{on:yyyy-MM-dd}",
            CelebrationOccasion.Anniversary => $"anniversary:{personId:D}:{on:yyyy-MM-dd}",
            _ => $"birthday:{personId:D}:{on:yyyy-MM-dd}",
        };

    public static string Describe(CelebrationOccasion occasion) => occasion switch
    {
        CelebrationOccasion.Anniversary => "work anniversary",
        CelebrationOccasion.NewHire => "first day",
        CelebrationOccasion.Promotion => "promotion",
        _ => "birthday",
    };
}
