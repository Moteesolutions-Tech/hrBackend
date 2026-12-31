using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Motee.Api.Contracts;
using Motee.Application.Tenancy;

namespace Motee.Api.Controllers;

// Closing a company account.
//
// No module grant on any of it, and that is deliberate rather than an omission: this is
// the owner's decision and nobody else's, so the check is "are you the owner", made in
// the service against the membership. A permission would be the wrong gate — an access
// level granting admin.settings would then be a level that can delete the company, and
// somebody would grant it without realising.
//
// Four routes because nothing here happens in one step. Requesting changes nothing;
// confirming — from a link sent to the owner's own address — starts the account closing;
// and for thirty days after that, cancelling puts it back. The data is deleted by a
// nightly job and by nothing else.
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/company/closure")]
public class AccountClosureController(ITenantClosureService closures) : ApiControllerBase
{
    // What is in train, if anything, so the settings screen can say "scheduled for
    // deletion on 14 February" rather than offering the button again.
    [HttpGet]
    [Authorize]
    [ProducesResponseType<TenantClosureDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Current(CancellationToken cancellationToken) =>
        Ok(await closures.CurrentAsync(cancellationToken));

    [HttpPost]
    [Authorize]
    [ProducesResponseType<TenantClosureDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Ask(
        CloseAccountRequest request,
        CancellationToken cancellationToken)
    {
        TenantClosureResult result = await closures.RequestAsync(request, cancellationToken);

        return result.Succeeded
            ? Ok(
                result.Closure!,
                "Check your email — nothing has been deleted, and nothing will be until "
                + "you confirm it from that link.")
            : Failure<TenantClosureDto>(StatusFor(result.Outcome), MessageFor(result.Outcome));
    }

    // Following the emailed link, which is the point the account starts closing.
    //
    // [AllowAnonymous] on purpose, and it is the whole reason this gate works: the token
    // is the proof, and requiring a session would make the one check that stops a
    // hijacked session depend on that session. The token is long, hashed at rest, single
    // use and expires in 48 hours.
    [HttpPost("confirm")]
    [AllowAnonymous]
    [ProducesResponseType<TenantClosureDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Confirm(
        ConfirmClosureRequest request,
        CancellationToken cancellationToken)
    {
        TenantClosureResult result = await closures.ConfirmAsync(request.Token, cancellationToken);

        return result.Succeeded
            ? Ok(
                result.Closure!,
                "The account is closing. You can stop this at any point before the date.")
            : Failure<TenantClosureDto>(StatusFor(result.Outcome), MessageFor(result.Outcome));
    }

    [HttpPost("cancel")]
    [Authorize]
    [ProducesResponseType<TenantClosureDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Cancel(CancellationToken cancellationToken)
    {
        TenantClosureResult result = await closures.CancelAsync(cancellationToken);

        return result.Succeeded
            ? Ok(result.Closure!, "The account will not be closed. Everybody has access again.")
            : Failure<TenantClosureDto>(StatusFor(result.Outcome), MessageFor(result.Outcome));
    }

    private static string StatusFor(ClosureOutcome outcome) => outcome switch
    {
        ClosureOutcome.NotTheOwner => MoteeStatusCodes.Forbidden,
        ClosureOutcome.NothingInTrain or ClosureOutcome.TokenNotValid =>
            MoteeStatusCodes.NotFound,
        ClosureOutcome.AlreadyRequested => MoteeStatusCodes.Conflict,
        _ => MoteeStatusCodes.InvalidRequest,
    };

    private static string MessageFor(ClosureOutcome outcome) => outcome switch
    {
        // Says which person, because the obvious next move — granting themselves more
        // permissions — would not help, and somebody would spend an afternoon on it.
        ClosureOutcome.NotTheOwner =>
            "Only the account owner can close the company account.",
        ClosureOutcome.NameDoesNotMatch =>
            "That is not the company's name. Type it exactly as it appears above.",
        ClosureOutcome.AlreadyRequested =>
            "A closure has already been requested. Check the owner's email for the "
            + "confirmation link, or cancel it first.",
        ClosureOutcome.NothingInTrain => "No closure is in progress.",
        ClosureOutcome.TokenNotValid =>
            "That link is not valid any more. Ask again from Settings to start over.",
        ClosureOutcome.ReasonTooLong => "Keep the reason shorter.",

        // The one failure with no way round it from here: the confirmation has nowhere
        // to go, so the gate cannot be opened at all.
        ClosureOutcome.NoOwnerEmail =>
            "The account owner has no email address on file, so the confirmation cannot "
            + "be sent. Add one first.",
        _ => "Could not close the account.",
    };
}

public sealed record ConfirmClosureRequest
{
    public required string Token { get; init; }
}
