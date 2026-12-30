using Microsoft.EntityFrameworkCore;
using Motee.Application.Auth;
using Motee.Application.Authorization;
using Motee.Application.Common;
using Motee.Application.Tenancy;
using Motee.Domain.Authorization;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Authorization;

internal sealed class PermissionOverrideService(
    MoteeDbContext dbContext,
    ICurrentTenant currentTenant,
    IRequestContext requestContext,
    IUserPermissions userPermissions,
    TimeProvider timeProvider) : IPermissionOverrideService
{
    public async Task<IReadOnlyList<PermissionOverrideDto>> ForUserAsync(
        Guid userId,
        CancellationToken cancellationToken = default) =>
        await DescribeAsync(
            await dbContext.PermissionOverrides
                .AsNoTracking()
                .Where(entry => entry.UserId == userId)
                .ToListAsync(cancellationToken),
            cancellationToken);

    public async Task<EffectivePermissionsDto?> EffectiveAsync(
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        if (!await MemberAsync(userId, cancellationToken))
        {
            return null;
        }

        ResolvedPermissions held = await userPermissions.ForAsync(userId, cancellationToken);

        return new EffectivePermissionsDto
        {
            UserId = userId,
            Name = await NameAsync(userId, cancellationToken) ?? string.Empty,

            // Already carries the overrides: UserPermissions applies them while
            // resolving, so this is the same answer every endpoint enforces rather than
            // a second computation of it.
            Permissions = held.Permissions.Modules,
            Scope = held.Permissions.Scope,
            AccessLevels = held.LevelNames,
            IsOwner = held.IsOwner,
            Overrides = await ForUserAsync(userId, cancellationToken),
        };
    }

    public async Task<PermissionOverrideResult> SaveAsync(
        Guid userId,
        PermissionOverrideRequest request,
        CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();

        PermissionOverrideRefusal refusal = PermissionOverrides.Check(
            request.Module, request.Reason, request.ExpiresAt, now);

        if (refusal != PermissionOverrideRefusal.None)
        {
            return PermissionOverrideResult.Refused(refusal);
        }

        if (!await MemberAsync(userId, cancellationToken))
        {
            return PermissionOverrideResult.Failed(PermissionOverrideOutcome.UserNotFound);
        }

        ResolvedPermissions held = await userPermissions.ForAsync(userId, cancellationToken);

        // The owner bypasses the permission check entirely — AccessDecision is never
        // consulted for them — so an override against them would sit on the screen
        // looking like a control and do nothing.
        if (held.IsOwner)
        {
            return PermissionOverrideResult.Refused(
                PermissionOverrideRefusal.OwnerCannotBeOverridden);
        }

        List<PermissionOverrideCell> wanted =
        [
            .. request.Cells.Where(cell => cell.Effect is not null),
        ];

        // A grant rides the reach of the levels the person holds. Somebody holding none,
        // or holding one scoped to no departments, reaches nobody — so the grant would
        // be saved, listed, and refuse every request it was meant to allow.
        if (wanted.Any(cell => cell.Effect == OverrideEffect.Granted)
            && held.Permissions.Scope.ReachesNothing)
        {
            return PermissionOverrideResult.Refused(PermissionOverrideRefusal.NoReachToBuildOn);
        }

        // Check has already established the catalogue holds it, so this cannot be null.
        string module = PermissionOverrides.Canonical(request.Module)!;

        // This module's overrides for this person, replaced whole. A cell left out is
        // inherited, which is the only way the screen can clear one.
        List<PermissionOverride> existing = await dbContext.PermissionOverrides
            .Where(entry => entry.UserId == userId && entry.Module == module)
            .ToListAsync(cancellationToken);

        dbContext.PermissionOverrides.RemoveRange(existing);

        string reason = request.Reason.Trim();
        Guid? setBy = Guid.TryParse(requestContext.UserId, out Guid actor) ? actor : null;

        foreach (PermissionOverrideCell cell in wanted)
        {
            dbContext.PermissionOverrides.Add(new PermissionOverride
            {
                Id = Guid.NewGuid(),
                TenantId = currentTenant.TenantId ?? Guid.Empty,
                UserId = userId,
                Module = module,
                Action = cell.Action,
                Effect = cell.Effect!.Value,
                Reason = reason,
                ExpiresAt = request.ExpiresAt,
                SetByUserId = setBy,
                SetAt = now,
            });
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        // Takes effect on the next request rather than within the cache's minute.
        // An access change an administrator has just made and cannot see is one they
        // make again, and the second attempt is the one that goes wrong.
        userPermissions.Forget(userId);

        return PermissionOverrideResult.Ok(await ForUserAsync(userId, cancellationToken));
    }

    public async Task<PermissionOverrideResult> ClearAsync(
        Guid userId,
        string module,
        CancellationToken cancellationToken = default)
    {
        if (PermissionOverrides.Canonical(module) is not string known)
        {
            return PermissionOverrideResult.Refused(PermissionOverrideRefusal.UnknownModule);
        }

        List<PermissionOverride> existing = await dbContext.PermissionOverrides
            .Where(entry => entry.UserId == userId && entry.Module == known)
            .ToListAsync(cancellationToken);

        // Nothing to clear is not a failure. The screen's "back to inherited" button is
        // the same act whether a row was there or not, and reporting an error for the
        // second press would be reporting the state the caller asked for.
        if (existing.Count == 0)
        {
            return PermissionOverrideResult.Ok(
                await ForUserAsync(userId, cancellationToken));
        }

        dbContext.PermissionOverrides.RemoveRange(existing);

        await dbContext.SaveChangesAsync(cancellationToken);

        userPermissions.Forget(userId);

        return PermissionOverrideResult.Ok(await ForUserAsync(userId, cancellationToken));
    }

    // Whether this account belongs to the company in hand. Memberships are read with
    // the tenant applied by hand, as everywhere else that resolves who somebody is.
    private Task<bool> MemberAsync(Guid userId, CancellationToken cancellationToken) =>
        currentTenant.TenantId is Guid tenantId
            ? dbContext.TenantMemberships
                .AsNoTracking()
                .AnyAsync(
                    membership => membership.UserId == userId
                        && membership.TenantId == tenantId,
                    cancellationToken)
            : Task.FromResult(false);

    private async Task<IReadOnlyList<PermissionOverrideDto>> DescribeAsync(
        List<PermissionOverride> overrides,
        CancellationToken cancellationToken)
    {
        if (overrides.Count == 0)
        {
            return [];
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        List<Guid> actors = [.. overrides.Select(entry => entry.SetByUserId).OfType<Guid>().Distinct()];

        Dictionary<Guid, string> names = actors.Count == 0
            ? []
            : await dbContext.Users
                .AsNoTracking()
                .Where(user => actors.Contains(user.Id))
                .ToDictionaryAsync(
                    user => user.Id,
                    user => (user.FirstName + " " + user.LastName).Trim(),
                    cancellationToken);

        return
        [
            .. overrides
                .OrderBy(entry => entry.Module, StringComparer.Ordinal)
                .ThenBy(entry => entry.Action)
                .Select(entry => new PermissionOverrideDto
                {
                    Id = entry.Id,
                    Module = entry.Module,
                    Action = entry.Action,
                    Effect = entry.Effect,
                    Reason = entry.Reason,
                    ExpiresAt = entry.ExpiresAt,
                    SetBy = entry.SetByUserId is Guid actor ? names.GetValueOrDefault(actor) : null,
                    SetAt = entry.SetAt,
                    Applies = entry.Applies(now),
                }),
        ];
    }

    private async Task<string?> NameAsync(Guid userId, CancellationToken cancellationToken) =>
        await dbContext.Users
            .AsNoTracking()
            .Where(user => user.Id == userId)
            .Select(user => (user.FirstName + " " + user.LastName).Trim())
            .FirstOrDefaultAsync(cancellationToken);
}
