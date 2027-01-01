using Microsoft.EntityFrameworkCore;
using Motee.Application.Auth;
using Motee.Domain.Identity;
using Motee.Domain.Platform;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Auth;

internal sealed class SessionIssuer(
    MoteeDbContext dbContext,
    IAccessTokenService accessTokens,
    IRefreshTokenService refreshTokens) : ISessionIssuer
{
    public async Task<IssuedSession?> IssueForOnlyCompanyAsync(
        Guid userId,
        string? ipAddress,
        CancellationToken cancellationToken = default)
    {
        List<Guid> companies = await dbContext.TenantMemberships
            .AsNoTracking()
            // Restricted counts: they sign in and hold nothing. Excluding them here would
            // leave somebody mid-investigation unable to reach their own payslips.
            .Where(membership =>
                membership.Status == Domain.Tenants.MembershipStatus.Active
                || membership.Status == Domain.Tenants.MembershipStatus.Restricted)
            .Where(membership => membership.UserId == userId)
            .Select(membership => membership.TenantId)

            // Two is enough to know it is ambiguous; there is no reason to read more.
            .Take(2)
            .ToListAsync(cancellationToken);

        return companies.Count == 1
            ? await IssueAsync(userId, companies[0], ipAddress, cancellationToken)
            : null;
    }

    public async Task<IssuedSession?> IssueAsync(
        Guid userId,
        Guid tenantId,
        string? ipAddress,
        CancellationToken cancellationToken = default)
    {
        // Who they are at this company, which is the thing that used to be read off the
        // account. An address belonging to two companies has a different employee record
        // and possibly a different answer to "are you the owner" at each, so a session
        // cannot be minted without knowing which one it is for.
        //
        // A suspended membership mints nothing. Suspension is per company, so this is the
        // one place that has to notice — the account and its other companies are fine.
        var membership = await dbContext.TenantMemberships
            .AsNoTracking()
            .Where(row => row.UserId == userId && row.TenantId == tenantId)
            .Select(row => new { row.EmployeeId, row.IsOwner, row.Status })
            .FirstOrDefaultAsync(cancellationToken);

        // Locked and suspended mint nothing; restricted mints a session that grants
        // nothing. See TenantMemberships.CanSignIn.
        if (membership is null
            || membership.Status is not (Domain.Tenants.MembershipStatus.Active
                or Domain.Tenants.MembershipStatus.Restricted))
        {
            return null;
        }

        // An account that is closing admits the owner and nobody else.
        //
        // Not a membership status, because this is about the company rather than the
        // person: suspending every membership one by one would be indistinguishable from
        // an administrator having done it, and un-suspending them on cancellation would
        // restore people who really were suspended.
        //
        // The owner keeps signing in because they are the only one who can stop it, and
        // a window to change their mind they cannot reach is not a window.
        if (!membership.IsOwner
            && await dbContext.Tenants
                .AsNoTracking()
                .AnyAsync(
                    tenant => tenant.Id == tenantId
                        && tenant.Status == Domain.Tenants.TenantClosures.ClosingStatus,
                    cancellationToken))
        {
            return null;
        }

        // User, role and the tenant's onboarding state in one round trip.
        SessionRow? row = await dbContext.Users
            .Where(user => user.Id == userId)
            .Select(user => new SessionRow
            {
                UserId = user.Id,
                Email = user.Email!,
                TenantId = tenantId,
                EmployeeId = membership.EmployeeId,
                IsPlatformStaff = user.IsPlatformStaff,
                PlatformRole = user.PlatformRole,
                IsOwner = membership.IsOwner,

                // The levels they hold, for display. Authorization resolves these
                // again per request, so what is written here can never grant anything
                // — it only labels the session.
                // Pinned to this company explicitly. The tenant query filter cannot help
                // here — no company is current while a session is being minted — and an
                // address belonging to two employers would otherwise be labelled with
                // the roles it holds at the other one.
                Levels = dbContext.UserAccessLevels
                    .IgnoreQueryFilters()
                    .Where(assignment => assignment.UserId == user.Id
                        && assignment.TenantId == tenantId)
                    .Join(
                        dbContext.AccessLevels.Where(level =>
                            level.Status == Domain.Authorization.AccessLevelStatus.Active),
                        assignment => assignment.AccessLevelId,
                        level => level.Id,
                        (_, level) => level.Name)
                    .ToList(),
                // Of the company being signed in to, not of whichever one the account
                // row happens to name.
                OnboardingCompletedAt = dbContext.Tenants
                    .Where(tenant => tenant.Id == tenantId)
                    .Select(tenant => tenant.OnboardingCompletedAt)
                    .FirstOrDefault(),
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (row is null)
        {
            return null;
        }

        // Minted here because both halves of the session have to carry it: the access
        // token in its sid claim, the refresh token in its row.
        Guid sessionId = Guid.NewGuid();

        AccessToken accessToken = accessTokens.Issue(new TokenSubject
        {
            UserId = row.UserId,
            Email = row.Email,
            TenantId = row.TenantId,
            EmployeeId = row.EmployeeId,
            SessionId = sessionId,
            // Display only. Someone holding nothing gets an empty string rather than
            // a fallback role — they are not "read-only", they simply hold no level,
            // and the self-service floor is what reaches their own record.
            Role = row.IsOwner ? "owner" : string.Join(", ", row.Levels),
            IsPlatformStaff = row.IsPlatformStaff,
            PlatformRole = row.PlatformRole,
        });

        IssuedRefreshToken refreshToken = await refreshTokens.IssueAsync(
            row.UserId, tenantId, ipAddress, sessionId, cancellationToken);

        return new IssuedSession
        {
            AccessToken = accessToken,
            RefreshToken = refreshToken,
            UserId = row.UserId,
            TenantId = row.TenantId,
            OnboardingCompleted = row.OnboardingCompletedAt is not null,
        };
    }

    private sealed class SessionRow
    {
        public required Guid UserId { get; init; }

        public required string Email { get; init; }

        public Guid? TenantId { get; init; }

        public Guid? EmployeeId { get; init; }

        public required bool IsPlatformStaff { get; init; }

        public PlatformRole? PlatformRole { get; init; }

        public required bool IsOwner { get; init; }

        public required IReadOnlyList<string> Levels { get; init; }

        public DateTimeOffset? OnboardingCompletedAt { get; init; }
    }
}
