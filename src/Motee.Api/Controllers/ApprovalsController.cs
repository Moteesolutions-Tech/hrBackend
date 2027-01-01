using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Motee.Api.Authorization;
using Motee.Api.Contracts;
using Motee.Application.Approvals;
using Motee.Application.Common;
using Motee.Domain.Approvals;
using Motee.Domain.Authorization;

namespace Motee.Api.Controllers;

// Approvals in flight. Deliberately no "start" endpoint: a chain is started by the module
// that needs it — onboarding, offboarding, leave — never by a client, or a caller could
// raise an approval for something that never happened.
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/approvals")]
public class ApprovalsController(IApprovalService approvals) : ApiControllerBase
{
    private const string Module = "submissions.queue";

    // What is waiting on the person asking. No permission beyond being signed in: this
    // is their own queue, and gating it behind a module would hide from a line manager
    // the very thing they have been asked to decide.
    //
    // Signed in is still a requirement, and had been left off. With no fallback policy
    // configured, dropping the permission attribute dropped authentication with it, and
    // this answered an anonymous caller with an empty page rather than a 401. Nothing
    // leaked — the tenant filter matches nothing without a tenant — but that is the
    // query filter failing closed, not this endpoint deciding anything.
    //
    // Authorize rather than RequiresEmployee: an approver is whoever the step resolved
    // to, which need not be an employee.
    [Authorize]
    [HttpGet("my-queue")]
    [ProducesResponseType<PagedResult<ApprovalDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> MyQueue(
        [FromQuery] PagedQuery query,
        CancellationToken cancellationToken) =>
        Ok(await approvals.MyQueueAsync(query, cancellationToken));

    // The request types somebody may raise here, with the fields each one asks for.
    //
    // Behind Create rather than View: this is the list of what you may submit, so the
    // permission that matters is the one to submit. Self-service holds it — raising a
    // request is self-service, like booking leave.
    [HttpGet("document-types")]
    [ProducesResponseType<IReadOnlyList<RaisableTypeDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Create)]
    public async Task<IActionResult> DocumentTypes(CancellationToken cancellationToken) =>
        Ok(await approvals.DocumentTypesAsync(cancellationToken));

    // Raising a request of a type with no module of its own.
    //
    // The one place a client may start a chain, which is why the class comment above
    // says there is no "start" endpoint — and it is still true of the module-driven
    // types, which this refuses. For the six nothing else starts, the approval is the
    // record, so there is no earlier thing for a module to have created.
    [HttpPost]
    [ProducesResponseType<ApprovalDto>(StatusCodes.Status201Created)]
    [RequiresPermission(Module, PermissionAction.Create)]
    public async Task<IActionResult> Raise(
        RaiseApprovalRequest request,
        CancellationToken cancellationToken)
    {
        ApprovalResult result = await approvals.RaiseAsync(request, cancellationToken);

        return result.Succeeded
            ? CreatedEnvelope(result.Approval!, "Submitted for approval.")
            : Failure<ApprovalDto>(
                StatusFor(result.Outcome),
                result.Reason ?? MessageFor(result.Outcome));
    }

