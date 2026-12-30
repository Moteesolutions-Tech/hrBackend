using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Motee.Api.Contracts;
using Motee.Api.Http;
using Motee.Application.Recruitment;

namespace Motee.Api.Controllers;

// Reading and signing an offer letter, with no account.
//
// The second anonymous door into the product, after the careers link, and it is held shut
// the same way. The token is the only credential, so nothing here takes an id the caller
// supplies — not the offer's, not the candidate's, not the company's. The responses are
// built from a separate DTO that names its fields, so nothing internal can leak through a
// projection. And the write is rate-limited harder than the read.
//
// One thing it does that the careers link does not: it records who signed. The typed name,
// the time, the address the request came from, the browser string and the SHA-256 of the
// letter as it stood at that moment. A member of staff signing something has a session
// behind them that says all of this; a candidate has nothing, so the row has to carry its
// own evidence.
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/public/offer-letters")]
[AllowAnonymous]
[EnableRateLimiting(RateLimitSetup.CareersPolicy)]
public class PublicOfferLettersController(
    IPublicOfferSignatureService offers) : ApiControllerBase
{
    private const string LinkGone =
        "This link no longer works. It may have been replaced by a newer one, or the "
        + "offer withdrawn. Check with whoever sent it to you.";

    // The letter, who it is for, and a link to the document itself.
    [HttpGet("{token}")]
    [ProducesResponseType<PublicOfferDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Get(string token, CancellationToken cancellationToken)
    {
        PublicOfferReadResult result = await offers.ReadAsync(token, cancellationToken);

        return result.Succeeded
            ? Ok(result.Offer!)
            : Failure<PublicOfferDto>(StatusFor(result.Outcome), MessageFor(result.Outcome));
    }

    // Signing it. Works once: the same link afterwards reads as already signed rather than
    // offering the form again, so a candidate who clicks twice does not wonder which one
    // counted.
    //
    // The body carries only what the candidate typed and drew. The address and the browser
    // are read off the request — evidence a signer can fill in themselves is not evidence.
    [HttpPost("{token}/sign")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [EnableRateLimiting(RateLimitSetup.CareersWritePolicy)]
    public async Task<IActionResult> Sign(
        string token,
        PublicOfferSignRequest request,
        CancellationToken cancellationToken)
    {
        PublicOfferSignResult result = await offers.SignAsync(token, request, cancellationToken);

        return result.Succeeded
            ? Ok<object?>(
                null,
                "Thank you. Your signed offer letter has been sent to the company.")
            : Failure<object?>(StatusFor(result.Outcome), MessageFor(result.Outcome));
    }

    private static string StatusFor(PublicOfferOutcome outcome) => outcome switch
    {
        PublicOfferOutcome.LinkNotFound => MoteeStatusCodes.NotFound,

        // Not bad requests: nothing the candidate sent is wrong, the link or the offer
        // has moved on.
        PublicOfferOutcome.Expired
            or PublicOfferOutcome.AlreadySigned
            or PublicOfferOutcome.Revoked
            or PublicOfferOutcome.OfferClosed => MoteeStatusCodes.Conflict,

        // Nor is this one. The letter has gone from storage, which is ours to fix.
        PublicOfferOutcome.LetterUnavailable => MoteeStatusCodes.InternalServerError,
        _ => MoteeStatusCodes.InvalidRequest,
    };

    // Each one says what happened and what to do next, because the reader has no account,
    // no support channel and nobody to ask but the person who emailed them. "This link no
    // longer works" against an offer that was withdrawn sends somebody back asking for a
    // replacement that should never be issued.
    private static string MessageFor(PublicOfferOutcome outcome) => outcome switch
    {
        PublicOfferOutcome.LinkNotFound => LinkGone,

        PublicOfferOutcome.Expired =>
            "This signing link has expired. Ask whoever sent it to issue a new one.",

        PublicOfferOutcome.AlreadySigned =>
            "This offer letter has already been signed. There is nothing further to do, "
            + "and the company has your signature.",

        PublicOfferOutcome.Revoked =>
            "This signing link has been withdrawn, usually because an updated letter is "
            + "on its way. Check with whoever sent it to you.",

        PublicOfferOutcome.OfferClosed =>
            "This offer is no longer open, so it cannot be signed. Check with whoever "
            + "sent it to you.",

        PublicOfferOutcome.NameRequired =>
            "Please type your full name as your signature.",

        PublicOfferOutcome.LetterUnavailable =>
            "The offer letter could not be opened. Please tell whoever sent you this "
            + "link, and nothing has been signed.",

        _ => LinkGone,
    };
}
