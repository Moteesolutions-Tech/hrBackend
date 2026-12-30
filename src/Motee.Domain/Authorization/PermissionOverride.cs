using Motee.Domain.Common;

namespace Motee.Domain.Authorization;

public enum OverrideEffect
{
    // Granted on top of whatever the levels allow.
    Granted,

    // Taken away, whatever the levels allow. Beats a grant.
    Revoked,
}

// One person's permissions, adjusted on top of the levels they hold.
//
// A row per person, module and action, so a cell has exactly one answer rather than a
// list of them to arbitrate. "Inherited" is the absence of a row, deliberately: a
// stored third state would mean two ways to say the same thing, and the one nobody
// writes is the one that eventually disagrees.
//
// An exception to somebody's standing access is the kind of thing that outlives the
// reason for it, which is why the reason is required and the expiry is offered. An
// override nobody can account for six months later is how a temporary grant becomes a
// permanent one.
public class PermissionOverride : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    // The account, not the employee. Permissions are held by whoever signs in, and
    // somebody can be an employee here with no account at all.
    public Guid UserId { get; set; }

    public required string Module { get; set; }

    public PermissionAction Action { get; set; }

    public OverrideEffect Effect { get; set; }

    public required string Reason { get; set; }

    // Null means until somebody removes it.
    public DateTimeOffset? ExpiresAt { get; set; }

    public Guid? SetByUserId { get; set; }

    public DateTimeOffset SetAt { get; set; }

    // Expiry is read as a moment, not a day: an override that ends "on the 31st" ends
    // at the instant it was given, which is what the saved value already says.
    public bool Applies(DateTimeOffset asOf) => ExpiresAt is null || ExpiresAt > asOf;
}

public enum PermissionOverrideRefusal
{
    None,

    // A module id the catalogue does not hold. Usually a stale client, and storing it
    // would leave an override nothing can ever evaluate.
    UnknownModule,

    // The point of the feature. An exception to somebody's standing access that nobody
    // wrote down is one nobody can account for later.
    ReasonRequired,

    ReasonTooLong,

    // An override that has already ended has never applied. Saved, listed on the
    // screen, and doing nothing — the silent-control failure this feature exists to
    // avoid rather than create.
    ExpiryInThePast,

    // Nothing to be on top of. An override rides the reach of the levels the person
    // holds, so granting an action to somebody whose levels reach nobody — because they
    // hold none, or hold one scoped to no departments — grants something dead.
    NoReachToBuildOn,

    // The owner bypasses every permission check there is, so an override against them
    // would be a control that does nothing.
    OwnerCannotBeOverridden,
}

public static class PermissionOverrides
{
    public const int LongestReason = 500;

    // The catalogue's own spelling of a module id, or null if it holds no such module.
    //
    // Stored canonical so the unique index means what it says and the query that reads
    // a module's overrides is an exact match. Without this, "Admin.Access-Levels" and
    // "admin.access-levels" are two rows for one cell, and finding both needs a
    // case-insensitive comparison the database cannot use an index for.
    public static string? Canonical(string? module) =>
        module is null
            ? null
            : ModuleCatalogue.All.FirstOrDefault(known =>
                string.Equals(known, module, StringComparison.OrdinalIgnoreCase));

    public static PermissionOverrideRefusal Check(
        string module,
        string? reason,
        DateTimeOffset? expiresAt,
        DateTimeOffset now)
    {
        if (Canonical(module) is null)
        {
            return PermissionOverrideRefusal.UnknownModule;
        }

        if (string.IsNullOrWhiteSpace(reason))
        {
            return PermissionOverrideRefusal.ReasonRequired;
        }

        if (reason.Trim().Length > LongestReason)
        {
            return PermissionOverrideRefusal.ReasonTooLong;
        }

        return expiresAt is DateTimeOffset ends && ends <= now
            ? PermissionOverrideRefusal.ExpiryInThePast
            : PermissionOverrideRefusal.None;
    }

    // What the person may actually do: the merged levels, then the overrides.
    //
    // Grants first, revocations second, and each one cascading through
    // ActionDependencies in its own direction. Granting Approve pulls View in, because
    // an approver who cannot open the queue has nothing to approve; revoking View
    // pushes Edit, Delete, Export, Approve and Administer out, because the evaluator
    // checks the action and not what it rests on — so leaving Edit behind would leave
    // somebody able to change a record they may not read.
    //
    // The scope is the levels' scope, untouched. An override says what somebody may
    // do, never whose records they may do it to: widening reach is what an access level
    // is for, and a per-person exception able to do it quietly is how "let them export
    // this one report" ends in the whole company's salaries.
    public static AccessLevelPermissions Apply(
        AccessLevelPermissions levels,
        IEnumerable<PermissionOverride> overrides,
        DateTimeOffset asOf)
    {
        List<PermissionOverride> live = [.. overrides.Where(entry => entry.Applies(asOf))];

        if (live.Count == 0)
        {
            return levels;
        }

        Dictionary<string, HashSet<PermissionAction>> allowed = levels.Modules
            .Where(module => module.Access)
            .ToDictionary(
                module => module.Module,
                module => new HashSet<PermissionAction>(module.Actions),
                StringComparer.OrdinalIgnoreCase);

        // A cell that is revoked discards its grant outright rather than having the
        // grant applied and then partly undone. Granting Export pulls View in as
        // scaffolding; removing Export afterwards would leave that View standing, and
        // the person would end up able to read a module nobody granted them — a widening
        // produced by two overrides that cancel.
        HashSet<(string Module, PermissionAction Action)> struckOut =
        [
            .. live
                .Where(entry => entry.Effect == OverrideEffect.Revoked)
                .Select(entry => (entry.Module.ToUpperInvariant(), entry.Action)),
        ];

        foreach (PermissionOverride granted in live.Where(entry =>
            entry.Effect == OverrideEffect.Granted
            && !struckOut.Contains((entry.Module.ToUpperInvariant(), entry.Action))))
        {
            if (!allowed.TryGetValue(granted.Module, out HashSet<PermissionAction>? actions))
            {
                actions = [];
                allowed[granted.Module] = actions;
            }

            actions.UnionWith(ActionDependencies.Expand([granted.Action]));
        }

        foreach (PermissionOverride revoked in live.Where(e => e.Effect == OverrideEffect.Revoked))
        {
            if (!allowed.TryGetValue(revoked.Module, out HashSet<PermissionAction>? actions))
            {
                continue;
            }

            actions.Remove(revoked.Action);

            foreach (PermissionAction dependent in Dependents(revoked.Action))
            {
                actions.Remove(dependent);
            }
        }

        return levels with
        {
            Modules =
            [
                .. allowed
                    .Where(entry => entry.Value.Count > 0)
                    .OrderBy(entry => entry.Key, StringComparer.Ordinal)
                    .Select(entry => new ModulePermission
                    {
                        Module = entry.Key,
                        Access = true,
                        Actions = [.. entry.Value.Order()],
                    }),
            ],
        };
    }

    // Everything that stops working when this action goes, transitively. Administer
    // rests on Edit, which rests on View, so removing View has to reach Administer
    // through Edit rather than stopping one short.
    private static HashSet<PermissionAction> Dependents(PermissionAction action)
    {
        HashSet<PermissionAction> falling = [];
        Queue<PermissionAction> pending = new([action]);

        while (pending.Count > 0)
        {
            foreach (PermissionAction dependent in ActionDependencies.DependentsOf(pending.Dequeue()))
            {
                if (falling.Add(dependent))
                {
                    pending.Enqueue(dependent);
                }
            }
        }

        return falling;
    }
}
