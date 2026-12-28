using Microsoft.EntityFrameworkCore;
using Motee.Application.Organisation;
using Motee.Application.Tenancy;
using Motee.Domain.Organisation;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Organisation;

internal sealed class DepartmentBudgetService(
    MoteeDbContext dbContext,
    ICurrentTenant currentTenant,
    TimeProvider timeProvider) : IDepartmentBudgetService
{
    public async Task<IReadOnlyList<BudgetCategoryDto>> CategoriesAsync(
        CancellationToken cancellationToken = default) =>
        await Ordered().Select(category => new BudgetCategoryDto
        {
            Id = category.Id,
            Name = category.Name,
            Percentage = category.Percentage,
        }).ToListAsync(cancellationToken);

    public async Task<BudgetCategoriesResult> SaveCategoriesAsync(
        BudgetCategoriesRequest request,
        CancellationToken cancellationToken = default)
    {
        BudgetCategoryRefusal refusal = BudgetCategories.Check(
            [.. request.Categories.Select(category =>
                ((string?)category.Name, category.Percentage))]);

        if (refusal != BudgetCategoryRefusal.None)
        {
            return BudgetCategoriesResult.Refused(refusal);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        List<BudgetCategory> existing = await dbContext.BudgetCategories
            .ToListAsync(cancellationToken);

        // Matched by name so a category that survives the edit keeps its id.
        // The department screen has nothing keyed on these ids yet, but
        // anything that later cites one — a budget line, a report column —
        // would break if renaming an unrelated row renumbered them all.
        Dictionary<string, BudgetCategory> byName = existing
            .GroupBy(category => category.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

        List<BudgetCategory> kept = [];

        for (int position = 0; position < request.Categories.Count; position++)
        {
            BudgetCategoryRequest wanted = request.Categories[position];
            string name = wanted.Name.Trim();

            if (!byName.TryGetValue(name, out BudgetCategory? category))
            {
                category = new BudgetCategory
                {
                    Id = Guid.NewGuid(),
                    TenantId = currentTenant.TenantId ?? Guid.Empty,
                    Name = name,
                    CreatedAt = now,
                };

                dbContext.BudgetCategories.Add(category);
            }

            category.Name = name;
            category.Percentage = wanted.Percentage;
            category.SortOrder = position;
            category.UpdatedAt = now;

            kept.Add(category);
        }

        foreach (BudgetCategory gone in existing.Except(kept))
        {
            dbContext.BudgetCategories.Remove(gone);
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        return BudgetCategoriesResult.Ok(
        [
            .. kept.Select(category => new BudgetCategoryDto
            {
                Id = category.Id,
                Name = category.Name,
                Percentage = category.Percentage,
            }),
        ]);
    }

    public async Task<DepartmentBudgetDto?> SplitAsync(
        Guid departmentId,
        CancellationToken cancellationToken = default)
    {
        Department? department = await dbContext.Departments
            .AsNoTracking()
            .FirstOrDefaultAsync(row => row.Id == departmentId, cancellationToken);

        if (department is null)
        {
            return null;
        }

        List<BudgetCategory> categories = await Ordered().ToListAsync(cancellationToken);

        decimal allocated = categories.Sum(category => category.Percentage);

        return new DepartmentBudgetDto
        {
            DepartmentId = department.Id,
            DepartmentName = department.Name,
            BudgetMonthly = department.BudgetMonthly,
            Rows =
            [
                .. categories.Select(category => new DepartmentBudgetRowDto
                {
                    CategoryId = category.Id,
                    Name = category.Name,
                    Percentage = category.Percentage,
                    Amount = BudgetCategories.Amount(
                        department.BudgetMonthly, category.Percentage),
                }),
            ],
            AllocatedPercentage = allocated,
            UnallocatedPercentage = 100m - allocated,
            UnallocatedAmount = BudgetCategories.Amount(
                department.BudgetMonthly, 100m - allocated),
        };
    }

    private IOrderedQueryable<BudgetCategory> Ordered() => dbContext.BudgetCategories
        .AsNoTracking()
        .OrderBy(category => category.SortOrder)
        .ThenBy(category => category.Name);
}
