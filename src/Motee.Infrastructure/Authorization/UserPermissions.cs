using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Motee.Application.Auth;
using Motee.Domain.Authorization;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Authorization;

internal sealed class UserPermissions(
    MoteeDbContext dbContext,
    Application.Tenancy.ICurrentTenant currentTenant,
    IMemoryCache cache,
    TimeProvider timeProvider) : IUserPermissions
{
    // Short enough that a withdrawn level stops working within a minute even if the
    // eviction below is somehow missed, long enough that a burst of requests from one
    // page load costs a single query.
    //
    // It also bounds how late an override's expiry lands: one that lapses mid-minute
    // keeps applying until the entry does. Saving or clearing an override evicts the
    // entry outright, so only the passage of time is served stale, and only for a
    // minute.
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(1);

    public async Task<ResolvedPermissions> ForAsync(
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        if (cache.TryGetValue(Key(userId, currentTenant.TenantId), out ResolvedPermissions? cached)
            && cached is not null)
        {
            return cached;
        }

        ResolvedPermissions resolved = await LoadAsync(userId, cancellationToken);

        cache.Set(Key(userId, currentTenant.TenantId), resolved, Lifetime);

        return resolved;
    }

    // Clears this company's entry, not every company's.
    //
    // Right rather than a shortcut: this is called when a level is granted or withdrawn,
    // and a level belongs to one company — so the account's permissions elsewhere have
    // not changed and their entry is still accurate.
    public void Forget(Guid userId) => cache.Remove(Key(userId, currentTenant.TenantId));

    private async Task<ResolvedPermissions> LoadAsync(Guid userId, CancellationToken cancellationToken)
    {
        // Read from the membership, not the account.
        //
        // This was users.IsOwner, which was correct while one account belonged to one
        // company. It is privilege escalation now: owning one company would carry the
        // bypass into every other company the address belongs to, and the bypass skips
        // every permission check there is. Somebody who owns their own company and does
        // a day a week at a client would have been an administrator at the client.
        Guid? tenantId = currentTenant.TenantId;

        bool isOwner = tenantId is Guid company
            && await dbContext.TenantMemberships
                .AsNoTracking()
                .AnyAsync(
                    membership => membership.UserId == userId
                        && membership.TenantId == company
                        && membership.IsOwner
                        && membership.Status == Domain.Tenants.MembershipStatus.Active,
                    cancellationToken);

        // Only active levels grant. Draft is unfinished and inactive is withdrawn —
        // and withdrawing has to take effect at once, or deactivating a level is not
        // a control, only a label.
        //
        // Filters are ignored on purpose: this runs while resolving who the caller is,
        // and the tenant filter would be asking the question this method is answering.
        //
        // So the company is applied by hand instead, and it has to be. The comment that
        // used to be here said "a level always belongs to the same tenant as the user
        // holding it" — true while an account belonged to one company, and now false.
        // Without this clause an address employed at two companies would be granted the
        // union of what it holds at both, at whichever one it signed in to.
        // A restricted membership grants nothing, so the levels on it are not read. The
        // owner bypass above is already gated on Active; without this clause the levels
        // beside it were not, and restricting somebody would have left every permission
        // they held still working — the one thing the state exists to stop.
        bool grants = tenantId is Guid granting
            && await dbContext.TenantMemberships
                .AsNoTracking()
                .AnyAsync(
                    membership => membership.UserId == userId
                        && membership.TenantId == granting
                        && membership.Status == Domain.Tenants.MembershipStatus.Active,
                    cancellationToken);

        List<AccessLevel> held = !grants ? [] : await dbContext.UserAccessLevels
            .IgnoreQueryFilters()
            .Where(assignment => assignment.UserId == userId
                && assignment.TenantId == tenantId)
            .Join(
                dbContext.AccessLevels.IgnoreQueryFilters()
                    .Where(level => level.Status == AccessLevelStatus.Active),
                assignment => assignment.AccessLevelId,
                level => level.Id,
                (_, level) => level)
            .ToListAsync(cancellationToken);

        // C3 — this person's own adjustments, applied on top of the merge.
        //
        // Here rather than at each call site, which is the whole argument for the layer:
        // every endpoint already resolves through this method, so an override reaches
        // the permission handler, the endpoints that ask AccessDecision directly, the
        // report and search catalogues and /auth/me without any of them changing. Doing
        // it per caller would be forty places to forget.
        //
        // Read on a restricted or withdrawn membership too, and that is deliberate: a
        // revocation has to keep applying to somebody whose levels grant nothing anyway,
        // and a grant to them is already dead because the merge below reaches nothing.
        List<PermissionOverride> overrides = !grants ? [] : await dbContext.PermissionOverrides
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(entry => entry.UserId == userId && entry.TenantId == tenantId)
            .ToListAsync(cancellationToken);

        if (held.Count == 0)
        {
            // Not a denial: AccessDecision still applies the self-service floor, so
            // someone with nothing assigned reaches their own record.
            return new ResolvedPermissions
            {
                IsOwner = isOwner,
                Permissions = PermissionOverrides.Apply(
                    AccessLevelPermissions.Nothing, overrides, timeProvider.GetUtcNow()),
                LevelNames = [],
            };
        }

        return new ResolvedPermissions
        {
            IsOwner = isOwner,
            Permissions = PermissionOverrides.Apply(
                AccessLevelPermissions.Merge(held.Select(level =>
                    new AccessLevelPermissions
                    {
                        Modules = level.Permissions,
                        Scope = level.Scope,
                    })),
                overrides,
                timeProvider.GetUtcNow()),
            LevelNames = [.. held.Select(level => level.Name).Order(StringComparer.Ordinal)],
        };
    }

    // Keyed on the company as well as the account, which it has to be now that one
    // account can hold different levels at several.
    //
    // Without the tenant here, a person signed in at one company would be served the
    // permissions cached for another — for up to a minute, silently, and in whichever
    // direction the first request happened to go. Two correct queries behind one wrong
    // cache key is still wrong.
    private static string Key(Guid userId, Guid? tenantId) =>
        $"motee.permissions.{userId:N}.{tenantId:N}";
}
