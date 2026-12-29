using Motee.Domain.Common;

namespace Motee.Domain.Recruitment;

// Why a link no longer works, which decides what the candidate is told.
//
// The order matters as much as the values. A candidate who has already signed and comes
// back to the link must be told they have signed, not that it expired — the two send them
// to opposite places, and only one of them is true.
public enum OfferSignatureOutcome
{
    Valid,

    Expired,

    // Already signed. There is nothing more for them to do, and the company has their
    // signature.
    Consumed,

    // HR withdrew the link. Usually because a corrected letter went out behind it.
    Revoked,

    // The offer itself is no longer open: withdrawn by the company, or already answered.
    // Signing a letter the company has pulled is the fault this prevents — the signature
    // would look like an agreement that no longer exists on either side.
    OfferClosed,
}

// A candidate's signature on their offer letter, and the link that let them give it.
//
// One row for both, deliberately. The link is a credential and the signature is evidence,
// and the evidence is only worth something because of which credential produced it: "this
// name was typed by whoever held the link we emailed to this address, from this address,
// at this time, against a file with this hash". Split across two tables that is a join
// somebody can forget to make.
//
// Everything here exists because the signer has no account. For a member of staff the
// session is the evidence — who they were, that they were signed in, which company they
// were in. A candidate has none of that, so the row has to carry its own.
public class OfferSignature : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid CandidateOfferId { get; set; }

    // Only the hash is stored. The raw token exists once, in the emailed link, so a
    // leaked database cannot be used to sign anybody's offer.
    public required string TokenHash { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    public Guid? IssuedByUserId { get; set; }

    public DateTimeOffset? RevokedAt { get; set; }

    public Guid? RevokedByUserId { get; set; }

    // ── filled when the link is used ─────────────────────────────────────────

    // Doubles as the consumed marker. One timestamp rather than a SignedAt beside a
    // ConsumedAt, because two can disagree and then nothing says which is true.
    public DateTimeOffset? SignedAt { get; set; }

    // The name they typed, as they typed it. Not the name on the candidate record: a
    // signature is what the signer wrote, and correcting it to match our spelling would
    // be us signing on their behalf.
    public string? SignedAs { get; set; }

    // The drawn signature, in stored_files with every other upload. Optional — a typed
    // name is a signature, and a trackpad is not always to hand.
    public Guid? SignatureFileId { get; set; }

    // Observed, never sent by the client. A signer who could fill these in could fill
    // them in with anything, which is the opposite of evidence.
    public string? SignedIpAddress { get; set; }

    public string? SignedUserAgent { get; set; }

    // Which file they signed, and its SHA-256 at that moment.
    //
    // The id alone would not do. HR can replace the attachment on an offer, and then the
    // record would claim this candidate signed a letter they never saw. The hash is what
    // makes the claim checkable afterwards: hash the file again and compare.
    public Guid? SignedFileId { get; set; }

    public string? SignedFileHash { get; set; }
}

public static class OfferSignatures
{
    // Long enough to survive a weekend and a conversation with a partner, short enough
    // that a forwarded link does not stay live for months. The same fortnight an employee
    // invitation gets, for the same reasons — see InvitationPolicy.Lifetime.
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(14);

    public const int LongestSignedAs = 200;

    // Browser strings are long and getting longer; this truncates rather than refuses,
    // because a signature is not worth rejecting over the shape of a header.
    public const int LongestUserAgent = 500;

    // Enough for IPv6 with an embedded IPv4 address.
    public const int LongestIpAddress = 45;

    // SHA-256 as lower-case hex.
    public const int HashLength = 64;

    public static DateTimeOffset ExpiresAt(DateTimeOffset issuedAt) => issuedAt.Add(Lifetime);

    // Whether the link works, and if not, why.
    //
    // The offer's own status is a parameter rather than something the caller checks
    // separately, so there is one answer to "can this be signed" instead of two that can
    // disagree.
    public static OfferSignatureOutcome Evaluate(
        OfferSignature signature,
        OfferStatus offer,
        DateTimeOffset now)
    {
        // Consumed outranks everything. Telling somebody their link expired when the
        // company already holds their signature sends them to the wrong screen, and to
        // the wrong conclusion about whether they have accepted.
        if (signature.SignedAt.HasValue)
        {
            return OfferSignatureOutcome.Consumed;
        }

        if (signature.RevokedAt.HasValue)
        {
            return OfferSignatureOutcome.Revoked;
        }

        // Before expiry: "this offer has been withdrawn" is the truth a candidate needs,
        // and "your link expired" would have them asking for a new one that cannot exist.
        if (offer != OfferStatus.Sent)
        {
            return OfferSignatureOutcome.OfferClosed;
        }

        return signature.ExpiresAt <= now
            ? OfferSignatureOutcome.Expired
            : OfferSignatureOutcome.Valid;
    }

    // An outstanding link: not signed, not revoked, not expired. Says nothing about the
    // offer, because this answers "is there a link out there" — which is what issuing a
    // second one and revoking the first both need to know.
    public static bool IsLive(OfferSignature signature, DateTimeOffset now) =>
        signature.SignedAt is null
        && signature.RevokedAt is null
        && signature.ExpiresAt > now;

    // The typed name, trimmed. Blank is not a signature; null here means nothing was
    // typed, and the caller refuses rather than storing an empty string.
    public static string? NameAsSigned(string? typed) =>
        string.IsNullOrWhiteSpace(typed) ? null : typed.Trim();

    // Truncates rather than refuses. A browser string that will not fit is not a reason
    // to turn a signature away, and the first 500 characters identify the browser.
    public static string? Shorten(string? value, int longest) =>
        value is null || value.Length <= longest ? value : value[..longest];
}
