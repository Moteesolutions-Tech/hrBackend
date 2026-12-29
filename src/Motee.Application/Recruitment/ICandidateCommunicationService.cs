using Motee.Domain.Recruitment;

namespace Motee.Application.Recruitment;

// The record of what was said to a candidate.
//
// A log, not a sender. Recruiters email and ring people from their own accounts; what
// this owns is the record of having done it. There is no update and no delete,
// deliberately — a log you can rewrite answers "what do we say we said" rather than "what
// did we say", and the second is the only question worth keeping a log for.
public interface ICandidateCommunicationService
{
    // One candidate's thread, newest first.
    Task<IReadOnlyList<CandidateCommunicationDto>> ForCandidateAsync(
        Guid candidateId,
        CancellationToken cancellationToken = default);

    // Logs one message against one or more candidates.
    //
    // Bulk because "sent the rejection to everybody still at screening" is one action,
    // and logging it one applicant at a time is how it ends up not logged at all.
    Task<CommunicationResult> LogAsync(
        LogCommunicationRequest request,
        CancellationToken cancellationToken = default);
}

public sealed record LogCommunicationRequest
{
    public required IReadOnlyList<Guid> CandidateIds { get; init; }

    public CommunicationChannel Channel { get; init; } = CommunicationChannel.Email;

    public string? Subject { get; init; }

    public required string Body { get; init; }

    // When it was said. Defaults to the company's own today when left out, because
    // logging a call as you finish it is the common case and asking for the date again
    // is friction.
    //
    // Backdating is allowed — writing up Friday's calls on Monday is normal — and
    // forward-dating is not: a conversation that has not happened is a reminder, not a
    // log entry.
    public DateOnly? SaidOn { get; init; }
}

public sealed record CandidateCommunicationDto
{
    public required Guid Id { get; init; }

    public required Guid CandidateId { get; init; }

    public required CommunicationChannel Channel { get; init; }

    public string? Subject { get; init; }

    public required string Body { get; init; }

    public required DateOnly SaidOn { get; init; }

    // Resolved from the account that logged it, never from what the client sent. The
    // author of an audit entry is the one field that has to be beyond the author's reach.
    public string? By { get; init; }

    public required DateTimeOffset LoggedAt { get; init; }
}

public sealed record CommunicationResult
{
    public required CommunicationRefusal Refusal { get; init; }

    // One row per candidate, in the order they were given.
    public IReadOnlyList<CandidateCommunicationDto> Logged { get; init; } = [];

    // The candidate that was refused, where naming one helps.
    public Guid? CandidateId { get; init; }

    public bool Succeeded => Refusal == CommunicationRefusal.None;

    public static CommunicationResult Failed(
        CommunicationRefusal refusal, Guid? candidateId = null) =>
        new() { Refusal = refusal, CandidateId = candidateId };

    public static CommunicationResult Ok(IReadOnlyList<CandidateCommunicationDto> logged) =>
        new() { Refusal = CommunicationRefusal.None, Logged = logged };
}
