using Motee.Domain.Authorization;

namespace Motee.Tests.Authorization;

// C3 — one person's permissions, adjusted on top of the levels they hold.
//
// The merge rules are the whole feature. An override that silently does nothing, or
// that leaves somebody able to edit a record they cannot see, is worse than no
// override: it reads as a control on the screen and is not one.
public class PermissionOverrideTests
{
    private static readonly DateTimeOffset Now =
        new(2026, 6, 30, 9, 0, 0, TimeSpan.Zero);

    private const string Reports = "operations.reports";
    private const string Employees = "organization.employees";

    // ── granting ────────────────────────────────────────────────────────────

    [Fact]
    public void NoOverridesLeaveTheLevelsExactlyAsTheyWere()
    {
        AccessLevelPermissions levels = Level(Reports, PermissionAction.View);

        Assert.Equal(levels, PermissionOverrides.Apply(levels, [], Now));
    }

    [Fact]
    public void AGrantedActionIsAddedToAModuleTheLevelAlreadyOpens()
    {
        AccessLevelPermissions merged = PermissionOverrides.Apply(
            Level(Reports, PermissionAction.View),
            [Granted(Reports, PermissionAction.Export)],
            Now);

        Assert.Equal(
            [PermissionAction.View, PermissionAction.Export],
            Actions(merged, Reports).Order());
    }

    // A module nobody's level mentions. Without this the only overrides that could do
    // anything would be ones adjusting access somebody already had.
    [Fact]
    public void AGrantedActionOpensAModuleNoLevelMentions()
    {
        AccessLevelPermissions merged = PermissionOverrides.Apply(
            Level(Reports, PermissionAction.View),
            [Granted(Employees, PermissionAction.View)],
            Now);

        Assert.Equal([PermissionAction.View], Actions(merged, Employees));
    }

    // The mirror of ActionDependencies.Expand, and for its reason: an approver who
    // cannot see the queue has nothing to approve, and would stare at an empty screen
    // with no rule to point at.
    [Fact]
    public void GrantingAnActionGrantsWhatItRestsOn()
    {
        AccessLevelPermissions merged = PermissionOverrides.Apply(
            AccessLevelPermissions.Nothing with { Scope = DataScope.Everything },
            [Granted(Reports, PermissionAction.Approve)],
            Now);

        Assert.Equal(
            [PermissionAction.View, PermissionAction.Approve],
            Actions(merged, Reports).Order());
    }

    [Fact]
    public void GrantingAdministerReachesThroughEditToView()
    {
        AccessLevelPermissions merged = PermissionOverrides.Apply(
            AccessLevelPermissions.Nothing with { Scope = DataScope.Everything },
            [Granted(Reports, PermissionAction.Administer)],
            Now);

        Assert.Equal(
            [PermissionAction.View, PermissionAction.Edit, PermissionAction.Administer],
            Actions(merged, Reports).Order());
    }

    // ── revoking ────────────────────────────────────────────────────────────

    [Fact]
    public void ARevokedActionIsTakenAwayFromWhatTheLevelGranted()
    {
        AccessLevelPermissions merged = PermissionOverrides.Apply(
            Level(Reports, PermissionAction.View, PermissionAction.Export),
            [Revoked(Reports, PermissionAction.Export)],
            Now);

        Assert.Equal([PermissionAction.View], Actions(merged, Reports));
    }

    // Revoking View has to take everything resting on it, or the person is left able
    // to edit a record they may not read — which PermissionEvaluator would honour,
    // because it checks the action and not its dependencies.
    [Fact]
    public void RevokingViewTakesEverythingThatRestsOnItToo()
    {
        AccessLevelPermissions merged = PermissionOverrides.Apply(
            Level(
                Reports,
                PermissionAction.View,
                PermissionAction.Edit,
                PermissionAction.Export,
                PermissionAction.Approve),
            [Revoked(Reports, PermissionAction.View)],
            Now);

        Assert.Empty(Actions(merged, Reports));
    }

