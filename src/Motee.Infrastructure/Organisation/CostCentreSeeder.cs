using Motee.Domain.Organisation;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Organisation;

// The five starter cost centres from the client's §7.3, so a workforce request has
// real codes to pick from on the first day.
//
// Seeded into the table rather than returned when it is empty, like the budget
// categories: a fallback would be a second place the list lives, and a company that
// deliberately cleared its centres would find them back on the next read.
//
// Five generic finance codes, which is a different judgement from OrganisationSeeder's
// one department — seeding Engineering and Sales as departments would describe a
// company wrongly, while HR001, FIN001 and OPS300 are the lines nearly every company
// does book against, and the client supplied these five by name.
internal sealed class CostCentreSeeder(MoteeDbContext dbContext, TimeProvider timeProvider)
{
    public void Seed(Guid tenantId)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();

        foreach ((string code, string name, string businessUnit) in CostCentres.Seeds)
        {
            dbContext.CostCentres.Add(new CostCentre
            {
                Id = Guid.NewGuid(),

                // Set explicitly: registration runs before any tenant is current, so the
                // context has nothing to stamp this from.
                TenantId = tenantId,
                Code = code,
                Name = name,
                BusinessUnit = businessUnit,

                // No department. The seeded General department is everybody, so naming it
                // the default for all five would say each of them pays for the same
                // people — which is the opposite of what a cost centre is for.
                DepartmentId = null,
                IsActive = true,
                CreatedAt = now,
                UpdatedAt = now,
            });
        }
    }
}
