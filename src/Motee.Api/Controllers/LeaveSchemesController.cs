using Asp.Versioning;
using Microsoft.AspNetCore.Mvc;
using Motee.Api.Authorization;
using Motee.Api.Contracts;
using Motee.Application.Common;
using Motee.Application.Leave;
using Motee.Domain.Authorization;

namespace Motee.Api.Controllers;

// Leave schemes: the entitlement packages employees are enrolled on.
//
// Reading the register is gated above the self-service floor, unlike the leave types
// and the public holidays beside it. Those are the company's own rules and an employee
// has to read them to book leave at all; a scheme is what a *group* gets, and the list
// of them says that leadership has thirty days and everybody else twenty-eight. An
// employee reads their own through /mine, which takes the id from the token.
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/leave/schemes")]
public class LeaveSchemesController(
    ILeaveSchemeService schemes,
    ICurrentEmployee currentEmployee) : ApiControllerBase
{
    private const string Module = "time-payroll.leave";

    [HttpGet]
    [ProducesResponseType<IReadOnlyList<LeaveSchemeDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View, MinimumScope = DataScopeKind.DirectReports)]
    public async Task<IActionResult> List(CancellationToken cancellationToken) =>
        Ok(await schemes.ListAsync(cancellationToken));

    // The employee's own scheme. Unguarded for the same reason as their own balance:
    // needing the leave module to see the terms you are on would mean granting
    // everybody the screen that shows everyone else's.
    [HttpGet("mine")]
    [RequiresEmployee]
    [ProducesResponseType<EmployeeLeaveSchemeDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Mine(
        [FromQuery] DateOnly? on,
        CancellationToken cancellationToken)
    {
        // Non-null: the filter above turned the alternative away.
        Guid employeeId = (await currentEmployee.IdAsync(cancellationToken))!.Value;

        EmployeeLeaveSchemeDto? held = await schemes.ForEmployeeAsync(
            Viewer.Themselves(employeeId), employeeId, on, cancellationToken);

        return held is null
            ? Failure<EmployeeLeaveSchemeDto>(MoteeStatusCodes.NotFound, "Employee not found.")
            : Ok(held);
    }

    // Somebody else's scheme, narrowed to the viewer's reach rather than gated, so a
    // manager can answer "how much leave does my report get" without the whole
    // register.
    [HttpGet("employee/{employeeId:guid}")]
    [ProducesResponseType<EmployeeLeaveSchemeDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> ForEmployee(
        Guid employeeId,
        [FromQuery] DateOnly? on,
        CancellationToken cancellationToken)
    {
        EmployeeLeaveSchemeDto? held =
            await schemes.ForEmployeeAsync(Caller(), employeeId, on, cancellationToken);

        // Not found for somebody out of reach, the same answer as an employee who does
        // not exist: telling somebody an id is real but none of their business is
        // itself a fact about the directory.
        return held is null
            ? Failure<EmployeeLeaveSchemeDto>(MoteeStatusCodes.NotFound, "Employee not found.")
            : Ok(held);
    }

    [HttpGet("{id:guid}")]
    [ProducesResponseType<LeaveSchemeDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View, MinimumScope = DataScopeKind.DirectReports)]
    public async Task<IActionResult> Get(Guid id, CancellationToken cancellationToken)
    {
        LeaveSchemeDto? scheme = await schemes.GetAsync(id, cancellationToken);

        return scheme is null
            ? Failure<LeaveSchemeDto>(MoteeStatusCodes.NotFound, "Leave scheme not found.")
            : Ok(scheme);
    }

    [HttpPost]
    [ProducesResponseType<LeaveSchemeDto>(StatusCodes.Status201Created)]
    [RequiresPermission(Module, PermissionAction.Create)]
    public async Task<IActionResult> Create(
        LeaveSchemeRequest request,
        CancellationToken cancellationToken) =>
        Respond(
            await schemes.CreateAsync(request, cancellationToken),
            "Leave scheme created.",
            created: true);

    [HttpPut("{id:guid}")]
    [ProducesResponseType<LeaveSchemeDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Update(
        Guid id,
        LeaveSchemeRequest request,
        CancellationToken cancellationToken) =>
        Respond(
            await schemes.UpdateAsync(id, request, cancellationToken), "Leave scheme updated.");

    // Archiving rather than deleting, which is why this is a DELETE that does not
    // delete: an employee's balance for a past year has to stay computable on the
    // scheme they were actually on. Refused outright while anybody is still enrolled.
    [HttpDelete("{id:guid}")]
    [ProducesResponseType<LeaveSchemeDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Delete)]
    public async Task<IActionResult> Archive(Guid id, CancellationToken cancellationToken) =>
        Respond(await schemes.ArchiveAsync(id, cancellationToken), "Leave scheme archived.");

    // Putting somebody on a scheme from a date. Edit on the leave module rather than on
    // employees: this changes what they are entitled to, not who they are.
    [HttpPost("{id:guid}/assign")]
    [ProducesResponseType<LeaveSchemeDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Assign(
        Guid id,
        AssignLeaveSchemeRequest request,
        CancellationToken cancellationToken) =>
        Respond(
            await schemes.AssignAsync(request with { SchemeId = id }, cancellationToken),
            "Employee enrolled on the leave scheme.");

    private IActionResult Respond(LeaveSchemeResult result, string message, bool created = false)
    {
        if (!result.Succeeded)
        {
            return Failure<LeaveSchemeDto>(
                StatusFor(result.Outcome), MessageFor(result.Outcome, result.Offending));
        }

        return created
            ? CreatedEnvelope(result.Scheme!, message)
            : Ok(result.Scheme!, message);
    }

    private static string StatusFor(LeaveSchemeOutcome outcome) => outcome switch
    {
        LeaveSchemeOutcome.NotFound or LeaveSchemeOutcome.EmployeeNotFound =>
            MoteeStatusCodes.NotFound,
        LeaveSchemeOutcome.DuplicateName or LeaveSchemeOutcome.StillEnrolled =>
            MoteeStatusCodes.Conflict,
        LeaveSchemeOutcome.Archived or LeaveSchemeOutcome.NotEditable =>
            MoteeStatusCodes.Conflict,
        LeaveSchemeOutcome.StaleVersion => MoteeStatusCodes.Conflict,
        _ => MoteeStatusCodes.InvalidRequest,
    };

    // Each one names the thing at fault. "Invalid" leaves somebody re-reading a form of
    // thirty fields to find the one that was refused.
    private static string MessageFor(LeaveSchemeOutcome outcome, string? offending) =>
        outcome switch
        {
            LeaveSchemeOutcome.NotFound => "Leave scheme not found.",
            LeaveSchemeOutcome.EmployeeNotFound => "That employee was not found.",
            LeaveSchemeOutcome.NameRequired => "A leave scheme needs a name.",
            LeaveSchemeOutcome.DuplicateName =>
                $"A leave scheme called \"{offending}\" already exists.",
            LeaveSchemeOutcome.InvalidLeaveYearStart =>
                "The leave year has to start in a month from 1 to 12.",
            LeaveSchemeOutcome.LeaveYearMismatch =>
                $"This company's leave year starts in month {offending}, and a scheme has "
                + "to use the same one. Change it in company settings to move both.",
            LeaveSchemeOutcome.UnknownLeaveType =>
                "One of the entitlements names a kind of leave this company does not have.",
            LeaveSchemeOutcome.DuplicateLeaveType =>
                "The same kind of leave appears twice, so the allowance is ambiguous.",
            LeaveSchemeOutcome.InvalidAmount =>
                "An allowance cannot be negative, and the carry-over cap cannot exceed it.",
            LeaveSchemeOutcome.InvalidFullTimeBasis =>
                "A full-time week needs days from 1 to 7 and hours from 1 to 168.",
            LeaveSchemeOutcome.NoEntitlements =>
                "An active scheme has to grant at least one kind of leave. Save it as a "
                + "draft to finish it later.",
            LeaveSchemeOutcome.StillEnrolled =>
                "People are still on this scheme. Move them to another one first.",
            LeaveSchemeOutcome.Archived => "This scheme has been archived.",
            LeaveSchemeOutcome.NotEditable => "A built-in scheme cannot be renamed.",
            LeaveSchemeOutcome.StaleVersion => StaleRecord,
            _ => "Could not save the leave scheme.",
        };
}
