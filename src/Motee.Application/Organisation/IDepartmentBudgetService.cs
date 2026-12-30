using Motee.Domain.Organisation;

namespace Motee.Application.Organisation;

// The company's budget categories, and what they come to for one department.
public interface IDepartmentBudgetService
{
    Task<IReadOnlyList<BudgetCategoryDto>> CategoriesAsync(
        CancellationToken cancellationToken = default);

    // Replaced whole. A category left out of the new list is one no longer in
    // the split, and a patch would make removing one impossible to express —
    // the same rule as an employee's skills, and for the same reason. The total
    // is a property of the set rather than of any row, so it could only be
    // checked on a whole-list write anyway.
    Task<BudgetCategoriesResult> SaveCategoriesAsync(
        BudgetCategoriesRequest request,
        CancellationToken cancellationToken = default);

    // Null when there is no such department here. The amounts are worked out
    // from that department's own BudgetMonthly on every read.
    Task<DepartmentBudgetDto?> SplitAsync(
        Guid departmentId,
        CancellationToken cancellationToken = default);

    // What has actually gone out against each department's budget this year: salaries
    // for the months elapsed, plus the expense claims that have been paid.
    //
    // Every department, rather than one per call. The register shows the whole company
    // and the figure is a month-by-month walk over the salary history — doing that once
    // for all of them costs one pass, and once per row costs a pass per row.
    Task<IReadOnlyList<BudgetUsageRow>> UsageAsync(
        CancellationToken cancellationToken = default);
}

public sealed record BudgetCategoriesRequest
{
    public IReadOnlyList<BudgetCategoryRequest> Categories { get; init; } = [];
}

public sealed record BudgetCategoryRequest
{
    public required string Name { get; init; }

    public required decimal Percentage { get; init; }
}

public sealed record BudgetCategoryDto
{
    public required Guid Id { get; init; }

    public required string Name { get; init; }

    public required decimal Percentage { get; init; }
}

public sealed record BudgetCategoriesResult
{
    public BudgetCategoryRefusal Refusal { get; init; } = BudgetCategoryRefusal.None;

    public IReadOnlyList<BudgetCategoryDto> Categories { get; init; } = [];

    public bool Succeeded => Refusal == BudgetCategoryRefusal.None;

    public static BudgetCategoriesResult Refused(BudgetCategoryRefusal refusal) =>
        new() { Refusal = refusal };

    public static BudgetCategoriesResult Ok(IReadOnlyList<BudgetCategoryDto> categories) =>
        new() { Categories = categories };
}

public sealed record DepartmentBudgetDto
{
    public required Guid DepartmentId { get; init; }

    public required string DepartmentName { get; init; }

    // Null where nobody has set a budget for this department, which reads
    // differently from a budget of nothing.
    public decimal? BudgetMonthly { get; init; }

    public required IReadOnlyList<DepartmentBudgetRowDto> Rows { get; init; }

    public required decimal AllocatedPercentage { get; init; }

    // What is left over, reported rather than left to the reader to subtract.
    public required decimal UnallocatedPercentage { get; init; }

    // Null for the same reason as BudgetMonthly: there is no amount to leave
    // over when there is no budget.
    public decimal? UnallocatedAmount { get; init; }
}

public sealed record DepartmentBudgetRowDto
{
    public required Guid CategoryId { get; init; }

    public required string Name { get; init; }

    public required decimal Percentage { get; init; }

    public decimal? Amount { get; init; }
}
