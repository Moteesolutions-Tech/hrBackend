using Motee.Domain.Organisation;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Organisation;

// The five starter categories, so the department screen has a split to draw
// before anybody configures one.
//
// Seeded into the table rather than returned when the table is empty. A
// fallback would be a second place the list lives, and a company that
// deliberately cleared its categories would find them back on the next read.
internal sealed class BudgetCategorySeeder(MoteeDbContext dbContext, TimeProvider timeProvider)
{
    public void Seed(Guid tenantId)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();
        int position = 0;

        foreach ((string name, decimal percentage) in BudgetCategories.Seeds)
        {
            dbContext.BudgetCategories.Add(new BudgetCategory
            {
                Id = Guid.NewGuid(),

                // Set explicitly: registration runs before any tenant is
                // current, so the context has nothing to stamp this from.
                TenantId = tenantId,
                Name = name,
                Percentage = percentage,
                SortOrder = position++,
                CreatedAt = now,
                UpdatedAt = now,
            });
        }
    }
}
