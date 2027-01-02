using Asp.Versioning;
using Microsoft.AspNetCore.Mvc;
using Motee.Api.Authorization;
using Motee.Api.Contracts;
using Motee.Application.Common;
using Motee.Application.Offboarding;
using Motee.Domain.Authorization;
using Motee.Domain.Offboarding;

namespace Motee.Api.Controllers;

[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/offboarding")]
public class OffboardingController(IOffboardingService offboarding) : ApiControllerBase
{
    private const string Module = "talent.offboarding";

    [HttpGet]
    [ProducesResponseType<PagedResult<OffboardingListItemDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> List(
        [FromQuery] OffboardingQuery query,
        CancellationToken cancellationToken) =>
        Ok(await offboarding.ListAsync(query, cancellationToken));

    // The caller's own exit. No permission attribute: this is theirs, and requiring the
    // offboarding module would mean giving a departing analyst the register of everybody
    // else who is leaving. A narrower body than GET {id} — see MyOffboardingDto.
    //
    // 200 with a null body when they are not leaving: "are you on your way out" has an
    // answer, and it is usually no.
    [HttpGet("mine")]
    [RequiresEmployee]
    [ProducesResponseType<MyOffboardingDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Mine(CancellationToken cancellationToken) =>
        Ok(await offboarding.MineAsync(cancellationToken));

    [HttpGet("stats")]
    [ProducesResponseType<OffboardingStatsDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> Stats(CancellationToken cancellationToken) =>
        Ok(await offboarding.StatsAsync(cancellationToken));

    [HttpGet("{id:guid}")]
    [ProducesResponseType<OffboardingDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> Get(Guid id, CancellationToken cancellationToken)
    {
        OffboardingDto? record = await offboarding.GetAsync(id, cancellationToken);

        return record is null
            ? Failure<OffboardingDto>(MoteeStatusCodes.NotFound, "Offboarding record not found.")
            : Ok(record);
    }

    [HttpPost]
    [ProducesResponseType<OffboardingDto>(StatusCodes.Status201Created)]
    [RequiresPermission(Module, PermissionAction.Create)]
    public async Task<IActionResult> Initiate(
        InitiateOffboardingRequest request,
        CancellationToken cancellationToken) =>
        Respond(await offboarding.InitiateAsync(request, cancellationToken), created: true);

    [HttpPut("{id:guid}")]
    [ProducesResponseType<OffboardingDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Update(
        Guid id,
        UpdateOffboardingRequest request,
        CancellationToken cancellationToken) =>
        Respond(await offboarding.UpdateAsync(id, request, cancellationToken));


    // {verb}, not {action}. "action" is a reserved route value in ASP.NET - the
    // framework sets it to the method's own name, so the segment in the URL never
    // reached the parameter and every call here answered 404. The URL is unchanged:
    // only the name of the placeholder moved, so no client has to be touched.
    [HttpPost("{id:guid}/actions/{verb}")]
    [ProducesResponseType<OffboardingDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Apply(
        Guid id,
        OffboardingAction verb,
        [FromBody] OffboardingActionRequest? request,
        CancellationToken cancellationToken) =>
        Respond(await offboarding.ApplyAsync(id, verb, request?.Reason, cancellationToken));

    [HttpPost("{id:guid}/clearance/{itemId:guid}")]
    [ProducesResponseType<OffboardingDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> CompleteClearance(
        Guid id,
        Guid itemId,
        [FromBody] ClearanceNoteRequest? request,
        CancellationToken cancellationToken) =>
        Respond(await offboarding.CompleteClearanceAsync(id, itemId, request?.Notes, cancellationToken));

    // The one action here with an immediate effect outside the record: their sessions
    // end. Behind Administer rather than Edit, because ticking a checklist and cutting
    // somebody's access are not the same responsibility.
    [HttpPost("{id:guid}/revoke-access")]
    [ProducesResponseType<OffboardingDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Administer)]
    public async Task<IActionResult> RevokeAccess(Guid id, CancellationToken cancellationToken) =>
        Respond(await offboarding.RevokeAccessAsync(id, cancellationToken));

    [HttpPost("{id:guid}/exit-interview/schedule")]
    [ProducesResponseType<OffboardingDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> ScheduleExitInterview(
        Guid id,
        ScheduleInterviewRequest request,
        CancellationToken cancellationToken) =>
        Respond(await offboarding.ScheduleExitInterviewAsync(
            id, request.ScheduledAt, request.InterviewerEmployeeId, cancellationToken));

    [HttpPost("{id:guid}/exit-interview/complete")]
    [ProducesResponseType<OffboardingDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> CompleteExitInterview(
        Guid id,
        [FromBody] ExitInterviewNotesRequest? request,
        CancellationToken cancellationToken) =>
        Respond(await offboarding.CompleteExitInterviewAsync(
            id, request?.Notes, request?.WouldRecommend, cancellationToken));

    // PUT rather than POST: the answer is set and can be set back to undecided, and
    // sending it twice leaves the record where one send would.
    [HttpPut("{id:guid}/rehire")]
    [ProducesResponseType<OffboardingDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> DecideRehire(
        Guid id,
        RehireDecisionRequest request,
        CancellationToken cancellationToken) =>
        Respond(await offboarding.DecideRehireAsync(id, request, cancellationToken));

    [HttpPost("{id:guid}/exit-documents")]
    [ProducesResponseType<OffboardingDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> GenerateExitDocuments(
        Guid id,
        CancellationToken cancellationToken) =>
        Respond(await offboarding.GenerateExitDocumentsAsync(id, cancellationToken));

    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Delete)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        OffboardingOutcome outcome = await offboarding.DeleteAsync(id, cancellationToken);

        return outcome == OffboardingOutcome.Succeeded
            ? Ok<object?>(null, "Offboarding record removed.")
            : Failure<object?>(StatusFor(outcome), MessageFor(outcome));
    }

    // ── handover ────────────────────────────────────────────────────────────

    // The read materialises the handover and its five steps on first touch, so a GET
    // here writes. Deliberate: the screen needs step ids before it can tick anything,
    // and the alternative is either seeding every exit that will never have one or
    // inventing ids the next request would not recognise.
    [HttpGet("{id:guid}/handover")]
    [ProducesResponseType<HandoverDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> Handover(Guid id, CancellationToken cancellationToken)
    {
        HandoverDto? handover = await offboarding.HandoverAsync(id, cancellationToken);

        return handover is null
            ? Failure<HandoverDto>(
                MoteeStatusCodes.NotFound, MessageFor(OffboardingOutcome.NotFound))
            : Ok(handover);
    }

    [HttpPut("{id:guid}/handover")]
    [ProducesResponseType<HandoverDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> UpdateHandover(
        Guid id,
        [FromBody] HandoverRequest request,
        CancellationToken cancellationToken) =>
        Respond(
            await offboarding.UpdateHandoverAsync(id, request, cancellationToken),
            "Handover updated.");

    [HttpPut("{id:guid}/handover/steps/{stepId:guid}")]
    [ProducesResponseType<HandoverDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> SetHandoverStep(
        Guid id,
        Guid stepId,
        [FromBody] HandoverStepRequest request,
        CancellationToken cancellationToken) =>
        Respond(
            await offboarding.SetHandoverStepAsync(id, stepId, request.Completed, cancellationToken),
            "Handover updated.");

    private IActionResult Respond(HandoverResult result, string message) =>
        result.Succeeded
            ? Ok(result.Handover!, message)
            : Failure<HandoverDto>(StatusFor(result.Outcome), MessageFor(result.Outcome));

    private IActionResult Respond(OffboardingResult result, bool created = false)
    {
        if (!result.Succeeded)
        {
            // The approval engine's own sentence when it sent one: it names the
            // requirement that was not met, which the category cannot.
            return Failure<OffboardingDto>(
                StatusFor(result.Outcome),
                result.Reason ?? MessageFor(result.Outcome));
        }

        return created
            ? CreatedEnvelope(result.Record!, "Offboarding started.")
            : Ok(result.Record!, "Offboarding updated.");
    }

    private static string StatusFor(OffboardingOutcome outcome) => outcome switch
    {
        OffboardingOutcome.NotFound
            or OffboardingOutcome.EmployeeNotFound
            or OffboardingOutcome.ClearanceItemNotFound
            or OffboardingOutcome.HandoverStepNotFound
            or OffboardingOutcome.SuccessorNotFound => MoteeStatusCodes.NotFound,
        OffboardingOutcome.AlreadyOffboarding => MoteeStatusCodes.Conflict,
        OffboardingOutcome.NotAllowed
            or OffboardingOutcome.AwaitingApproval
            or OffboardingOutcome.HandoverIncomplete => MoteeStatusCodes.Conflict,
        OffboardingOutcome.ReasonRequired
            or OffboardingOutcome.SuccessorIsTheLeaver => MoteeStatusCodes.InvalidRequest,
        OffboardingOutcome.StaleVersion => MoteeStatusCodes.Conflict,
        OffboardingOutcome.SignatureRequired => MoteeStatusCodes.SignatureRequired,
        OffboardingOutcome.CouldNotStartApproval => MoteeStatusCodes.Conflict,
        _ => MoteeStatusCodes.InternalServerError,
    };

    private static string MessageFor(OffboardingOutcome outcome) => outcome switch
    {
        OffboardingOutcome.NotFound => "Offboarding record not found.",
        OffboardingOutcome.EmployeeNotFound => "Employee not found.",
        OffboardingOutcome.ClearanceItemNotFound => "Clearance item not found.",
        OffboardingOutcome.AlreadyOffboarding =>
            "This employee already has an offboarding in progress.",

        // Says what is wrong rather than only that it was refused: the caller asked for
        // something the record's current state does not permit, and the response carries
        // the actions that are permitted.
        OffboardingOutcome.NotAllowed =>
            "That is not possible for this record in its current state.",
        OffboardingOutcome.ReasonRequired =>
            "A reason is required when turning down an exit, and when recording that "
            + "somebody would not be re-employed.",

        // Names the chain rather than only refusing, because the caller has a button in
        // front of them that looks like it should work: the approval is on the record
        // and the screen can show whose desk it is on.
        OffboardingOutcome.AwaitingApproval =>
            "An approval chain is deciding this exit, so it cannot be approved or turned "
            + "down here. The decision is made in the approval.",
        OffboardingOutcome.StaleVersion => StaleRecord,

        // Says what is outstanding in kind, not which steps: the handover is on the same
        // screen and the response to a handover read carries the steps themselves.
        OffboardingOutcome.HandoverIncomplete =>
            "The handover is marked required and still has steps outstanding, so this exit "
            + "cannot be completed yet.",
        OffboardingOutcome.HandoverStepNotFound => "Handover step not found.",
        OffboardingOutcome.SuccessorNotFound => "That successor is not an employee here.",
        OffboardingOutcome.SuccessorIsTheLeaver =>
            "The leaver cannot be their own successor.",
        OffboardingOutcome.SignatureRequired =>
            "This exit has to be signed before it can be started.",
        OffboardingOutcome.CouldNotStartApproval =>
            "The exit approval workflow would not accept this record.",
        _ => "Could not update the offboarding record.",
    };
}

public sealed record HandoverStepRequest
{
    // Sent, not toggled: a toggle is a function of what the caller last saw, and two
    // clicks on a slow connection would land as one.
    public required bool Completed { get; init; }
}

public sealed record OffboardingActionRequest
{
    public string? Reason { get; init; }
}

public sealed record ClearanceNoteRequest
{
    public string? Notes { get; init; }
}

public sealed record ScheduleInterviewRequest
{
    public required DateTimeOffset ScheduledAt { get; init; }

    // Optional: a date can be fixed before anybody has been found to hold the
    // interview, and omitting it on a reschedule keeps whoever already has it.
    public Guid? InterviewerEmployeeId { get; init; }
}

public sealed record ExitInterviewNotesRequest
{
    public string? Notes { get; init; }

    // Whether they would recommend the company as a place to work. Optional, and left
    // out rather than sent false when the question was not asked: null and no are
    // different answers, and the leavers report counts the share who said yes.
    public bool? WouldRecommend { get; init; }
}
