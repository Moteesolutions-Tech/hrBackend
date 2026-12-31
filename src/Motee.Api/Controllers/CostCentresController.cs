using Asp.Versioning;
using FluentValidation;
using FluentValidation.Results;
using Microsoft.AspNetCore.Mvc;
using Motee.Api.Authorization;
using Motee.Api.Contracts;
using Motee.Application.Organisation;
using Motee.Domain.Authorization;

namespace Motee.Api.Controllers;

[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/cost-centres")]
public class CostCentresController(
    ICostCentreService costCentres,
    IValidator<CostCentreRequest> validator) : ApiControllerBase
{
    // organization.departments rather than a module of its own: a cost centre is
    // maintained beside the department list by the same people, and the templates
    // already grant this to HR and Finance.
    private const string Module = "organization.departments";

    [HttpGet]
    [ProducesResponseType<IReadOnlyList<CostCentreDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> List(CancellationToken cancellationToken) =>
        Ok(await costCentres.ListAsync(cancellationToken));

    [HttpGet("{id:guid}")]
    [ProducesResponseType<CostCentreDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> Get(Guid id, CancellationToken cancellationToken)
    {
        CostCentreDto? centre = await costCentres.GetAsync(id, cancellationToken);

        return centre is null
            ? Failure<CostCentreDto>(MoteeStatusCodes.NotFound, "Cost centre not found.")
            : Ok(centre);
    }

    [HttpPost]
    [ProducesResponseType<CostCentreDto>(StatusCodes.Status201Created)]
    [RequiresPermission(Module, PermissionAction.Create)]
    public async Task<IActionResult> Create(
        CostCentreRequest request,
        CancellationToken cancellationToken)
    {
        ValidationResult validation = await validator.ValidateAsync(request, cancellationToken);

        if (!validation.IsValid)
        {
            return Failure<CostCentreDto>(
                MoteeStatusCodes.InvalidRequest,
                string.Join(" ", validation.Errors.Select(error => error.ErrorMessage)));
        }

        CostCentreResult result = await costCentres.CreateAsync(request, cancellationToken);

        return result.Succeeded
            ? CreatedEnvelope(result.CostCentre!, "Cost centre created.")
            : Failure<CostCentreDto>(StatusFor(result.Outcome), MessageFor(result.Outcome));
    }

    [HttpPut("{id:guid}")]
    [ProducesResponseType<CostCentreDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Update(
        Guid id,
        CostCentreRequest request,
        CancellationToken cancellationToken)
    {
        ValidationResult validation = await validator.ValidateAsync(request, cancellationToken);

        if (!validation.IsValid)
        {
            return Failure<CostCentreDto>(
                MoteeStatusCodes.InvalidRequest,
                string.Join(" ", validation.Errors.Select(error => error.ErrorMessage)));
        }

        CostCentreResult result = await costCentres.UpdateAsync(id, request, cancellationToken);

        return result.Succeeded
            ? Ok(result.CostCentre!, "Cost centre updated.")
            : Failure<CostCentreDto>(StatusFor(result.Outcome), MessageFor(result.Outcome));
    }

    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Delete)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        CostCentreOutcome outcome = await costCentres.DeleteAsync(id, cancellationToken);

        return outcome == CostCentreOutcome.Succeeded
            ? Ok<object?>(null, "Cost centre deleted.")
            : Failure<object?>(StatusFor(outcome), MessageFor(outcome));
    }

    private static string StatusFor(CostCentreOutcome outcome) => outcome switch
    {
        CostCentreOutcome.NotFound => MoteeStatusCodes.NotFound,
        CostCentreOutcome.DuplicateCode or CostCentreOutcome.InUse => MoteeStatusCodes.Conflict,
        CostCentreOutcome.DepartmentNotFound => MoteeStatusCodes.InvalidRequest,
        _ => MoteeStatusCodes.InternalServerError,
    };

    private static string MessageFor(CostCentreOutcome outcome) => outcome switch
    {
        CostCentreOutcome.NotFound => "Cost centre not found.",
        CostCentreOutcome.DuplicateCode => "A cost centre with that code already exists.",
        CostCentreOutcome.DepartmentNotFound => "That department does not exist.",

        // Says what to do instead: deactivating keeps every booked record resolving
        // while taking the centre out of the picker.
        CostCentreOutcome.InUse =>
            "Spend is already booked against this cost centre. Set it to inactive instead.",
        _ => "Could not save the cost centre.",
    };
}
