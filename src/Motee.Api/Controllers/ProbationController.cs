using Asp.Versioning;
using Microsoft.AspNetCore.Mvc;
using Motee.Api.Authorization;
using Motee.Api.Contracts;
using Motee.Application.Employees;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;

namespace Motee.Api.Controllers;

// One person's probation, under their record rather than on a register of its own: it is
// read from their profile and nowhere else.
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/employees/{employeeId:guid}/probation")]
public class ProbationController(IProbationService probation) : ApiControllerBase
{
    private const string Module = "organization.employees";

    // More than your own record, deliberately. organization.employees is a floor module
    // every signed-in employee holds at Self scope, and the service narrows by the
    // viewer — so without this gate somebody could read their own extensions, which
    // carry HR's written reason for each one and the name of whoever decided it. Being
    // told your probation was extended is a conversation somebody has with you; it is
    // not a field to serve back through self-service.
    //
    // If the employee's own end date is wanted on their profile later, that belongs on
    // MyProfileController with the reasons left out, not here.
    [HttpGet]
    [ProducesResponseType<ProbationDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View, MinimumScope = DataScopeKind.DirectReports)]
    public async Task<IActionResult> Get(Guid employeeId, CancellationToken cancellationToken)
    {
        ProbationDto? found = await probation.GetAsync(Caller(), employeeId, cancellationToken);

        return found is null
            ? Failure<ProbationDto>(MoteeStatusCodes.NotFound, "Employee not found.")
            : Ok(found);
    }

    // Edit rather than Administer, and the same module as the record it sits on: HR
    // extend probation as part of managing somebody, and a separate permission would be
    // one nobody has been granted.
    [HttpPost("extend")]
    [ProducesResponseType<ProbationDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Extend(
        Guid employeeId,
        ExtendProbationRequest request,
        CancellationToken cancellationToken)
    {
        ProbationResult result = await probation.ExtendAsync(
            Caller(), employeeId, request, cancellationToken);

        return result.Succeeded
            ? Ok(result.Probation!, "Probation extended.")
            : Failure<ProbationDto>(StatusFor(result.Refusal), MessageFor(result.Refusal));
    }

    private static string StatusFor(ProbationRefusal refusal) => refusal switch
    {
        ProbationRefusal.EmployeeNotFound => MoteeStatusCodes.NotFound,

        // The record's state, not the request's: nothing the caller could resend would
        // make it work until somebody changes the employee.
        ProbationRefusal.NotOnProbation
            or ProbationRefusal.NoStartDate => MoteeStatusCodes.Conflict,
        ProbationRefusal.ReasonRequired
            or ProbationRefusal.NotAnExtension
            or ProbationRefusal.TooLong => MoteeStatusCodes.InvalidRequest,
        _ => MoteeStatusCodes.InternalServerError,
    };

    private static string MessageFor(ProbationRefusal refusal) => refusal switch
    {
        ProbationRefusal.EmployeeNotFound => "Employee not found.",
        ProbationRefusal.NotOnProbation =>
            "This employee is not on probation, so there is nothing to extend.",

        // Says what to fix and where: the start date is on the same record and the
        // caller can set it without leaving the screen.
        ProbationRefusal.NoStartDate =>
            "This employee has no start date, so a probation has nothing to run from. "
            + "Set their start date first.",
        ProbationRefusal.ReasonRequired => "An extension needs a reason.",
        ProbationRefusal.NotAnExtension =>
            "The new date has to be after the current probation end date. Confirming "
            + "somebody early is a status change, not an extension.",
        ProbationRefusal.TooLong =>
            $"Probation cannot run more than {Probation.LongestMonths} months from "
            + "somebody's start date.",
        _ => "Could not extend the probation.",
    };
}
