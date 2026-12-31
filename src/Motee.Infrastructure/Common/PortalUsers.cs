using Microsoft.EntityFrameworkCore;
using Motee.Domain.Authorization;
using Motee.Domain.Identity;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Common;

// Which of these people work in the HR console, and which in the self-service portal.
//
// It matters because a notification carries the place to go, and the two portals serve
// several of the same screens under different paths. An approver sent to the console
// route their shell refuses lands on a blank page; an HR admin sent to the employee
// route lands outside the register they work from. Both are dead ends reached from the
// bell.
//
// The frontend's own rule, mirrored: the console is for somebody holding an access
// level, and a line manager is scoped to the employee portal with a view of their
// reports. So anybody holding a level that is not the seeded line-manager one works in
// the console, and so does the owner, who holds no level and has every screen.
//
// Matched on TemplateSlug rather than on name, because a tenant renames levels freely. A
// level a tenant created itself has no slug, which counts as the console: it was created
// on a console screen for console work.
//
// Shared rather than copied. Two readings of this rule is two answers the first time one
// of them is corrected, and the symptom — a link that opens nothing, for some people — is
// not one anybody reports as a routing bug.
internal static class PortalUsers
{
    public static async Task<IReadOnlySet<Guid>> ConsoleAsync(
        MoteeDbContext dbContext,
        Guid tenantId,
        IReadOnlyCollection<Guid> userIds,
        CancellationToken cancellationToken)
    {
        if (userIds.Count == 0)
        {
            return new HashSet<Guid>();
        }

        string lineManager = Roles.ToSlug(Role.LineManager);

        List<Guid> owners = await dbContext.TenantMemberships
            .AsNoTracking()
            .Where(membership => membership.TenantId == tenantId
                && membership.IsOwner
                && userIds.Contains(membership.UserId))
            .Select(membership => membership.UserId)
            .ToListAsync(cancellationToken);

        List<Guid> levelled = await dbContext.UserAccessLevels
            .AsNoTracking()
            .Where(assignment => userIds.Contains(assignment.UserId))
            .Join(
                dbContext.AccessLevels.Where(level =>
                    level.Status == AccessLevelStatus.Active
                    && (level.TemplateSlug == null || level.TemplateSlug != lineManager)),
                assignment => assignment.AccessLevelId,
                level => level.Id,
                (assignment, _) => assignment.UserId)
            .ToListAsync(cancellationToken);

        return new HashSet<Guid>([.. owners, .. levelled]);
    }

    // The accounts an employee signs in with. An employee with no login cannot be told
    // anything, which is why every notifier here treats this as the question that decides
    // whether there is anybody to notify at all.
    public static async Task<List<Guid>> AccountsOfAsync(
        MoteeDbContext dbContext,
        Guid employeeId,
        CancellationToken cancellationToken) =>
        await dbContext.TenantMemberships
            .AsNoTracking()
            .Where(membership => membership.EmployeeId == employeeId)
            .Select(membership => membership.UserId)
            .ToListAsync(cancellationToken);

    // The same question for a group, in one query. Chasing everybody who has not agreed
    // to a policy asks it of a few hundred people at once, and asking one at a time is
    // a few hundred round trips to produce one list.
    public static async Task<List<Guid>> AccountsOfManyAsync(
        MoteeDbContext dbContext,
        IReadOnlyCollection<Guid> employeeIds,
        CancellationToken cancellationToken)
    {
        if (employeeIds.Count == 0)
        {
            return [];
        }

        return await dbContext.TenantMemberships
            .AsNoTracking()
            .Where(membership => membership.EmployeeId != null
                && employeeIds.Contains(membership.EmployeeId.Value))
            .Select(membership => membership.UserId)
            .Distinct()
            .ToListAsync(cancellationToken);
    }
}
