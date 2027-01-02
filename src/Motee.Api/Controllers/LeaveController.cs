using Asp.Versioning;
using Microsoft.AspNetCore.Mvc;
using Motee.Api.Authorization;
using Motee.Api.Contracts;
using Motee.Application.Common;
using Motee.Application.Leave;
using Motee.Domain.Authorization;

namespace Motee.Api.Controllers;

[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/leave/requests")]
public class LeaveController(
    ILeaveRequestService requests,
    ICurrentEmployee currentEmployee) : ApiControllerBase
{
    private const string Module = "time-payroll.leave";

    // Everybody's leave, reasons included. Self scope is not enough: the floor grants
    // this module to every employee so that /mine below works, and a leave reason is
    // often medical.
    [HttpGet]
    [ProducesResponseType<PagedResult<LeaveRequestDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View, MinimumScope = DataScopeKind.DirectReports)]
    public async Task<IActionResult> List(
        [FromQuery] LeaveRequestQuery query,
        CancellationToken cancellationToken) =>
        Ok(await requests.ListAsync(query, Caller(), cancellationToken));

    // The employee's own requests. No permission attribute: these are theirs, and
    // requiring the leave module would mean granting every member of staff the screen
    // that lists everybody else's absence.
    [HttpGet("mine")]
    [RequiresEmployee]
    [ProducesResponseType<PagedResult<LeaveRequestDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Mine(
        [FromQuery] LeaveRequestQuery query,
        CancellationToken cancellationToken)
    {
        // Non-null: the filter above turned the alternative away.
        Guid employeeId = (await currentEmployee.IdAsync(cancellationToken))!.Value;

        return Ok(await requests.ListAsync(
            query with { EmployeeId = employeeId },

            // Said twice on purpose: the filter above pins it to them, and this means
            // the narrowing does not depend on that filter still being there.
            Viewer.Themselves(employeeId),
            cancellationToken));
    }

    [HttpGet("{id:guid}")]
    [ProducesResponseType<LeaveRequestDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> Get(Guid id, CancellationToken cancellationToken)
    {
        LeaveRequestDto? request = await requests.GetAsync(id, Caller(), cancellationToken);

        return request is null
            ? Failure<LeaveRequestDto>(MoteeStatusCodes.NotFound, "Leave request not found.")
            : Ok(request);
    }

    // What a request would cost, before anybody commits to it. Behind View rather than
    // Create so the form can price dates as they are picked without the caller needing
    // permission to book.
    [HttpPost("quote")]
    [ProducesResponseType<LeaveQuoteDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> Quote(
        LeaveQuoteRequest request,
        CancellationToken cancellationToken) =>
        Ok<object>(await requests.QuoteAsync(request, Caller(), cancellationToken));

    [HttpPost]
    [ProducesResponseType<LeaveRequestDto>(StatusCodes.Status201Created)]
    [RequiresPermission(Module, PermissionAction.Create)]
    public async Task<IActionResult> Submit(
        LeaveRequestSubmission request,
        CancellationToken cancellationToken) =>
        Respond(await requests.SubmitAsync(request, cancellationToken), created: true);

    // The employee's own request, corrected or withdrawn.
    //
    // No permission attribute, like GET mine: SelfServicePolicy grants leave View and
    // Create to every employee and not Edit, so the two routes below this reach only
    // people holding a leave access level — which is not the same set as the people who
    // book leave. The service checks the request is theirs instead of the policy being
    // widened, which would hand every employee everybody else's absence.
    [HttpPut("mine/{id:guid}")]
    [RequiresEmployee]
    [ProducesResponseType<LeaveRequestDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> AmendMine(
        Guid id,
        LeaveRequestAmendment request,
        CancellationToken cancellationToken) =>
        Respond(await requests.AmendMineAsync(id, request, cancellationToken));

    [HttpPost("mine/{id:guid}/cancel")]
    [RequiresEmployee]
    [ProducesResponseType<LeaveRequestDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> CancelMine(
        Guid id,
        [FromBody] CancelLeaveRequest? request,
        CancellationToken cancellationToken) =>
        Respond(await requests.CancelMineAsync(id, request?.Reason, cancellationToken));

    // Changing a request nobody has decided yet. Refused once anybody in the chain has
    // ruled on it — see ILeaveRequestService.AmendAsync.
    [HttpPut("{id:guid}")]
    [ProducesResponseType<LeaveRequestDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Amend(
        Guid id,
        LeaveRequestAmendment request,
        CancellationToken cancellationToken) =>
        Respond(await requests.AmendAsync(id, request, cancellationToken));

    // Behind Edit rather than Delete: withdrawing leave is not deleting the record of it,
    // and the request stays visible as cancelled.
    [HttpPost("{id:guid}/cancel")]
    [ProducesResponseType<LeaveRequestDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Cancel(
        Guid id,
        [FromBody] CancelLeaveRequest? request,
        CancellationToken cancellationToken) =>
        Respond(await requests.CancelAsync(id, request?.Reason, cancellationToken));

    private IActionResult Respond(LeaveRequestResult result, bool created = false)
    {
        if (!result.Succeeded)
        {
            return Failure<LeaveRequestDto>(
                StatusFor(result.Outcome), result.Reason ?? MessageFor(result.Outcome));
        }

        return created
            ? CreatedEnvelope(result.Request!, "Leave request submitted.")
            : Ok(result.Request!, "Leave request updated.");
    }

    private static string StatusFor(LeaveRequestOutcome outcome) => outcome switch
    {
        LeaveRequestOutcome.NotFound => MoteeStatusCodes.NotFound,
        LeaveRequestOutcome.NoEmployeeRecord => MoteeStatusCodes.Forbidden,
        LeaveRequestOutcome.SignatureRequired => MoteeStatusCodes.SignatureRequired,

        // Everything else is the caller asking for something the rules do not allow, not
        // a server problem — so they are all 4xx and the message carries the detail.
        LeaveRequestOutcome.Overlaps
            or LeaveRequestOutcome.NotCancellable
            or LeaveRequestOutcome.AlreadyStarted
            or LeaveRequestOutcome.NotAmendable
            or LeaveRequestOutcome.AlreadyDecided =>
            MoteeStatusCodes.Conflict,
        _ => MoteeStatusCodes.InvalidRequest,
    };

    private static string MessageFor(LeaveRequestOutcome outcome) => outcome switch
    {
        LeaveRequestOutcome.NotFound => "Leave request not found.",
        LeaveRequestOutcome.NoEmployeeRecord =>
            "This account has no employee record, so it has no leave of its own.",
        LeaveRequestOutcome.UnknownLeaveType => "That kind of leave is not available.",
        LeaveRequestOutcome.NoPolicy => "No policy is configured for that kind of leave.",
        LeaveRequestOutcome.SignatureRequired =>
            "This leave request has to be signed before it can be submitted.",
        LeaveRequestOutcome.InvalidDates => "Those dates are not a valid range.",
        LeaveRequestOutcome.NoWorkingDays =>
            "You are not down to work on any day in that range.",
        LeaveRequestOutcome.InsufficientNotice => "That is shorter notice than the policy allows.",
        LeaveRequestOutcome.TooLong => "That is longer than the policy allows in one go.",
        LeaveRequestOutcome.InsufficientBalance => "There are not enough days left.",
        LeaveRequestOutcome.Overlaps => "There is already leave booked over those dates.",
        LeaveRequestOutcome.NotCancellable => "That request can no longer be cancelled.",
        LeaveRequestOutcome.AlreadyStarted =>
            "This leave has already started, so you cannot cancel it yourself. "
            + "Ask HR if it needs to be changed.",
        LeaveRequestOutcome.NotAmendable =>
            "That request can no longer be changed. Cancel it and book again.",
        LeaveRequestOutcome.AlreadyDecided =>
            "Somebody has already responded to this request, so it cannot be changed. "
            + "Cancel it and book again.",
        _ => "Could not save the leave request.",
    };
}

public sealed record CancelLeaveRequest
{
    public string? Reason { get; init; }
}
