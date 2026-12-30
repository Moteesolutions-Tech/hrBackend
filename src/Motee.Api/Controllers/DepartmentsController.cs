using Asp.Versioning;
using FluentValidation;
using FluentValidation.Results;
using Microsoft.AspNetCore.Mvc;
using Motee.Api.Authorization;
using Motee.Api.Contracts;
using Motee.Application.Organisation;
using Motee.Domain.Authorization;
using Motee.Domain.Organisation;

namespace Motee.Api.Controllers;

[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/departments")]
public class DepartmentsController(
    IDepartmentService departments,
    IDepartmentBudgetService budgets,
    IValidator<DepartmentRequest> validator) : ApiControllerBase
{
    [HttpGet]
    [ProducesResponseType<IReadOnlyList<DepartmentDto>>(StatusCodes.Status200OK)]
    [RequiresPermission("organization.departments", PermissionAction.View)]
    public async Task<IActionResult> List(CancellationToken cancellationToken) =>
        Ok(await departments.ListAsync(cancellationToken));

    [HttpGet("{id:guid}")]
    [ProducesResponseType<DepartmentDto>(StatusCodes.Status200OK)]
    [RequiresPermission("organization.departments", PermissionAction.View)]
    public async Task<IActionResult> Get(Guid id, CancellationToken cancellationToken)
    {
        DepartmentDto? department = await departments.GetAsync(id, cancellationToken);

        return department is null
            ? Failure<DepartmentDto>(MoteeStatusCodes.NotFound, "Department not found.")
            : Ok(department);
    }

    [HttpPost]
    [ProducesResponseType<DepartmentDto>(StatusCodes.Status201Created)]
    [RequiresPermission("organization.departments", PermissionAction.Create)]
    public async Task<IActionResult> Create(
        DepartmentRequest request,
        CancellationToken cancellationToken)
    {
        ValidationResult validation = await validator.ValidateAsync(request, cancellationToken);

        if (!validation.IsValid)
        {
            return Failure<DepartmentDto>(
                MoteeStatusCodes.InvalidRequest,
                string.Join(" ", validation.Errors.Select(error => error.ErrorMessage)));
        }

        DepartmentResult result = await departments.CreateAsync(request, cancellationToken);

        return result.Succeeded
            ? CreatedEnvelope(result.Department!, "Department created.")
            : Failure<DepartmentDto>(StatusFor(result.Outcome), MessageFor(result.Outcome));
    }

    [HttpPut("{id:guid}")]
    [ProducesResponseType<DepartmentDto>(StatusCodes.Status200OK)]
    [RequiresPermission("organization.departments", PermissionAction.Edit)]
    public async Task<IActionResult> Update(
        Guid id,
        DepartmentRequest request,
        CancellationToken cancellationToken)
    {
        ValidationResult validation = await validator.ValidateAsync(request, cancellationToken);

        if (!validation.IsValid)
        {
            return Failure<DepartmentDto>(
                MoteeStatusCodes.InvalidRequest,
                string.Join(" ", validation.Errors.Select(error => error.ErrorMessage)));
        }

        DepartmentResult result = await departments.UpdateAsync(id, request, cancellationToken);

        return result.Succeeded
            ? Ok(result.Department!, "Department updated.")
            : Failure<DepartmentDto>(StatusFor(result.Outcome), MessageFor(result.Outcome));
    }

    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [RequiresPermission("organization.departments", PermissionAction.Delete)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        DepartmentOutcome outcome = await departments.DeleteAsync(id, cancellationToken);

        return outcome == DepartmentOutcome.Succeeded
            ? Ok<object?>(null, "Department deleted.")
            : Failure<object?>(StatusFor(outcome), MessageFor(outcome));
    }

    // ── the budget split ────────────────────────────────────────────────────
    //
    // The categories belong to the company; the amounts belong to a
    // department. Percentages are stored and amounts are worked out from that
    // department's own monthly budget on every read, so revising a budget
    // moves every figure with it.

    [HttpGet("budget-categories")]
    [ProducesResponseType<IReadOnlyList<BudgetCategoryDto>>(StatusCodes.Status200OK)]
    [RequiresPermission("organization.departments", PermissionAction.View)]
    public async Task<IActionResult> BudgetCategories(CancellationToken cancellationToken) =>
        Ok(await budgets.CategoriesAsync(cancellationToken));

    // The whole list at once. The total is a property of the set rather than of
    // any one row, so it could only be checked on a whole-list write anyway.
    [HttpPut("budget-categories")]
    [ProducesResponseType<IReadOnlyList<BudgetCategoryDto>>(StatusCodes.Status200OK)]
    [RequiresPermission("organization.departments", PermissionAction.Edit)]
    public async Task<IActionResult> SaveBudgetCategories(
        BudgetCategoriesRequest request,
        CancellationToken cancellationToken)
    {
        BudgetCategoriesResult result = await budgets.SaveCategoriesAsync(
            request, cancellationToken);

        return result.Succeeded
            ? Ok(result.Categories, "Budget categories saved.")
            : Failure<IReadOnlyList<BudgetCategoryDto>>(
                MoteeStatusCodes.InvalidRequest, MessageFor(result.Refusal));
    }

    [HttpGet("{id:guid}/budget-split")]
    [ProducesResponseType<DepartmentBudgetDto>(StatusCodes.Status200OK)]
    [RequiresPermission("organization.departments", PermissionAction.View)]
    public async Task<IActionResult> BudgetSplit(Guid id, CancellationToken cancellationToken)
    {
        DepartmentBudgetDto? split = await budgets.SplitAsync(id, cancellationToken);

        return split is null
            ? Failure<DepartmentBudgetDto>(MoteeStatusCodes.NotFound, "Department not found.")
            : Ok(split);
    }

    [HttpGet("budget-usage")]
    [ProducesResponseType<IReadOnlyList<BudgetUsageRow>>(StatusCodes.Status200OK)]
    [RequiresPermission("organization.departments", PermissionAction.View)]
    public async Task<IActionResult> BudgetUsage(CancellationToken cancellationToken) =>
        Ok(await budgets.UsageAsync(cancellationToken));

    // The detail screen's own row. Served from the same pass rather than a narrower
    // query, because the expensive part is the salary walk and it is the same walk.
    [HttpGet("{id:guid}/budget-usage")]
    [ProducesResponseType<BudgetUsageRow>(StatusCodes.Status200OK)]
    [RequiresPermission("organization.departments", PermissionAction.View)]
    public async Task<IActionResult> BudgetUsageFor(Guid id, CancellationToken cancellationToken)
    {
        BudgetUsageRow? row = (await budgets.UsageAsync(cancellationToken))
            .FirstOrDefault(candidate => candidate.DepartmentId == id);

        return row is null
            ? Failure<BudgetUsageRow>(MoteeStatusCodes.NotFound, "Department not found.")
            : Ok(row);
    }

    private static string MessageFor(BudgetCategoryRefusal refusal) => refusal switch
    {
        BudgetCategoryRefusal.NameRequired => "Every category needs a name.",
        BudgetCategoryRefusal.DuplicateName => "Two categories cannot share a name.",
        BudgetCategoryRefusal.PercentageOutOfRange =>
            "A share is a percentage between 0 and 100.",
        BudgetCategoryRefusal.OverAllocated =>
            "The categories add up to more than 100% of the budget.",
        BudgetCategoryRefusal.TooMany =>
            $"A budget split holds at most {Domain.Organisation.BudgetCategories.Most} categories.",
        _ => "Could not save the budget categories.",
    };

    private static string StatusFor(DepartmentOutcome outcome) => outcome switch
    {
        DepartmentOutcome.NotFound => MoteeStatusCodes.NotFound,
        DepartmentOutcome.DuplicateName or DepartmentOutcome.DuplicateCode => MoteeStatusCodes.Conflict,
        DepartmentOutcome.HasEmployees => MoteeStatusCodes.Conflict,
        DepartmentOutcome.StaleVersion => MoteeStatusCodes.Conflict,
        _ => MoteeStatusCodes.InternalServerError,
    };

    private static string MessageFor(DepartmentOutcome outcome) => outcome switch
    {
        DepartmentOutcome.NotFound => "Department not found.",
        DepartmentOutcome.DuplicateName => "A department with that name already exists.",
        DepartmentOutcome.DuplicateCode => "A department with that code already exists.",
        DepartmentOutcome.HasEmployees =>
            "This department still has employees. Move them first, or set it to inactive.",
        DepartmentOutcome.StaleVersion => StaleRecord,
        _ => "Could not save the department.",
    };
}
