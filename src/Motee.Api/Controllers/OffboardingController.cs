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


    [HttpPost("{id:guid}/actions/{action}")]
    [ProducesResponseType<OffboardingDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Apply(
        Guid id,
        OffboardingAction action,
        [FromBody] OffboardingActionRequest? request,
        CancellationToken cancellationToken) =>
        Respond(await offboarding.ApplyAsync(id, action, request?.Reason, cancellationToken));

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

    private IActionResult Respond(OffboardingResult result, bool created = false)
    {
        if (!result.Succeeded)
        {
            return Failure<OffboardingDto>(StatusFor(result.Outcome), MessageFor(result.Outcome));
        }

        return created
            ? CreatedEnvelope(result.Record!, "Offboarding started.")
            : Ok(result.Record!, "Offboarding updated.");
    }

    private static string StatusFor(OffboardingOutcome outcome) => outcome switch
    {
        OffboardingOutcome.NotFound
            or OffboardingOutcome.EmployeeNotFound
            or OffboardingOutcome.ClearanceItemNotFound => MoteeStatusCodes.NotFound,
        OffboardingOutcome.AlreadyOffboarding => MoteeStatusCodes.Conflict,
        OffboardingOutcome.NotAllowed
            or OffboardingOutcome.AwaitingApproval => MoteeStatusCodes.Conflict,
        OffboardingOutcome.ReasonRequired => MoteeStatusCodes.InvalidRequest,
        OffboardingOutcome.StaleVersion => MoteeStatusCodes.Conflict,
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
        OffboardingOutcome.ReasonRequired => "A reason is required when turning down an exit.",

        // Names the chain rather than only refusing, because the caller has a button in
        // front of them that looks like it should work: the approval is on the record
        // and the screen can show whose desk it is on.
        OffboardingOutcome.AwaitingApproval =>
            "An approval chain is deciding this exit, so it cannot be approved or turned "
            + "down here. The decision is made in the approval.",
        OffboardingOutcome.StaleVersion => StaleRecord,
        _ => "Could not update the offboarding record.",
    };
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