    [Fact]
    public void RevokingEditTakesAdministerWithIt()
    {
        AccessLevelPermissions merged = PermissionOverrides.Apply(
            Level(Reports, PermissionAction.View, PermissionAction.Edit, PermissionAction.Administer),
            [Revoked(Reports, PermissionAction.Edit)],
            Now);

        Assert.Equal([PermissionAction.View], Actions(merged, Reports));
    }

    // A module stripped of everything is a module that is shut, not one that is open
    // with nothing in it.
    [Fact]
    public void AModuleLeftWithNothingIsClosed()
    {
        AccessLevelPermissions merged = PermissionOverrides.Apply(
            Level(Reports, PermissionAction.View),
            [Revoked(Reports, PermissionAction.View)],
            Now);

        Assert.Equal(
            DataScope.Nothing.Kind,
            PermissionEvaluator.ScopeFor(merged, Reports, PermissionAction.View).Kind);
    }

    // Revoking something the level never granted is not an error. HR ticking "revoked"
    // on a cell that was already empty is stating an intention, and the screen should
    // be able to save it.
    [Fact]
    public void RevokingSomethingNobodyHadChangesNothing()
    {
        AccessLevelPermissions levels = Level(Reports, PermissionAction.View);

        AccessLevelPermissions merged = PermissionOverrides.Apply(
            levels, [Revoked(Employees, PermissionAction.Delete)], Now);

        Assert.Equal([PermissionAction.View], Actions(merged, Reports));
        Assert.Empty(Actions(merged, Employees));
    }

    // ── grant against revoke ────────────────────────────────────────────────

    // One row per cell makes this unreachable through the API, but the function has to
    // be total — and when it is asked, the safe answer is the restrictive one.
    [Fact]
    public void RevokingBeatsGrantingOnTheSameAction()
    {
        AccessLevelPermissions merged = PermissionOverrides.Apply(
            AccessLevelPermissions.Nothing with { Scope = DataScope.Everything },
            [Granted(Reports, PermissionAction.Export), Revoked(Reports, PermissionAction.Export)],
            Now);

        Assert.Empty(Actions(merged, Reports));
    }

    // Revoking View after granting Export in the same save leaves nothing, because the
    // revocation cascades over the grant rather than being applied before it.
    [Fact]
    public void ARevocationCascadesOverAGrantMadeInTheSameBreath()
    {
        AccessLevelPermissions merged = PermissionOverrides.Apply(
            Level(Reports, PermissionAction.View),
            [Granted(Reports, PermissionAction.Export), Revoked(Reports, PermissionAction.View)],
            Now);

        Assert.Empty(Actions(merged, Reports));
    }

    // ── expiry ──────────────────────────────────────────────────────────────

    [Fact]
    public void AnOverrideWithNoExpiryKeepsApplying()
    {
        AccessLevelPermissions merged = PermissionOverrides.Apply(
            Level(Reports, PermissionAction.View),
            [Granted(Reports, PermissionAction.Export)],
            Now.AddYears(5));

        Assert.Contains(PermissionAction.Export, Actions(merged, Reports));
    }

    [Fact]
    public void AnExpiredGrantStopsGranting()
    {
        AccessLevelPermissions merged = PermissionOverrides.Apply(
            Level(Reports, PermissionAction.View),
            [Granted(Reports, PermissionAction.Export, Now.AddDays(1))],
            Now.AddDays(2));

        Assert.Equal([PermissionAction.View], Actions(merged, Reports));
    }

    // An expiry that has passed hands the action back to the level rather than leaving
    // it revoked. A revocation that outlived its own end date would be a permanent one
    // wearing a date.
    [Fact]
    public void AnExpiredRevocationGivesTheActionBack()
    {
        AccessLevelPermissions merged = PermissionOverrides.Apply(
            Level(Reports, PermissionAction.View, PermissionAction.Export),
            [Revoked(Reports, PermissionAction.Export, Now.AddDays(1))],
            Now.AddDays(2));

        Assert.Contains(PermissionAction.Export, Actions(merged, Reports));
    }

