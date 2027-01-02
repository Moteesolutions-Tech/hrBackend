using Microsoft.EntityFrameworkCore;
using Motee.Application.Tenancy;
using Motee.Domain.Authorization;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Common;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Authorization;

// Who can act on a module right now.
//
// The question a notice has to answer before it can be addressed to anybody. "Tell HR
// when a ticket is raised" is not a question the permission model can answer as a role —
// a company that sends its IT tickets to an IT administrator has said so by granting
// workspace.helpdesk, and a notice keyed on the seeded HR levels would miss them and
// reach two people who hold the module read-only instead.
//
// So it is asked as the product asks every other access question: which levels grant
// this module and this action, and who holds those levels. An action rather than just a
// module, because holding a queue read-only is not being on it — an Auditor holds
// workspace.helpdesk and should not be paged by every ticket.
//
// Three things make this different from the access check on a request:
//
//   * it runs for somebody who is not the caller, so there is no resolved-permissions
//     cache to read and the levels are materialised here;
//   * it ignores scope. Scope narrows which records a person may see, and every
//     recipient here is being told about one named record that is already theirs to
//     handle. Narrowing by department would silence the company-wide HR team on a
//     ticket raised in a department they are not scoped to, which is the opposite of
//     what a queue means;
//   * it includes the account owner. Since the owner separation the owner holds no
//     access level at all, so a query over levels alone would leave a young company's
//     help desk notifying nobody — the owner is frequently the only agent there is.
//
// Note that ExpirySweepJob asks a near-identical question in the API layer, against
// View, without the leaver filter and without overrides. That copy predates this one and
// is deliberately left alone here: folding it in changes who hears about expiring
// contracts, which is its own change to make and to test.
internal sealed class ModuleAudience(
    MoteeDbContext dbContext,
    ICurrentTenant currentTenant,
    TimeProvider timeProvider)
{
    public async Task<IReadOnlyList<Guid>> ForAsync(
        string module,
        PermissionAction action,
        CancellationToken cancellationToken = default)
    {
        if (currentTenant.TenantId is not Guid tenantId)
        {
            return [];
        }

        HashSet<Guid> audience = [.. await HoldersAsync(module, action, cancellationToken)];

        audience.UnionWith(await OwnersAsync(tenantId, cancellationToken));

        // Grants and revocations on top of the levels, exactly as the request-time check
        // applies them. An exception somebody was deliberately given is the clearest
        // possible statement that they are on this queue, and a revocation is the
        // clearest that they are not.
        (IReadOnlyList<Guid> granted, IReadOnlyList<Guid> revoked) =
            await OverridesAsync(tenantId, module, action, cancellationToken);

        audience.UnionWith(granted);
        audience.ExceptWith(revoked);

        return [.. audience];
    }

    // Whoever holds a level that opens this module for this action.
    //
    // Permissions are jsonb behind a value converter, so the module check cannot be
    // expressed in SQL. A company has a handful of levels, so they are materialised and
    // filtered in memory — the same bargain ExpirySweepJob strikes.
    //
    // Actions are compared directly rather than expanded, because ActionDependencies
    // expands them when the level is saved: a level granting Edit already carries View
    // in the stored row.
    private async Task<List<Guid>> HoldersAsync(
        string module,
        PermissionAction action,
        CancellationToken cancellationToken)
    {
        List<AccessLevel> levels = await dbContext.AccessLevels
            .AsNoTracking()
            .Where(level => level.Status == AccessLevelStatus.Active)
            .ToListAsync(cancellationToken);

        List<Guid> granting =
        [
            .. levels
                .Where(level => level.Permissions.Any(permission =>
                    permission.Access
                    && string.Equals(
                        permission.Module, module, StringComparison.OrdinalIgnoreCase)
                    && permission.Actions.Contains(action)))
                .Select(level => level.Id),
        ];

        List<Guid> holders = [];

        // Through AccessLevelHolders rather than over the assignments directly, so
        // somebody who has left does not keep getting paged by a queue they are no
        // longer on. It is the same query the approvals and workflow engines use to
        // decide who can act, and being told to act is the other half of that.
        foreach (Guid levelId in granting)
        {
            holders.AddRange(
                await AccessLevelHolders.UserIds(dbContext, levelId)
                    .ToListAsync(cancellationToken));
        }

        return holders;
    }

    private async Task<List<Guid>> OwnersAsync(
        Guid tenantId,
        CancellationToken cancellationToken) =>
        await dbContext.TenantMemberships
            .AsNoTracking()
            .Where(membership => membership.TenantId == tenantId
                && membership.IsOwner
                && membership.Status == MembershipStatus.Active)
            .Select(membership => membership.UserId)
            .ToListAsync(cancellationToken);

    private async Task<(IReadOnlyList<Guid> Granted, IReadOnlyList<Guid> Revoked)> OverridesAsync(
        Guid tenantId,
        string module,
        PermissionAction action,
        CancellationToken cancellationToken)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();

        List<PermissionOverride> rows = await dbContext.PermissionOverrides
            .AsNoTracking()
            .Where(row => row.TenantId == tenantId
                && row.Module == module
                && row.Action == action)
            .ToListAsync(cancellationToken);

        // Expiry is read here rather than in the query because PermissionOverride.Applies
        // is the one place that decides what an expiry means, and a second copy of
        // "> now" in SQL is how the two start disagreeing about the boundary.
        List<PermissionOverride> live = [.. rows.Where(row => row.Applies(now))];

        return (
            [.. live
                .Where(row => row.Effect == OverrideEffect.Granted)
                .Select(row => row.UserId)],
            [.. live
                .Where(row => row.Effect == OverrideEffect.Revoked)
                .Select(row => row.UserId)]);
    }
}
