using Motee.Domain.Community;

namespace Motee.Application.Community;

// Congratulating a colleague on a birthday, an anniversary or a first day.
//
// Separate from kudos, which is a public post about somebody's work. A congratulation
// is one click on a card, and the only thing it has to do is reach the person and stay
// clicked.
public interface ICongratulationService
{
    // What has been sent for the occasions falling in a window, so the celebration
    // cards can draw their counts and their own button state.
    //
    // Keyed by the same string the calendar gives the celebration, so the client joins
    // the two without inventing a second format.
    Task<IReadOnlyList<CongratulationTallyDto>> TallyAsync(
        DateOnly from,
        DateOnly to,
        CancellationToken cancellationToken = default);

    Task<CongratulationResult> SendAsync(
        CongratulationRequest request,
        CancellationToken cancellationToken = default);
}

public enum CongratulationOutcome
{
    Succeeded,

    // The signed-in account has no employee record. The account owner is permanently
    // in this state: they run the company rather than work there, so they have no
    // colleague relationship to congratulate from.
    NoEmployeeRecord,

    PersonNotFound,

    // Congratulating yourself.
    NotYourOwnOccasion,

    // Already sent for this occasion. The second click is the button not having
    // updated, not a second greeting.
    AlreadySent,

    MessageTooLong,

    // An occasion dated in the future. Nobody has had next month's birthday yet, and a
    // card sent early would sit unread until the day it was for had passed.
    NotYet,
}

public sealed record CongratulationRequest
{
    public required Guid PersonEmployeeId { get; init; }

    public required CelebrationOccasion Occasion { get; init; }

    // Which occurrence — a birthday comes round every year.
    public required DateOnly OccasionOn { get; init; }

    // Optional, and usually empty. The click is the message.
    public string? Message { get; init; }
}

public sealed record CongratulationResult
{
    public required CongratulationOutcome Outcome { get; init; }

    public CongratulationTallyDto? Tally { get; init; }

    public bool Succeeded => Outcome == CongratulationOutcome.Succeeded;

    public static CongratulationResult Failed(CongratulationOutcome outcome) =>
        new() { Outcome = outcome };

    public static CongratulationResult Ok(CongratulationTallyDto tally) =>
        new() { Outcome = CongratulationOutcome.Succeeded, Tally = tally };
}

public sealed record CongratulationTallyDto
{
    // The calendar's own id for the celebration: "birthday:{employeeId}:2026-04-18".
    public required string OccasionKey { get; init; }

    public required Guid PersonEmployeeId { get; init; }

    public required CelebrationOccasion Occasion { get; init; }

    public required DateOnly OccasionOn { get; init; }

    public required int Count { get; init; }

    // Whether the person reading this has already sent one, which is what decides
    // whether the button says Congratulate or Congratulated.
    public required bool Mine { get; init; }

    // Who sent them, for the card's row of faces. Names rather than ids: the card
    // prints them, and resolving a list of ids to names is a second round trip.
    public required IReadOnlyList<string> From { get; init; }
}