    [Fact]
    public void AnOverrideExpiringLaterTodayStillApplies()
    {
        AccessLevelPermissions merged = PermissionOverrides.Apply(
            Level(Reports, PermissionAction.View),
            [Granted(Reports, PermissionAction.Export, Now.AddHours(1))],
            Now);

        Assert.Contains(PermissionAction.Export, Actions(merged, Reports));
    }

    // ── scope ───────────────────────────────────────────────────────────────

    // An override changes what somebody may do, never whose records they may do it to.
    // Widening reach is what an access level is for, and a per-person exception that
    // could do it quietly is how "let them export this one report" becomes the whole
    // company's salaries.
    [Fact]
    public void AnOverrideNeverWidensWhoseRecordsAreReached()
    {
        DataScope department = DataScope.Departments([Guid.NewGuid()]);

        AccessLevelPermissions merged = PermissionOverrides.Apply(
            Level(Reports, PermissionAction.View) with { Scope = department },
            [Granted(Employees, PermissionAction.Export)],
            Now);

        Assert.Equal(department, merged.Scope);

        Assert.Equal(
            DataScopeKind.Department,
            PermissionEvaluator.ScopeFor(merged, Employees, PermissionAction.Export).Kind);
    }

    // ── what may be saved ───────────────────────────────────────────────────

    [Fact]
    public void AModuleTheCatalogueDoesNotHoldIsRefused()
    {
        Assert.Equal(
            PermissionOverrideRefusal.UnknownModule,
            PermissionOverrides.Check("operations.not-a-module", "Covering the audit.", null, Now));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void AnOverrideWithoutAReasonIsRefused(string reason)
    {
        Assert.Equal(
            PermissionOverrideRefusal.ReasonRequired,
            PermissionOverrides.Check(Reports, reason, null, Now));
    }

    [Fact]
    public void AReasonLongerThanTheColumnIsRefused()
    {
        Assert.Equal(
            PermissionOverrideRefusal.ReasonTooLong,
            PermissionOverrides.Check(
                Reports, new string('x', PermissionOverrides.LongestReason + 1), null, Now));
    }

    // An expiry in the past is an override that has never applied — saved, listed, and
    // doing nothing, which is the silent-control failure this feature cannot afford.
    [Fact]
    public void AnExpiryAlreadyPastIsRefused()
    {
        Assert.Equal(
            PermissionOverrideRefusal.ExpiryInThePast,
            PermissionOverrides.Check(Reports, "Covering the audit.", Now.AddDays(-1), Now));
    }

    [Fact]
    public void AnOverrideThatNamesAModuleAndSaysWhyIsAccepted()
    {
        Assert.Equal(
            PermissionOverrideRefusal.None,
            PermissionOverrides.Check(Reports, "Covering the audit.", Now.AddMonths(3), Now));
    }

    // ── helpers ─────────────────────────────────────────────────────────────

    private static AccessLevelPermissions Level(string module, params PermissionAction[] actions) =>
        new()
        {
            Modules =
            [
                new ModulePermission
                {
                    Module = module,
                    Access = true,
                    Actions = ActionDependencies.Expand(actions),
                },
            ],
            Scope = DataScope.Everything,
        };

    private static PermissionOverride Granted(
        string module, PermissionAction action, DateTimeOffset? expiresAt = null) =>
        Override(module, action, OverrideEffect.Granted, expiresAt);

    private static PermissionOverride Revoked(
        string module, PermissionAction action, DateTimeOffset? expiresAt = null) =>
        Override(module, action, OverrideEffect.Revoked, expiresAt);

    private static PermissionOverride Override(
        string module,
        PermissionAction action,
        OverrideEffect effect,
        DateTimeOffset? expiresAt) =>
        new()
        {
            Module = module,
            Action = action,
            Effect = effect,
            Reason = "Covering the audit.",
            ExpiresAt = expiresAt,
            SetAt = Now,
        };

    private static IReadOnlyList<PermissionAction> Actions(
        AccessLevelPermissions permissions, string module) =>
        permissions.Modules
            .FirstOrDefault(entry =>
                entry.Access
                && string.Equals(entry.Module, module, StringComparison.OrdinalIgnoreCase))
            ?.Actions.ToList()
        ?? [];
}
