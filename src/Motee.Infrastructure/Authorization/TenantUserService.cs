using Microsoft.EntityFrameworkCore;
using Motee.Application.Authorization;
using Motee.Application.Tenancy;
using Motee.Domain.Authorization;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Authorization;

internal sealed class TenantUserService(
    MoteeDbContext dbContext,
    ICurrentTenant currentTenant,
    TimeProvider timeProvider) : ITenantUserService
{
    public async Task<IReadOnlyList<TenantUserDto>> ListAsync(
        CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();

        // Users are deliberately not ITenantScoped, so the global filter does not cover
        // them: login has to find someone by email before any tenant is known, and
        // platform staff belong to none. That makes every query over Users responsible
        // for its own tenant clause, and forgetting it returns every company's people —
        // which is exactly what the first version of this method did.
        if (currentTenant.TenantId is not Guid tenantId)
        {
            return [];
        }

        // Driven from the memberships at this company rather than from each account's own
        // tenant column, which is the only way to list the right people now that an
        // address can belong to several companies. Reading users.tenant_id would have
        // omitted anybody whose account row names a different company — a contractor
        // employed here but registered elsewhere would simply not appear on this screen.
        //
        // Platform staff carry no membership anywhere and operate across all companies,
        // so they fall out of this join rather than needing excluding.
        IQueryable<Guid> here = dbContext.TenantMemberships
            .AsNoTracking()
            .Where(membership => membership.TenantId == tenantId)
            .Select(membership => membership.UserId);

        return await dbContext.Users
            .AsNoTracking()
            .Where(user => here.Contains(user.Id) && !user.IsPlatformStaff)
            .OrderBy(user => user.FirstName)
            .ThenBy(user => user.LastName)
            .Select(user => new TenantUserDto
            {
                Id = user.Id,
                Name = user.FirstName + " " + user.LastName,
                Initials = user.FirstName.Substring(0, 1) + user.LastName.Substring(0, 1),
                Email = user.Email!,
                // Of this company. Somebody who owns another one is not an owner here.
                IsOwner = dbContext.TenantMemberships
                    .Where(membership => membership.UserId == user.Id
                        && membership.TenantId == tenantId)
                    .Select(membership => membership.IsOwner)
                    .FirstOrDefault(),

                EmployeeId = dbContext.TenantMemberships
                    .Where(membership => membership.UserId == user.Id
                        && membership.TenantId == tenantId)
                    .Select(membership => membership.EmployeeId)
                    .FirstOrDefault(),

                // Read through from the employee record rather than stored on the user,
                // so a promotion or a transfer shows here without a second write.
                JobTitle = dbContext.Employees
                    .Where(employee => dbContext.TenantMemberships
                        .Any(membership => membership.UserId == user.Id
                            && membership.TenantId == tenantId
                            && membership.EmployeeId == employee.Id))
                    .Select(employee => employee.JobTitle)
                    .FirstOrDefault(),

                DepartmentName = dbContext.Employees
                    .Where(employee => dbContext.TenantMemberships
                        .Any(membership => membership.UserId == user.Id
                            && membership.TenantId == tenantId
                            && membership.EmployeeId == employee.Id))
                    .SelectMany(employee => dbContext.Departments
                        .Where(department => department.Id == employee.DepartmentId)
                        .Select(department => department.Name))
                    .FirstOrDefault(),

                AccessLevels = dbContext.UserAccessLevels
                    .Where(assignment => assignment.UserId == user.Id
                        && assignment.TenantId == tenantId)
                    .SelectMany(assignment => dbContext.AccessLevels
                        .Where(level => level.Id == assignment.AccessLevelId)
                        .Select(level => new HeldAccessLevelDto
                        {
                            Id = level.Id,
                            Name = level.Name,

                            // Draft counts as inactive here: neither grants anything,
                            // and the screen only needs to say whether this assignment
                            // currently does something.
                            IsActive = level.Status == AccessLevelStatus.Active,
                        }))
                    .OrderBy(level => level.Name)
                    .ToList(),

                // Order matters. Someone unverified who has also tripped the lockout is
                // reported as Pending, because verifying is what they have to do first
                // and a lockout that expires on its own would otherwise hide it.
                State = !user.EmailConfirmed
                    ? UserAccountState.Pending
                    : user.LockoutEnd > now
                        ? UserAccountState.Locked
                        : UserAccountState.Active,

                LockedUntil = user.LockoutEnd > now ? user.LockoutEnd : null,
                CreatedAt = user.CreatedAt,
                LastLoginAt = user.LastLoginAt,
            })
            .ToListAsync(cancellationToken);
    }
}