    // The register: every approval in the tenant, filtered. Behind the module permission,
    // unlike the queue — the queue is somebody's own work, this is everybody's.
    //
    // Needed because neither existing read could find an approval nobody is waiting on.
    // The queue shows what is in front of you, ForSubject shows what is running against
    // one record, and a cancelled request with no next approver appeared in neither.
    [HttpGet]
    [ProducesResponseType<PagedResult<ApprovalDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View, MinimumScope = DataScopeKind.DirectReports)]
    public async Task<IActionResult> List(
        [FromQuery] ApprovalQuery query,
        CancellationToken cancellationToken) =>
        Ok(await approvals.ListAsync(query, cancellationToken));

    // What the signed-in account raised, whatever became of it.
    //
    // Authorize rather than the module permission, for the same reason as the queue: this
    // is the caller's own submissions, and gating it would hide from somebody the request
    // they themselves sent.
    [Authorize]
    [HttpGet("mine")]
    [ProducesResponseType<PagedResult<ApprovalDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Mine(
        [FromQuery] PagedQuery query,
        CancellationToken cancellationToken) =>
        Ok(await approvals.MineAsync(query, cancellationToken));

    [HttpGet("{id:guid}")]
    [ProducesResponseType<ApprovalDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> Get(Guid id, CancellationToken cancellationToken)
    {
        ApprovalDto? approval = await approvals.GetAsync(id, Caller(), cancellationToken);

        return approval is null
            ? Failure<ApprovalDto>(MoteeStatusCodes.NotFound, "Approval not found.")
            : Ok(approval);
    }

    // Everything running against one record, so a module can show "waiting on the
    // department head" without knowing the engine's tables.
    [HttpGet("for/{subjectType}/{subjectId:guid}")]
    [ProducesResponseType<IReadOnlyList<ApprovalDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> ForSubject(
        string subjectType,
        Guid subjectId,
        CancellationToken cancellationToken) =>
        Ok(await approvals.ForSubjectAsync(
            subjectType, subjectId, Caller(), cancellationToken));

    // No permission attribute on purpose. The right to decide comes from being the person
    // the step resolved to, which the service checks — a module permission would let
    // anyone holding it approve somebody else's step, and the chain's order would then
    // describe nothing.
    //
    // Authenticated all the same. Without this an anonymous caller reached the service,
    // and what turned them away was the tenant filter hiding every approval from a
    // request with no tenant. That is one query away from an unauthenticated approval.
    [Authorize]
    [HttpPost("{id:guid}/decide")]
    [ProducesResponseType<ApprovalDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Decide(
        Guid id,
        DecideApprovalRequest request,
        CancellationToken cancellationToken) =>
        Respond(await approvals.DecideAsync(
            id, request.Decision, request.Note, request.SignatureFileId, cancellationToken));

    // A note without a decision. No permission attribute, like decide: the right to
    // comment comes from being party to the chain, which the service checks. A module
    // permission would let anybody holding it talk on somebody else's request.
    [Authorize]
    [HttpPost("{id:guid}/comments")]
    [ProducesResponseType<ApprovalDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Comment(
        Guid id,
        ApprovalCommentRequest request,
        CancellationToken cancellationToken) =>
        Respond(await approvals.CommentAsync(id, request.Message, cancellationToken));

    [Authorize]
    [HttpPost("{id:guid}/resubmit")]
    [ProducesResponseType<ApprovalDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Resubmit(Guid id, CancellationToken cancellationToken) =>
        Respond(await approvals.ResubmitAsync(id, cancellationToken));

    // Ask a blocked approval to look again for its approver, once the reason it was stuck
    // has been dealt with elsewhere — a head appointed, somebody assigned to the level.
    //
    // Behind Edit rather than View: it is the only way to unstick a chain short of
    // cancelling it, and it changes who work is sitting with.
    [HttpPost("{id:guid}/reresolve")]
    [ProducesResponseType<ApprovalDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Reresolve(Guid id, CancellationToken cancellationToken) =>
        Respond(await approvals.ReresolveAsync(id, cancellationToken));

    [HttpPost("{id:guid}/cancel")]
    [ProducesResponseType<ApprovalDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Cancel(
        Guid id,
        [FromBody] CancelApprovalRequest? request,
        CancellationToken cancellationToken) =>
        Respond(await approvals.CancelAsync(id, request?.Reason, cancellationToken));

    // Taking back a request you raised yourself.
    //
    // Behind Authorize rather than the queue's Edit privilege, because the narrowing is
    // the service's: it refuses anything the caller did not submit. Without this an
    // employee could raise a request and never withdraw it, and the only way out was to
    // ask an approver to refuse something nobody wanted decided.
    [HttpPost("mine/{id:guid}/cancel")]
    [Authorize]
    [ProducesResponseType<ApprovalDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> WithdrawMine(
        Guid id,
        [FromBody] CancelApprovalRequest? request,
        CancellationToken cancellationToken) =>
        Respond(await approvals.WithdrawMineAsync(id, request?.Reason, cancellationToken));

    // The engine's own sentence when it has one, and the category otherwise. "No head is
    // recorded for this department" is what somebody can act on; "that approval chain has
    // no steps to run" sends them to look at the wrong thing.
    private IActionResult Respond(ApprovalResult result) =>
        result.Succeeded
            ? Ok(result.Approval!, "Approval updated.")
            : Failure<ApprovalDto>(
                StatusFor(result.Outcome),
                string.IsNullOrWhiteSpace(result.Reason)
                    ? MessageFor(result.Outcome)
                    : result.Reason);

    private static string StatusFor(ApprovalOutcome outcome) => outcome switch
    {
        ApprovalOutcome.NotFound or ApprovalOutcome.TemplateNotFound => MoteeStatusCodes.NotFound,
        ApprovalOutcome.NotTheApprover or ApprovalOutcome.OwnRequest =>
            MoteeStatusCodes.Forbidden,
        ApprovalOutcome.NotAllowed or ApprovalOutcome.Unstartable => MoteeStatusCodes.Conflict,

        // The five refusals about what came with the request. Every one of them was
        // falling through to the 500 below, so a chain that insists on a fit note told
        // the person who had it that the server had broken.
        ApprovalOutcome.AttachmentRequired
            or ApprovalOutcome.AttachmentNotAllowed
            or ApprovalOutcome.SignatureRequired
            or ApprovalOutcome.SubmitterSignatureRequired
            or ApprovalOutcome.SignatureNotAllowed => MoteeStatusCodes.InvalidRequest,

        _ => MoteeStatusCodes.InternalServerError,
    };

    private static string MessageFor(ApprovalOutcome outcome) => outcome switch
    {
        ApprovalOutcome.NotFound => "Approval not found.",
        ApprovalOutcome.TemplateNotFound =>
            "No approval chain is configured for this. Set a default template first.",

        // Says which of the two it is. "Not allowed" covers both deciding something
        // already decided and deciding out of turn, and the caller can act on neither
        // without being told which.
        ApprovalOutcome.NotTheApprover => "This step is waiting on somebody else.",
        ApprovalOutcome.OwnRequest =>
            "This request is about you, so somebody else has to decide it.",
        ApprovalOutcome.NotAllowed => "That is not possible for this approval in its current state.",
        ApprovalOutcome.Unstartable => "That approval chain has no steps to run.",
        ApprovalOutcome.AttachmentRequired =>
            "This request has to have something attached before it can be submitted.",
        ApprovalOutcome.AttachmentNotAllowed =>
            "This request does not take attachments, or one of the files sent is not one.",
        ApprovalOutcome.SignatureRequired =>
            "This step has to be signed before it can be approved.",
        ApprovalOutcome.SubmitterSignatureRequired =>
            "This request has to be signed before it can be submitted.",
        ApprovalOutcome.SignatureNotAllowed => "That file is not a signature.",
        _ => "Could not update the approval.",
    };
}

public sealed record DecideApprovalRequest
{
    // Approved, Rejected or Returned. Skipped is not a decision a person makes — the
    // engine writes it when nobody could be resolved.
    public required ApprovalStepStatus Decision { get; init; }

    public string? Note { get; init; }

    // Optional, and only on an approval. A file already uploaded through the files
    // module with purpose ApprovalSignature — referenced rather than posted as bytes,
    // for the same reason the chain's attachments are.
    public Guid? SignatureFileId { get; init; }
}

public sealed record CancelApprovalRequest
{
    public string? Reason { get; init; }
}

public sealed record ApprovalCommentRequest
{
    public required string Message { get; init; }
}
