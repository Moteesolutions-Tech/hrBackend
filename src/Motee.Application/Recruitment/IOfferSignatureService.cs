using Motee.Domain.Recruitment;

namespace Motee.Application.Recruitment;

public enum OfferSignatureResultCode
{
    Succeeded,

    CandidateNotFound,

    OfferNotFound,

    // There is no letter to sign. Refused rather than issuing a link to an empty page:
    // the candidate would open it, find nothing, and ask what they were meant to do.
    NoLetterAttached,

    // The offer is withdrawn or already answered, so there is nothing to sign.
    OfferClosed,

    // Nothing outstanding to withdraw. Answered with a 200 rather than a refusal: the
    // caller asked for there to be no live link and there is none, so the request
    // succeeded. Its own value so the screen can say "there was no link out" instead of
    // "link withdrawn", which would be a lie about an email nobody sent.
    NoLiveLink,
}

// HR's side of the offer signature: issuing the link, withdrawing it, and reading back
// what came in.
public interface IOfferSignatureService
{
    // Issues a link and invalidates any outstanding one.
    //
    // The raw token comes back exactly once, in LinkResult.Token, and is never stored or
    // readable again — only its hash is kept. A caller that loses it issues another.
    Task<OfferSignatureLinkResult> IssueAsync(
        Guid candidateId,
        Guid offerId,
        CancellationToken cancellationToken = default);

    // Every link ever issued for this offer, newest first, with the signature on the one
    // that was used. The history rather than the latest, because "we sent three and they
    // signed the second" is the question asked when a letter was corrected.
    Task<IReadOnlyList<OfferSignatureDto>> ForOfferAsync(
        Guid candidateId,
        Guid offerId,
        CancellationToken cancellationToken = default);

    // Kills the outstanding link without issuing a replacement. Used when a letter goes
    // out with the wrong figure in it and the corrected one is not ready.
    Task<OfferSignatureResultCode> RevokeAsync(
        Guid candidateId,
        Guid offerId,
        CancellationToken cancellationToken = default);
}

public sealed record OfferSignatureLinkResult
{
    public required OfferSignatureResultCode Outcome { get; init; }

    // The raw token, this once. Everything else about the link is in Link.
    public string? Token { get; init; }

    public OfferSignatureDto? Link { get; init; }

    public bool Succeeded => Outcome == OfferSignatureResultCode.Succeeded;

    public static OfferSignatureLinkResult Failed(OfferSignatureResultCode outcome) =>
        new() { Outcome = outcome };

    public static OfferSignatureLinkResult Ok(string token, OfferSignatureDto link) =>
        new() { Outcome = OfferSignatureResultCode.Succeeded, Token = token, Link = link };
}

// A link and, if it was used, the signature that came through it.
//
// The token is not here and never will be. HR gets it once from IssueAsync, to put in the
// email; a list endpoint that returned it would mean anybody who can read the recruitment
// module can sign on a candidate's behalf.
public sealed record OfferSignatureDto
{
    public required Guid Id { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public required DateTimeOffset ExpiresAt { get; init; }

    public DateTimeOffset? RevokedAt { get; init; }

    // Where the link stands now, with the offer's own status folded in. The screen shows
    // this rather than working it out from the dates, so HR and the candidate are reading
    // the same answer.
    public required OfferSignatureOutcome Status { get; init; }

    public DateTimeOffset? SignedAt { get; init; }

    public string? SignedAs { get; init; }

    public Guid? SignatureFileId { get; init; }

    // The evidence. Shown to HR because that is the point of collecting it — a signature
    // nobody can inspect is a tick in a box.
    public string? SignedIpAddress { get; init; }

    public string? SignedUserAgent { get; init; }

    public Guid? SignedFileId { get; init; }

    public string? SignedFileHash { get; init; }

    // Whether the attached letter is still the one that was signed. Computed on read by
    // hashing the file again: false means somebody replaced the attachment after signing,
    // and the signature no longer covers what is on the record.
    public bool? SignedFileStillMatches { get; init; }
}

// ── the candidate's side ────────────────────────────────────────────────────

public enum PublicOfferOutcome
{
    Succeeded,

