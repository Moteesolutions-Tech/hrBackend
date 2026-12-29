using Motee.Domain.Recruitment;

namespace Motee.Tests.Recruitment;

// C2 — the rule behind a token-only offer-letter link, without a database.
//
// Everything here is about what a candidate is told when the link does not work, and the
// order those answers come in. A candidate has no account and no support channel beyond
// the person who emailed them, so a wrong message is not a cosmetic problem: "your link
// expired" sends somebody to ask for a new one, and if the real answer was "you have
// already signed" or "the offer was withdrawn", that request cannot be granted.
public class OfferSignatureTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 9, 0, 0, TimeSpan.Zero);

    private static OfferSignature Link(
        DateTimeOffset? signedAt = null,
        DateTimeOffset? revokedAt = null,
        TimeSpan? age = null) => new()
        {
            Id = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            CandidateOfferId = Guid.NewGuid(),
            TokenHash = new string('a', OfferSignatures.HashLength),
            CreatedAt = Now - (age ?? TimeSpan.Zero),
            ExpiresAt = OfferSignatures.ExpiresAt(Now - (age ?? TimeSpan.Zero)),
            SignedAt = signedAt,
            RevokedAt = revokedAt,
        };

    // ── the ordinary case ────────────────────────────────────────────────────

    [Fact]
    public void AFreshLinkAgainstAnOpenOfferWorks() =>
        Assert.Equal(
            OfferSignatureOutcome.Valid,
            OfferSignatures.Evaluate(Link(), OfferStatus.Sent, Now));

    [Fact]
    public void ALinkExpiresAfterAFortnight()
    {
        Assert.Equal(
            OfferSignatureOutcome.Valid,
            OfferSignatures.Evaluate(
                Link(age: TimeSpan.FromDays(13)), OfferStatus.Sent, Now));

        Assert.Equal(
            OfferSignatureOutcome.Expired,
            OfferSignatures.Evaluate(
                Link(age: TimeSpan.FromDays(15)), OfferStatus.Sent, Now));
    }

    // The boundary, because a link that dies a millisecond early is a candidate turned
    // away on the fourteenth day with a link that says it is good for fourteen days.
    [Fact]
    public void ALinkIsDeadExactlyOnItsExpiry()
    {
        OfferSignature link = Link();

        Assert.Equal(
            OfferSignatureOutcome.Valid,
            OfferSignatures.Evaluate(link, OfferStatus.Sent, link.ExpiresAt.AddTicks(-1)));

        Assert.Equal(
            OfferSignatureOutcome.Expired,
            OfferSignatures.Evaluate(link, OfferStatus.Sent, link.ExpiresAt));
    }

    // ── once only ────────────────────────────────────────────────────────────

    [Fact]
    public void ASignedLinkCannotBeUsedAgain() =>
        Assert.Equal(
            OfferSignatureOutcome.Consumed,
            OfferSignatures.Evaluate(Link(signedAt: Now), OfferStatus.Sent, Now));

    // The precedence that matters most. Somebody who signed and later clicks the link in
    // the same email must read "you have signed", never "this expired" — the second sends
    // them back to HR asking for a link nobody should issue.
    [Fact]
    public void HavingSignedOutranksHavingExpired() =>
        Assert.Equal(
            OfferSignatureOutcome.Consumed,
            OfferSignatures.Evaluate(
                Link(signedAt: Now - TimeSpan.FromDays(20), age: TimeSpan.FromDays(30)),
                OfferStatus.Sent,
                Now));

    // And over a closed offer, because signing is usually what closes it: the candidate
    // signs, HR records the acceptance, the candidate reopens the email.
    [Fact]
    public void HavingSignedOutranksTheOfferBeingClosed() =>
        Assert.Equal(
            OfferSignatureOutcome.Consumed,
            OfferSignatures.Evaluate(Link(signedAt: Now), OfferStatus.Accepted, Now));

    // ── withdrawn by HR ──────────────────────────────────────────────────────

    [Fact]
    public void ARevokedLinkIsRefused() =>
        Assert.Equal(
            OfferSignatureOutcome.Revoked,
            OfferSignatures.Evaluate(Link(revokedAt: Now), OfferStatus.Sent, Now));

    [Fact]
    public void BeingRevokedOutranksHavingExpired() =>
        Assert.Equal(
            OfferSignatureOutcome.Revoked,
            OfferSignatures.Evaluate(
                Link(revokedAt: Now - TimeSpan.FromDays(1), age: TimeSpan.FromDays(30)),
                OfferStatus.Sent,
                Now));

    // ── the offer behind it ──────────────────────────────────────────────────

    // The fault this prevents. A withdrawn letter that can still be signed produces a
    // signature that looks like an agreement neither side has.
    [Theory]
    [InlineData(OfferStatus.Withdrawn)]
    [InlineData(OfferStatus.Rejected)]
    [InlineData(OfferStatus.Accepted)]
    public void AnOfferThatIsNoLongerOpenCannotBeSigned(OfferStatus status) =>
        Assert.Equal(
            OfferSignatureOutcome.OfferClosed,
            OfferSignatures.Evaluate(Link(), status, Now));

    // "The offer was withdrawn" is the truth; "your link expired" would have them asking
    // for a replacement that cannot exist.
    [Fact]
    public void AWithdrawnOfferOutranksAnExpiredLink() =>
        Assert.Equal(
            OfferSignatureOutcome.OfferClosed,
            OfferSignatures.Evaluate(
                Link(age: TimeSpan.FromDays(30)), OfferStatus.Withdrawn, Now));

    // ── is there a link out there ────────────────────────────────────────────

    // Asked when a second link is issued and when one is revoked, and deliberately blind
    // to the offer: a withdrawn offer still has an outstanding link to invalidate.
    [Fact]
    public void OnlyAnUntouchedUnexpiredLinkIsLive()
    {
        Assert.True(OfferSignatures.IsLive(Link(), Now));
        Assert.False(OfferSignatures.IsLive(Link(signedAt: Now), Now));
        Assert.False(OfferSignatures.IsLive(Link(revokedAt: Now), Now));
        Assert.False(OfferSignatures.IsLive(Link(age: TimeSpan.FromDays(30)), Now));
    }

    // ── what the candidate typed ─────────────────────────────────────────────

    [Fact]
    public void ATypedNameIsTrimmedAndBlankIsNotASignature()
    {
        Assert.Equal("Ada Okafor", OfferSignatures.NameAsSigned("  Ada Okafor  "));
        Assert.Null(OfferSignatures.NameAsSigned("   "));
        Assert.Null(OfferSignatures.NameAsSigned(""));
        Assert.Null(OfferSignatures.NameAsSigned(null));
    }

    // Truncated, not refused. A browser string that will not fit is no reason to turn a
    // signature away, and the first 500 characters identify the browser.
    [Fact]
    public void ALongBrowserStringIsShortenedRatherThanRefused()
    {
        Assert.Equal(
            OfferSignatures.LongestUserAgent,
            OfferSignatures.Shorten(new string('x', 4000), OfferSignatures.LongestUserAgent)!
                .Length);

        Assert.Equal("Mozilla/5.0", OfferSignatures.Shorten("Mozilla/5.0", 500));
        Assert.Null(OfferSignatures.Shorten(null, 500));
    }
}
