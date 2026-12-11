using Microsoft.EntityFrameworkCore;
using Motee.Application.Common;
using Motee.Application.Tenancy;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Common;

internal sealed class CurrentEmployee(
    MoteeDbContext dbContext,
    ICurrentTenant currentTenant,
    IRequestContext requestContext) : ICurrentEmployee
{
    public async Task<Guid?> IdAsync(CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(requestContext.UserId, out Guid userId))
        {
            return null;
        }

        if (currentTenant.TenantId is not Guid tenantId)
        {
            return null;
        }

        // Read from the membership, which is where "who this account is at this company"
        // now lives. The tenant clause is still the whole point of the class — without
        // it a session from one company could resolve an employee belonging to another —
        // but the account's own column cannot answer it: the same person has a different
        // employee record at each company.
        return await dbContext.TenantMemberships
            .AsNoTracking()
            .Where(membership => membership.UserId == userId
                && membership.TenantId == tenantId)
            .Select(membership => membership.EmployeeId)
            .FirstOrDefaultAsync(cancellationToken);
    }
}
