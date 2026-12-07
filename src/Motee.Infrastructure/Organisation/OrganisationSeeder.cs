using Motee.Domain.Organisation;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Organisation;

// The one department a company starts with.
//
// It exists because the product asks for it before a company has had any chance to set it
// up: EmployeeRequest.DepartmentId is required and validated, so a tenant with no
// departments cannot add a single person — the first thing anybody does after signing up.
//
// One, not a taxonomy. A seeded list of Engineering, Sales, Finance and Operations would
// be wrong for most companies registering, and the work of deleting four departments is
// worse than the work of renaming one: a company that renames General has described
// itself, while a company that deletes Sales has only tidied up after us.
//
// No branch, deliberately, though the web app team's checklist asked for one.
// Employee.BranchId is optional and says so, so there was never anything blocked — and a
// seeded Head Office does active harm. CompanyService reads the company's address off the
// branch marked Headquarters, so a seeded one hands every new company an address nobody
// typed; "saying so beats inventing one" is a principle the company tests are named
// after. Worse, the day a company records its real head office there are two, and the
// profile goes on showing the empty one. The Branches screen wants an empty state here,
// not a placeholder.
internal sealed class OrganisationSeeder(MoteeDbContext dbContext, TimeProvider timeProvider)
{
    public void Seed(Guid tenantId)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();

        dbContext.Departments.Add(new Department
        {
            Id = Guid.NewGuid(),

            // Set explicitly: registration runs before any tenant is current, so the
            // context has nothing to stamp this from.
            TenantId = tenantId,
            Name = "General",
            Code = "GEN",
            Description = "Everybody, until the company says otherwise.",
            Status = DepartmentStatus.Active,

            // Nobody heads it, and nobody should. A company of one has no department
            // head, and naming the registrant would write them into an org chart they
            // are not part of — they have no employee record at all.
            HeadEmployeeId = null,
            CreatedAt = now,
            UpdatedAt = now,
        });
    }
}
