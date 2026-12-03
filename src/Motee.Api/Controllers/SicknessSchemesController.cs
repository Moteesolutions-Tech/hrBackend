using Asp.Versioning;
using Microsoft.AspNetCore.Mvc;
using Motee.Api.Authorization;
using Motee.Api.Contracts;
using Motee.Application.Common;
using Motee.Application.Sickness;
using Motee.Domain.Authorization;

namespace Motee.Api.Controllers;

// Occupational sick pay schemes: the entitlement packages employees are enrolled on.
//
// Reading the register is gated above the self-service floor. A scheme says what a
// *group* gets, and the list of them says that leadership gets six months at full pay
// and everybody else gets four weeks. An employee reads their own through /mine, which
// takes the id from the token and never an argument.
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/sickness/schemes")]
public class SicknessSchemesController(
    ISicknessSchemeService schemes,
    ICurrentEmployee currentEmployee) : ApiControllerBase
{
    private const string Module = "time-payroll.sickness";

    [HttpGet]
    [ProducesResponseType<IReadOnlyList<SicknessSchemeDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View, MinimumScope = DataScopeKind.DirectReports)]
    public async Task<IActionResult> List(CancellationToken cancellationToken) =>
        Ok(await schemes.ListAsync(cancellationToken));

    // The employee's own sick pay entitlement. Unguarded because needing the sickness
    // module to see what your own absence is paid at would mean granting everybody the
    // screen that shows everyone else's.
    [HttpGet("mine")]
    [RequiresEmployee]
    [ProducesResponseType<EmployeeSicknessSchemeDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Mine(
        [FromQuery] DateOnly? on,
        CancellationToken cancellationToken)
    {
        // Non-null: the filter above turned the alternative away.
        Guid employeeId = (await currentEmployee.IdAsync(cancellationToken))!.Value;

        EmployeeSicknessSchemeDto? held = await schemes.ForEmployeeAsync(
            Viewer.Themselves(employeeId), employeeId, on, cancellationToken);

        return held is null
            ? Failure<EmployeeSicknessSchemeDto>(MoteeStatusCodes.NotFound, "Employee not found.")
            : Ok(held);
    }

    // Somebody else's entitlement, narrowed to the viewer's reach rather than gated, so
    // a manager can answer "how much sick pay has my report left" without the register.
    [HttpGet("employee/{employeeId:guid}")]
    [ProducesResponseType<EmployeeSicknessSchemeDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> ForEmployee(
        Guid employeeId,
        [FromQuery] DateOnly? on,
        CancellationToken cancellationToken)
    {
        EmployeeSicknessSchemeDto? held =
            await schemes.ForEmployeeAsync(Caller(), employeeId, on, cancellationToken);

        // Not found for somebody out of reach, the same answer as an employee who does
        // not exist: telling somebody an id is real but none of their business is itself
        // a fact about the directory.
        return held is null
            ? Failure<EmployeeSicknessSchemeDto>(MoteeStatusCodes.NotFound, "Employee not found.")
            : Ok(held);
    }

    [HttpGet("{id:guid}")]
    [ProducesResponseType<SicknessSchemeDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View, MinimumScope = DataScopeKind.DirectReports)]
    public async Task<IActionResult> Get(Guid id, CancellationToken cancellationToken)
    {
        SicknessSchemeDto? scheme = await schemes.GetAsync(id, cancellationToken);

        return scheme is null
            ? Failure<SicknessSchemeDto>(MoteeStatusCodes.NotFound, "Sick pay scheme not found.")
            : Ok(scheme);
    }

    [HttpPost]
    [ProducesResponseType<SicknessSchemeDto>(StatusCodes.Status201Created)]
    [RequiresPermission(Module, PermissionAction.Create)]
    public async Task<IActionResult> Create(
        SicknessSchemeRequest request,
        CancellationToken cancellationToken) =>
        Respond(
            await schemes.CreateAsync(request, cancellationToken),
            "Sick pay scheme created.",
            created: true);

    [HttpPut("{id:guid}")]
    [ProducesResponseType<SicknessSchemeDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Update(
        Guid id,
        SicknessSchemeRequest request,
        CancellationToken cancellationToken) =>
        Respond(
            await schemes.UpdateAsync(id, request, cancellationToken), "Sick pay scheme updated.");

    // Archiving rather than deleting, which is why this is a DELETE that does not
    // delete: last year's sick pay has to stay computable on the scheme somebody was
    // actually on. Refused outright while anybody is still enrolled.
    [HttpDelete("{id:guid}")]
    [ProducesResponseType<SicknessSchemeDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Delete)]
    public async Task<IActionResult> Archive(Guid id, CancellationToken cancellationToken) =>
        Respond(await schemes.ArchiveAsync(id, cancellationToken), "Sick pay scheme archived.");

    [HttpPost("{id:guid}/assign")]
    [ProducesResponseType<SicknessSchemeDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Assign(
        Guid id,
        AssignSicknessSchemeRequest request,
        CancellationToken cancellationToken) =>
        Respond(
            await schemes.AssignAsync(request with { SchemeId = id }, cancellationToken),
            "Employee enrolled on the sick pay scheme.");

    private IActionResult Respond(
        SicknessSchemeResult result,
        string message,
        bool created = false)
    {
        if (!result.Succeeded)
        {
            return Failure<SicknessSchemeDto>(
                StatusFor(result.Outcome), MessageFor(result.Outcome, result.Offending));
        }

        return created
            ? CreatedEnvelope(result.Scheme!, message)
            : Ok(result.Scheme!, message);
    }

    private static string StatusFor(SicknessSchemeOutcome outcome) => outcome switch
    {
        SicknessSchemeOutcome.NotFound or SicknessSchemeOutcome.EmployeeNotFound =>
            MoteeStatusCodes.NotFound,
        SicknessSchemeOutcome.DuplicateName
            or SicknessSchemeOutcome.StillEnrolled
            or SicknessSchemeOutcome.Archived
            or SicknessSchemeOutcome.NotEditable => MoteeStatusCodes.Conflict,
        _ => MoteeStatusCodes.InvalidRequest,
    };

    // Each one names the thing at fault. "Invalid" leaves somebody re-reading a form of
    // thirty fields to find the one that was refused.
    private static string MessageFor(SicknessSchemeOutcome outcome, string? offending) =>
        outcome switch
        {
            SicknessSchemeOutcome.NotFound => "Sick pay scheme not found.",
            SicknessSchemeOutcome.EmployeeNotFound => "That employee was not found.",
            SicknessSchemeOutcome.NameRequired => "A sick pay scheme needs a name.",
            SicknessSchemeOutcome.DuplicateName =>
                $"A sick pay scheme called \"{offending}\" already exists.",
            SicknessSchemeOutcome.InvalidStep =>
                $"The step \"{offending}\" needs a name, an amount of nought or more, and pay "
                + "between 0% and 100%.",
            SicknessSchemeOutcome.GrantsNothing =>
                "An active scheme has to pay something: add a step, or turn on statutory "
                + "sick pay. Save it as a draft to finish it later.",
            SicknessSchemeOutcome.InvalidRollingMonths =>
                "A rolling period has to be at least one month.",
            SicknessSchemeOutcome.InvalidFullTimeBasis =>
                "A full-time week needs days from 1 to 7 and hours from 1 to 168.",
            SicknessSchemeOutcome.ServiceBandsMismatch when offending == "serviceBands" =>
                "A length-of-service scheme needs at least one service band.",
            SicknessSchemeOutcome.ServiceBandsMismatch =>
                "Service bands only apply to a length-of-service scheme. Change the period, "
                + "or remove the bands.",
            SicknessSchemeOutcome.DuplicateServiceBand =>
                $"Two service bands both start at {offending} months, so which one applies "
                + "is ambiguous.",
            SicknessSchemeOutcome.InvalidSpellRule =>
                "Waiting, linking and self-certification days cannot be negative.",
            SicknessSchemeOutcome.StillEnrolled =>
                "People are still on this scheme. Move them to another one first.",
            SicknessSchemeOutcome.Archived => "This scheme has been archived.",
            SicknessSchemeOutcome.NotEditable => "A built-in scheme cannot be renamed.",
            _ => "Could not save the sick pay scheme.",
        };
}
