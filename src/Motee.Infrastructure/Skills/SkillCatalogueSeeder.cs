using Motee.Domain.Skills;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Skills;

// The starter skill catalogue, written as the new company's own rows.
//
// See SkillCatalogueSeeds for what is in it and why it is generic. What matters here
// is that it is written at all: the catalogue is the only list a joiner's skills can
// be matched against, and an empty one cannot be filled from any screen the product
// currently has.
internal sealed class SkillCatalogueSeeder(MoteeDbContext dbContext, TimeProvider timeProvider)
{
    public void Seed(Guid tenantId)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();

        foreach (SkillCatalogueSeed seed in SkillCatalogueSeeds.All)
        {
            dbContext.Skills.Add(new Skill
            {
                Id = Guid.NewGuid(),

                // Set explicitly: registration runs before any tenant is current, so
                // the context has nothing to stamp this from.
                TenantId = tenantId,
                Name = seed.Name,
                Category = seed.Category,
                Description = seed.Description,
                IsActive = true,
                CreatedAt = now,
                UpdatedAt = now,
            });
        }
    }
}
