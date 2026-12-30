using Microsoft.EntityFrameworkCore;
using Motee.Application.Organisation;
using Motee.Application.Tenancy;
using Motee.Domain.Common;
using Motee.Domain.Compensation;
using Motee.Domain.Employees;
using Motee.Domain.Expenses;
using Motee.Domain.Organisation;
using Motee.Domain.Tenants;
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

    public async Task<IReadOnlyList<BudgetUsageRow>> UsageAsync(
        CancellationToken cancellationToken = default)
    {
        List<BudgetedDepartment> departments = await dbContext.Departments
            .AsNoTracking()
            .Select(department => new BudgetedDepartment
            {
                Id = department.Id,
                Name = department.Name,
                BudgetMonthly = department.BudgetMonthly,
            })
            .ToListAsync(cancellationToken);

        if (departments.Count == 0)
        {
            return [];
        }

        // Everybody with a department, whatever their status. A leaver's pay for the
        // months they worked is money the department spent, and leaving them out would
        // make a department look cheaper the more people left it.
        List<BudgetedPerson> people = await dbContext.Employees
            .AsNoTracking()
            .Where(employee => employee.DepartmentId != null
                && employee.Status != EmployeeStatus.Deleted)
            .Select(employee => new BudgetedPerson
            {
                EmployeeId = employee.Id,
                DepartmentId = employee.DepartmentId,
                StartDate = employee.StartDate,
                DateOfLeaving = employee.DateOfLeaving,
            })
            .ToListAsync(cancellationToken);

        if (people.Count == 0)
        {
            return BudgetUsage.Of(departments, [], [], [], await TodayAsync(cancellationToken));
        }

        List<Guid> ids = [.. people.Select(person => person.EmployeeId)];

        // Approved changes only. A raise still waiting on a chain is not money the
        // department has spent, and a rejected one never will be.
        List<BudgetedPay> pay = await dbContext.SalaryChanges
            .AsNoTracking()
            .Where(change => ids.Contains(change.EmployeeId)
                && change.Status == SalaryChangeStatus.Approved)
            .Select(change => new BudgetedPay
            {
                EmployeeId = change.EmployeeId,
                EffectiveDate = change.EffectiveDate,
                Amount = change.NewAmount,
                Period = change.Period,
                Currency = change.Currency,
            })
            .ToListAsync(cancellationToken);

        // Reimbursed, not approved. Clearing the last step of the chain means the money
        // has gone, and an approved claim nobody has paid yet is a commitment rather
        // than a spend.
        List<BudgetedExpense> expenses = await dbContext.ExpenseClaims
            .AsNoTracking()
            .Where(claim => ids.Contains(claim.EmployeeId)
                && claim.Status == ExpenseStatus.Reimbursed)
            .Select(claim => new BudgetedExpense
            {
                EmployeeId = claim.EmployeeId,
                Amount = claim.Amount,
                IncurredOn = claim.IncurredOn,
                Currency = claim.Currency,
            })
            .ToListAsync(cancellationToken);

        return BudgetUsage.Of(
            departments, people, pay, expenses, await TodayAsync(cancellationToken));
    }

    // The company's own date. A figure headed "Jan–Dec" that turns over at midnight UTC
    // puts Lagos into next year an hour early and keeps Auckland in the old one all day.
    private async Task<DateOnly> TodayAsync(CancellationToken cancellationToken)
    {
        if (currentTenant.TenantId is not Guid tenantId)
        {
            return TenantClock.DayOf(timeProvider.GetUtcNow(), null);
        }

        // The whole Settings object: it is jsonb behind a value converter, so selecting
        // a property of it does not reach the column. Scoped by id because tenants are
        // not themselves tenant-scoped.
        TenantSettings? settings = await dbContext.Tenants
            .AsNoTracking()
            .Where(tenant => tenant.Id == tenantId)
            .Select(tenant => tenant.Settings)
            .FirstOrDefaultAsync(cancellationToken);

        return TenantClock.DayOf(timeProvider.GetUtcNow(), settings?.TimeZoneId);
    }

    private IOrderedQueryable<BudgetCategory> Ordered() => dbContext.BudgetCategories
        .AsNoTracking()
        .OrderBy(category => category.SortOrder)
        .ThenBy(category => category.Name);
}
