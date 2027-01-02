using System.ComponentModel.DataAnnotations;
using Asp.Versioning;
using Microsoft.AspNetCore.Mvc;
using Motee.Api.Authorization;
using Motee.Api.Contracts;
using Motee.Application.Common;
using Motee.Application.Onboarding;
using Motee.Domain.Authorization;
using Motee.Domain.Onboarding;

namespace Motee.Api.Controllers;

[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/onboarding")]
public class OnboardingController(
    IOnboardingService onboarding,
    IJoinerPackService pack) : ApiControllerBase
{
    private const string Module = "talent.onboarding";

    [HttpGet]
    [ProducesResponseType<PagedResult<OnboardingDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> List(
        [FromQuery] OnboardingQuery query,
        CancellationToken cancellationToken) =>
        Ok(await onboarding.ListAsync(query, cancellationToken));

    // The stages a record can be moved to. Served rather than hard-coded in the client for
    // the same reason as the approvals catalogue: the list is the backend's to decide.
    [HttpGet("catalogue")]
    [ProducesResponseType<OnboardingCatalogue>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public IActionResult Catalogue() =>
        Ok(new OnboardingCatalogue
        {
            Stages = Enum.GetNames<OnboardingStage>(),
            Submissions = Enum.GetNames<OnboardingSubmission>(),
        });

    // The joiner's own record. No permission attribute: this is theirs, and requiring the
    // onboarding module would mean granting every new hire the screen that lists everyone
    // else's onboarding too.
    // The filter separates two answers that used to arrive as the same 404: an owner,
    // who will never have one of these, and an employee whose record is genuinely
    // missing — which is a fault worth chasing.
    [HttpGet("mine")]
    [RequiresEmployee]
    [ProducesResponseType<OnboardingDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Mine(CancellationToken cancellationToken)
    {
        OnboardingDto? record = await onboarding.MineAsync(cancellationToken);

        return record is null
            ? Failure<OnboardingDto>(MoteeStatusCodes.NotFound, "No onboarding record found.")
            : Ok(record);
    }

    // ── the joiner form, signed in ───────────────────────────────────────────
    //
    // The same form as /join/{token}, reached by somebody who already has an account.
    //
    // The invitation token is one-use by design: accepting it sets a password and
    // consumes it. But HR can send a submitted form back for correction, and at that
    // point the only route to the form was the spent link - so a returned form came
    // back 409 "This invitation has already been used" and the joiner could do nothing
    // but ring HR. Their own account is the right credential once they have one.
    //
    // Keyed on the caller's own record, never on an id in the URL, so this cannot be
    // pointed at anybody else's form.

    [HttpGet("mine/pack")]
    [RequiresEmployee]
    [ProducesResponseType<JoinerPackDto>(StatusCodes.Status200OK)]
    public Task<IActionResult> MyPack(CancellationToken cancellationToken) =>
        WithMyRecord(cancellationToken, async recordId =>
            Ok(await pack.GetAsync(recordId, cancellationToken)));

    [HttpGet("mine/pack/requirements")]
    [RequiresEmployee]
    [ProducesResponseType<JoinerPackRequirementsDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> MyRequirements(CancellationToken cancellationToken) =>
        Ok(await pack.RequirementsAsync(cancellationToken));

    [HttpPost("mine/pack/consent")]
    [RequiresEmployee]
    [ProducesResponseType<JoinerPackDto>(StatusCodes.Status200OK)]
    public Task<IActionResult> MyConsent(CancellationToken cancellationToken) =>
        WithMyRecord(cancellationToken, async recordId =>
            PackResponse(await pack.AcceptPrivacyNoticeAsync(recordId, cancellationToken)));

    // A file id, not the bytes. Unlike the token route, somebody signed in can mint one
    // through POST /files, so there is no reason to take the upload twice.
    [HttpPut("mine/pack/documents/{kind}")]
    [RequiresEmployee]
    [ProducesResponseType<JoinerPackDto>(StatusCodes.Status200OK)]
    public Task<IActionResult> AttachMyDocument(
        JoinerDocumentKind kind,
        AttachJoinerDocumentRequest request,
        CancellationToken cancellationToken) =>
        WithMyRecord(cancellationToken, async recordId =>
            PackResponse(await pack.AttachDocumentAsync(
                recordId, kind, request.FileId, cancellationToken)));

    [HttpDelete("mine/pack/documents/{kind}")]
    [RequiresEmployee]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public Task<IActionResult> RemoveMyDocument(
        JoinerDocumentKind kind,
        CancellationToken cancellationToken) =>
        WithMyRecord(cancellationToken, async recordId =>
        {
            JoinerPackOutcome outcome = await pack.RemoveDocumentAsync(
                recordId, kind, cancellationToken);

            return outcome == JoinerPackOutcome.Succeeded
                ? Ok<object?>(null, "Document removed.")
                : Failure<object?>(
                    JoinerPackResponses.StatusFor(outcome),
                    JoinerPackResponses.MessageFor(outcome));
        });

    [HttpPost("mine/pack/guarantors")]
    [RequiresEmployee]
    [ProducesResponseType<JoinerPackDto>(StatusCodes.Status200OK)]
    public Task<IActionResult> SaveMyGuarantors(
        SaveGuarantorsRequest request,
        CancellationToken cancellationToken) =>
        WithMyRecord(cancellationToken, async recordId =>
            PackResponse(await pack.SaveGuarantorsAsync(
                recordId, request.Guarantors, cancellationToken)));

    [HttpPost("mine/pack/tax")]
    [RequiresEmployee]
    [ProducesResponseType<JoinerPackDto>(StatusCodes.Status200OK)]
    public Task<IActionResult> SaveMyStarterTax(
        StarterTaxRequest request,
        CancellationToken cancellationToken) =>
        WithMyRecord(cancellationToken, async recordId =>
            PackResponse(await pack.SaveStarterTaxAsync(recordId, request, cancellationToken)));

    [HttpPost("mine/pack/draft")]
    [RequiresEmployee]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public Task<IActionResult> SaveMyDraft(
        SaveJoinerDraftRequest request,
        CancellationToken cancellationToken) =>
        WithMyRecord(cancellationToken, async recordId =>
        {
            JoinerPackOutcome outcome = await pack.SaveDraftAsync(
                recordId, request.DraftJson, request.Step, cancellationToken);

            return outcome == JoinerPackOutcome.Succeeded
                ? Ok<object?>(null, "Progress saved.")
                : Failure<object?>(
                    JoinerPackResponses.StatusFor(outcome),
                    JoinerPackResponses.MessageFor(outcome));
        });

    // Submitting it again after a correction. DeclareAsync is what puts the submission
    // back in front of HR, and OnboardingLifecycle already allows the round trip.
    //
    // It does not restart the review. The chain the joiner is correcting for is still
    // there, and POST /approvals/{id}/resubmit is what sends it round again — a second
    // chain would ask a fresh set of approvers to read work the first set asked for.
    [HttpPost("mine/pack/declare")]
    [RequiresEmployee]
    [ProducesResponseType<JoinerPackDto>(StatusCodes.Status200OK)]
    public Task<IActionResult> DeclareMyPack(
        DeclareJoinerPackRequest request,
        CancellationToken cancellationToken) =>
        WithMyRecord(cancellationToken, async recordId =>
            PackResponse(await pack.DeclareAsync(
                recordId, request.SignedName, cancellationToken)));

    // The caller's own onboarding record, or a 404 that says so. The whole point of
    // this family is that the record is resolved from the session rather than named by
    // the caller.
    private async Task<IActionResult> WithMyRecord(
        CancellationToken cancellationToken,
        Func<Guid, Task<IActionResult>> action)
    {
        OnboardingDto? record = await onboarding.MineAsync(cancellationToken);

        return record is null
            ? Failure<object?>(MoteeStatusCodes.NotFound, "No onboarding record found.")
            : await action(record.Id);
    }

    private IActionResult PackResponse(JoinerPackResult result) =>
        result.Succeeded
            ? Ok(result.Pack!, "Saved.")
            : Failure<JoinerPackDto>(
                JoinerPackResponses.StatusFor(result.Outcome),
                result.Outstanding.Count > 0
                    ? $"Still needed: {string.Join(", ", result.Outstanding)}."
                    : JoinerPackResponses.MessageFor(result.Outcome));

    [HttpGet("{id:guid}")]
    [ProducesResponseType<OnboardingDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> Get(Guid id, CancellationToken cancellationToken)
    {
        OnboardingDto? record = await onboarding.GetAsync(id, cancellationToken);

        return record is null
            ? Failure<OnboardingDto>(MoteeStatusCodes.NotFound, "Onboarding record not found.")
            : Ok(record);
    }

    [HttpPost("{id:guid}/stage")]
    [ProducesResponseType<OnboardingDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Move(
        Guid id,
        MoveStageRequest request,
        CancellationToken cancellationToken) =>
        Respond(
            await onboarding.MoveAsync(id, request.Stage, cancellationToken),
            "Onboarding stage updated.");

    [HttpPost("{id:guid}/complete")]
    [ProducesResponseType<OnboardingDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Complete(Guid id, CancellationToken cancellationToken) =>
        Respond(await onboarding.CompleteAsync(id, cancellationToken), "Onboarding completed.");

    // Signing off a record that will never pass its gates. The reason is required, and
    // it is what keeps "completed" meaning something: a contractor who needed no
    // induction and a joiner nobody could review both end up Completed otherwise, and
    // afterwards nothing tells them apart.
    [HttpPost("{id:guid}/close")]
    [ProducesResponseType<OnboardingDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Close(
        Guid id,
        CloseOnboardingRequest request,
        CancellationToken cancellationToken) =>
        Respond(
            await onboarding.CloseAsync(id, request.Reason, cancellationToken),
            "Onboarding closed.");

    private IActionResult Respond(OnboardingResult result, string message) =>
        result.Succeeded
            ? Ok(result.Record!, message)
            : Failure<OnboardingDto>(StatusFor(result.Outcome), MessageFor(result.Outcome));

    private static string StatusFor(OnboardingOutcome outcome) => outcome switch
    {
        OnboardingOutcome.NotFound => MoteeStatusCodes.NotFound,
        OnboardingOutcome.NotAllowed
            or OnboardingOutcome.ReviewIncomplete
            or OnboardingOutcome.TasksIncomplete => MoteeStatusCodes.Conflict,
        OnboardingOutcome.ReviewUnstartable or OnboardingOutcome.ReasonRequired =>
            MoteeStatusCodes.InvalidRequest,
        _ => MoteeStatusCodes.InternalServerError,
    };

    private static string MessageFor(OnboardingOutcome outcome) => outcome switch
    {
        OnboardingOutcome.NotFound => "Onboarding record not found.",
        OnboardingOutcome.NotAllowed => "That is not a move this onboarding can make.",

        // Says where it is stuck, because "not allowed" would send HR looking for a
        // permission problem when what they need is to chase an approver.
        OnboardingOutcome.ReviewIncomplete =>
            "This joiner's submission has not been approved yet.",
        OnboardingOutcome.ReviewUnstartable =>
            "No approval chain could be started for onboarding. Check the workflow "
            + "configuration.",

        // Named, because the thing to do about it is on another screen: the joiner's
        // checklist, not this record.
        OnboardingOutcome.TasksIncomplete =>
            "Required tasks on this joiner's checklist are still open. Close the "
            + "onboarding early if they are not going to be done.",
        OnboardingOutcome.ReasonRequired =>
            "Say why this onboarding is being closed early.",
        _ => "Could not update the onboarding record.",
    };
}

public sealed record MoveStageRequest
{
    public required OnboardingStage Stage { get; init; }
}

public sealed record CloseOnboardingRequest
{
    // Required by the service as well as by the attribute. A blank string passes model
    // validation on a required property, and "closed early: " helps nobody.
    [Required]
    public required string Reason { get; init; }
}

// A named type rather than an anonymous object, so the published document can describe
// it. An anonymous payload reaches the frontend as "data": null — and these are the
// dropdown values a screen is built from, which is the worst thing to leave undocumented.
public sealed record OnboardingCatalogue
{
    public required IReadOnlyList<string> Stages { get; init; }

    public required IReadOnlyList<string> Submissions { get; init; }
}
