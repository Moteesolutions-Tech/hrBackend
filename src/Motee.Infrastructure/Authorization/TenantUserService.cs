using Microsoft.EntityFrameworkCore;
using Motee.Application.Auth;
using Motee.Application.Authorization;
using Motee.Application.Common;
using Motee.Application.Tenancy;
using Motee.Domain.Authorization;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Authorization;

internal sealed class TenantUserService(
    MoteeDbContext dbContext,
    ICurrentTenant currentTenant,
    IRequestContext requestContext,
    IRefreshTokenService refreshTokens,
    Application.Approvals.IApprovalService approvals,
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

        List<TenantUserDto> rows = await dbContext.Users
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

                // Worked out below rather than here: it folds the membership's status
                // together with two facts about the account, and expressing that as one
                // nested ternary over repeated subqueries is unreadable and makes the
                // database answer the same question four times.
                State = UserAccountState.Active,

                StateReason = dbContext.TenantMemberships
                    .Where(membership => membership.UserId == user.Id
                        && membership.TenantId == tenantId)
                    .Select(membership => membership.StatusReason)
                    .FirstOrDefault(),

                StateChangedByUserId = dbContext.TenantMemberships
                    .Where(membership => membership.UserId == user.Id
                        && membership.TenantId == tenantId)
                    .Select(membership => membership.StatusChangedByUserId)
                    .FirstOrDefault(),

                StateChangedAt = dbContext.TenantMemberships
                    .Where(membership => membership.UserId == user.Id
                        && membership.TenantId == tenantId)
                    .Select(membership => membership.StatusChangedAt)
                    .FirstOrDefault(),

                MembershipStatus = dbContext.TenantMemberships
                    .Where(membership => membership.UserId == user.Id
                        && membership.TenantId == tenantId)
                    .Select(membership => membership.Status)
                    .FirstOrDefault(),

                EmailConfirmed = user.EmailConfirmed,

                LockedUntil = user.LockoutEnd > now ? user.LockoutEnd : null,
                CreatedAt = user.CreatedAt,
                LastLoginAt = user.LastLoginAt,
            })
            .ToListAsync(cancellationToken);

        return [.. rows.Select(row => row with { State = StateOf(row) })];
    }

    // The one state column the screen shows, folded out of three facts.
    //
    // An administrator's decision wins: somebody revoked who has also tripped Identity's
    // lockout reads as revoked, because that is what an admin did and the lockout would
    // expire out from under it. Unverified beats the automatic lockout for the opposite
    // reason — verifying is the thing they have to do first, and a lockout that clears
    // itself would otherwise hide it.
    private static UserAccountState StateOf(TenantUserDto row) => row.MembershipStatus switch
    {
        MembershipStatus.Suspended => UserAccountState.Revoked,
        MembershipStatus.Locked => UserAccountState.Locked,
        MembershipStatus.Restricted => UserAccountState.Restricted,
        _ when !row.EmailConfirmed => UserAccountState.Pending,
        _ when row.LockedUntil is not null => UserAccountState.AutoLocked,
        _ => UserAccountState.Active,
    };

    public async Task<TenantUserResult> SetStateAsync(
        Guid userId,
        AccountStateRequest request,
        CancellationToken cancellationToken = default)
    {
        if (currentTenant.TenantId is not Guid tenantId)
        {
            return TenantUserResult.Failed(TenantUserOutcome.NotFound);
        }

        // Their own account. Checked before the lookup, so an admin aiming at themselves
        // gets the reason rather than a generic refusal.
        if (CurrentUserId() is Guid caller && caller == userId)
        {
            return TenantUserResult.Failed(TenantUserOutcome.CannotActOnSelf);
        }

        // Outside the tenant query filter, like every read of this table — see the
        // comment on TenantMembership.
        TenantMembership? membership = await dbContext.TenantMemberships
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(
                candidate => candidate.UserId == userId && candidate.TenantId == tenantId,
                cancellationToken);

        if (membership is null)
        {
            return TenantUserResult.Failed(TenantUserOutcome.NotFound);
        }

        // The company's way back in. Barring them leaves nobody who can undo it.
        if (membership.IsOwner)
        {
            return TenantUserResult.Failed(TenantUserOutcome.CannotActOnOwner);
        }

        // Last, after the three refusals about whether this account can be acted on at
        // all. "Say why" is about the payload, and answering it first would tell somebody
        // to write a reason for a change that was never going to be allowed.
        string? reason = string.IsNullOrWhiteSpace(request.Reason)
            ? null
            : request.Reason.Trim();

        if (request.State != ManagedAccountState.Active && reason is null)
        {
            return TenantUserResult.Failed(TenantUserOutcome.ReasonRequired);
        }

        membership.Status = request.State switch
        {
            ManagedAccountState.Locked => MembershipStatus.Locked,
            ManagedAccountState.Restricted => MembershipStatus.Restricted,
            ManagedAccountState.Revoked => MembershipStatus.Suspended,
            _ => MembershipStatus.Active,
        };

        // Cleared on the way back to Active: a reason sitting beside a working account
        // reads as a restriction still in force.
        membership.StatusReason = request.State == ManagedAccountState.Active ? null : reason;
        membership.StatusChangedByUserId = CurrentUserId();
        membership.StatusChangedAt = timeProvider.GetUtcNow();

        // An administrator has taken the row over, so employment's note of what to put
        // back is void. Leaving it would mean a later employment change could reopen an
        // account this administrator had just revoked, or undo a restriction they had
        // just imposed, and restore the state they decided against — see AccountDoor.
        membership.ClosedFromStatus = null;
        membership.ClosedFromReason = null;

        await dbContext.SaveChangesAsync(cancellationToken);

        // Their refresh tokens go with it, or somebody locked out keeps working until
        // their access token expires — which on a long-lived session is the rest of the
        // day. Restricted keeps its sessions: they are meant to still be signed in, and
        // the permission layer has already stopped granting them anything.
        if (membership.Status is MembershipStatus.Locked or MembershipStatus.Suspended)
        {
            await refreshTokens.RevokeForTenantAsync(userId, tenantId, cancellationToken);
        }

        // And anything waiting on them is now waiting on nobody.
        //
        // Restricted counts as well as the two above: a restricted account signs in and
        // holds no permission, so it cannot approve anything either. The resolver already
        // reads Active alone, and this just tells the chains to ask it again.
        //
        // After the save, because whether somebody can still act is read from the
        // membership in the database rather than from the change tracker.
        if (membership.EmployeeId is Guid employeeId
            && membership.Status != MembershipStatus.Active)
        {
            await approvals.ReresolveAroundAsync(employeeId, cancellationToken);
        }

        TenantUserDto? updated = (await ListAsync(cancellationToken))
            .FirstOrDefault(user => user.Id == userId);

        return updated is null
            ? TenantUserResult.Failed(TenantUserOutcome.NotFound)
            : TenantUserResult.Ok(updated);
    }

    private Guid? CurrentUserId() =>
        Guid.TryParse(requestContext.UserId, out Guid id) ? id : null;
}
