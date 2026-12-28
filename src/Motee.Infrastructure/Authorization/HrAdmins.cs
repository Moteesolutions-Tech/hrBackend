using Microsoft.EntityFrameworkCore;
using Motee.Application.Common;
using Motee.Application.Tenancy;
using Motee.Domain.Authorization;
using Motee.Domain.Identity;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Authorization;

// Whoever runs the HR system here: the account owner, or somebody holding the level
// seeded as HR Admin.
//
// Needed because "HR Admin only" is not something the permission model can say. That
// model is deliberately about modules and actions, not job titles — an access level is
// renamed, split and rebuilt by the tenant, and a check against a name would break the
// first time somebody called theirs "People Ops". So where a rule really is about the
// senior role rather than about a permission, it is asked here and answered once.
//
// The two rules that need it are restoring an archived review and restoring an archived
// case. Both are the undo of a delete, and the whole point of the archive is that the
// person who put something away is not necessarily the person who decides it comes back.
//
// Matched on TemplateSlug, which survives renaming. A tenant that deleted its seeded
// HR Admin level outright leaves only the owner, which is the right answer: there is no
// such level to hold.
//
// Note that PermissionAction.Administer would have been the obvious gate and is not: the
// seeded HR Admin level is granted View, Create, Edit, Delete, Export and Approve, and
// never Administer. Gating on it would have refused every HR Admin in every company.
internal sealed class HrAdmins(
    MoteeDbContext dbContext,
    IRequestContext requestContext,
    ICurrentTenant currentTenant)
{
    public async Task<bool> IncludesCallerAsync(CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(requestContext.UserId, out Guid userId))
        {
            return false;
        }

        // The owner bypasses the permission check everywhere else in the product, for
        // the reason given on PermissionAuthorizationHandler: a level enumerating
        // everything goes stale, a bypass does not. The same applies here.
        bool owner = await dbContext.TenantMemberships
            .AsNoTracking()
            .AnyAsync(
                membership => membership.TenantId == currentTenant.TenantId
                    && membership.UserId == userId
                    && membership.IsOwner
                    && membership.Status == MembershipStatus.Active,
                cancellationToken);

        if (owner)
        {
            return true;
        }

        string slug = Roles.ToSlug(Role.HrAdmin);

        return await dbContext.UserAccessLevels
            .AsNoTracking()
            .AnyAsync(
                assignment => assignment.UserId == userId
                    && dbContext.AccessLevels.Any(level =>
                        level.Id == assignment.AccessLevelId
                        && level.Status == AccessLevelStatus.Active
                        && level.TemplateSlug == slug),
                cancellationToken);
    }
}
