using Microsoft.EntityFrameworkCore;
using Motee.Application.Auth;
using Motee.Application.Common;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Common;

// Whether somebody can still get in, as one answer in one place.
//
// The membership is the door. Every authentication path reads it and none of them looks
// at the employee row: LoginService, RefreshTokenService and SessionIssuer all check
// MembershipStatus alone. So marking somebody Inactive or Deleted does nothing to their
// password on its own, and anything that ends somebody's employment has to come through
// here or it has not ended their access.
//
// Extracted from OffboardingService, which had the only correct implementation and kept
// it private. Deleting an employee went through EmployeeService instead and closed
// nothing, so a deleted person could still sign in — the behaviour was written down, and
// simply was not reachable from the other door into the same room.
internal sealed class AccountDoor(
    MoteeDbContext dbContext,
    IRequestContext requestContext,
    IRefreshTokenService refreshTokens,
    TimeProvider timeProvider)
{
    // Shuts an account and ends its sessions. Quiet when there is no account at all,
    // which is ordinary: plenty of employee records belong to nobody who signs in.
    //
    // Found through employee_id, whose unique index makes it a single answer, and the
    // row carries its own tenant — so the sessions that go are this company's, while the
    // same address keeps working at its other employer.
    public async Task CloseAsync(
        Guid employeeId,
        string reason,
        CancellationToken cancellationToken = default)
    {
        if (await MembershipAsync(employeeId, cancellationToken) is not TenantMembership membership)
        {
            return;
        }

        // Already shut, for this reason or another. Rewriting the reason would lose why
        // it was first shut, which is the part somebody later needs.
        if (membership.Status != MembershipStatus.Active
            && membership.Status != MembershipStatus.Restricted)
        {
            return;
        }

        membership.Status = MembershipStatus.Suspended;
        membership.StatusReason = reason;
        membership.StatusChangedByUserId = CurrentUser();
        membership.StatusChangedAt = timeProvider.GetUtcNow();

        // Their refresh tokens go with it. The access token they are holding still works
        // until it expires — fifteen minutes — because the alternative is checking a
        // revocation list on every request for the sake of one rare event.
        await refreshTokens.RevokeForTenantAsync(
            membership.UserId, membership.TenantId, cancellationToken);
    }

    // Only from Suspended, which is the state this class sets. A membership Locked for a
    // reason of its own — an investigation — is not employment's to lift, so somebody
    // reinstated mid-investigation stays locked until an administrator says otherwise.
    public async Task ReopenAsync(
        Guid employeeId,
        CancellationToken cancellationToken = default)
    {
        if (await MembershipAsync(employeeId, cancellationToken)
            is not { Status: MembershipStatus.Suspended } membership)
        {
            return;
        }

        membership.Status = MembershipStatus.Active;
        membership.StatusReason = null;
        membership.StatusChangedByUserId = CurrentUser();
        membership.StatusChangedAt = timeProvider.GetUtcNow();
    }

    // Deliberately ignores the tenant filter. A membership is reached by employee id,
    // which is unique across the platform, and the caller is acting on that employee
    // whether or not the ambient tenant has been resolved yet.
    private Task<TenantMembership?> MembershipAsync(
        Guid employeeId,
        CancellationToken cancellationToken) =>
        dbContext.TenantMemberships
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(
                membership => membership.EmployeeId == employeeId, cancellationToken);

    private Guid? CurrentUser() =>
        Guid.TryParse(requestContext.UserId, out Guid userId) ? userId : null;
}