    // No such link. One answer for a token that never existed, one that was replaced and
    // an offer since deleted, so probing tells nobody anything.
    LinkNotFound,

    Expired,

    // Already signed. The page says so rather than offering the form again.
    AlreadySigned,

    Revoked,

    // The offer was withdrawn or already answered.
    OfferClosed,

    // No typed name. A drawn squiggle on its own is not attributable to anybody.
    NameRequired,

    // The letter has gone from storage between the link being issued and used. Its own
    // answer because there is nothing the candidate can do and nothing they did wrong.
    LetterUnavailable,
}

// What a candidate holding the link may read.
//
// Deliberately not OfferDto, and for the same reason PublicVacancyDto is not VacancyDto.
// The offer carries HR's internal note and the response note; a separate type means a
// field added to the offer does not arrive on the open internet by accident.
public sealed record PublicOfferDto
{
    public required string CompanyName { get; init; }

    public string? CompanyLogoUrl { get; init; }

    // Their own name as the company holds it, so the page can greet them and they can
    // see it is addressed to the right person before they type theirs.
    public required string CandidateName { get; init; }

    public required string PositionTitle { get; init; }

    public decimal? Salary { get; init; }

    public string? Currency { get; init; }

    public DateOnly? StartDate { get; init; }

    // The letter itself, as a link that expires. Not the bytes: the page renders it in a
    // viewer, and a base64 document in a JSON body is a response nobody can cache.
    public required string LetterUrl { get; init; }

    public required string LetterFileName { get; init; }

    public required DateTimeOffset ExpiresAt { get; init; }
}

public sealed record PublicOfferSignRequest
{
    // What they type into the box. The signature.
    public required string SignedAs { get; init; }

    // The drawn signature as the canvas produced it: a PNG data URL, or raw base64.
    // Optional — a typed name is a signature.
    public string? SignatureImage { get; init; }
}

public sealed record PublicOfferSignResult
{
    public required PublicOfferOutcome Outcome { get; init; }

    public DateTimeOffset? SignedAt { get; init; }

    public bool Succeeded => Outcome == PublicOfferOutcome.Succeeded;

    public static PublicOfferSignResult Failed(PublicOfferOutcome outcome) =>
        new() { Outcome = outcome };

    public static PublicOfferSignResult Ok(DateTimeOffset signedAt) =>
        new() { Outcome = PublicOfferOutcome.Succeeded, SignedAt = signedAt };
}

public sealed record PublicOfferReadResult
{
    public required PublicOfferOutcome Outcome { get; init; }

    public PublicOfferDto? Offer { get; init; }

    public bool Succeeded => Outcome == PublicOfferOutcome.Succeeded;

    public static PublicOfferReadResult Failed(PublicOfferOutcome outcome) =>
        new() { Outcome = outcome };

    public static PublicOfferReadResult Ok(PublicOfferDto offer) =>
        new() { Outcome = PublicOfferOutcome.Succeeded, Offer = offer };
}

// Reading and signing an offer letter with no account.
//
// Both methods take the token and nothing else that identifies anybody. The token is the
// candidate's only credential, so it is the only thing that decides what is reachable —
// a method taking an offer id would let anybody holding any link sign any offer at any
// company. The IP address and browser are read from the request, never from the body:
// evidence a signer can fill in themselves is not evidence.
public interface IPublicOfferSignatureService
{
    Task<PublicOfferReadResult> ReadAsync(
        string token,
        CancellationToken cancellationToken = default);

    Task<PublicOfferSignResult> SignAsync(
        string token,
        PublicOfferSignRequest request,
        CancellationToken cancellationToken = default);
}
