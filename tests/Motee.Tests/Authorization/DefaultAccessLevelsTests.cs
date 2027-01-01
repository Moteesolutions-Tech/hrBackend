using Motee.Domain.Authorization;
using Motee.Domain.Identity;

namespace Motee.Tests.Authorization;

// Guards the port of permissions/seeds.ts. If the frontend matrix changes and this
// is not regenerated, the API and the UI disagree about who can do what — and the
// API is the one that decides.
public class DefaultAccessLevelsTests
{
    [Fact]
    public void CoversEveryModuleInTheCatalogue()
    {
        // A literal count, so adding a module to the catalogue makes somebody look
        // here rather than silently shipping one no role can reach.
        //
        // 51 to 54: occupational health and shifts, which had no key at all, and
        // workforce-lens, whose screen existed with no way to grant it.
        //
        // 55: employee.pay, which has no screen of its own. Pay figures used to ride on
        // operations.contracts, so every HR Manager who could file a contract could read
        // the whole company's salaries off the reports screen.
        Assert.Equal(55, ModuleCatalogue.All.Count);

        // The check that actually matters: a module with no entry here is one the
        // permission handler denies to everybody except the owner, which presents
        // as "the screen is broken for all our staff" rather than as a missing line.
        Assert.Equal(ModuleCatalogue.All.Count, ModuleCatalogue.AccessByModule.Count);
        Assert.DoesNotContain(
            ModuleCatalogue.All, module => !ModuleCatalogue.AccessByModule.ContainsKey(module));
    }

    [Fact]
    public void DefinesOneLevelPerRole()
    {
        Assert.Equal(Roles.All.Count, DefaultAccessLevels.All.Count);

        Assert.Equal(
            Roles.All.OrderBy(role => role),
            DefaultAccessLevels.All.Select(level => level.Role).OrderBy(role => role));
    }

    [Fact]
    public void SuperAdminReachesEveryModuleWithEveryAction()
    {
        IReadOnlyList<ModulePermission> permissions =
            DefaultAccessLevels.PermissionsFor(Role.SuperAdmin);

        Assert.All(permissions, permission =>
        {
            Assert.True(permission.Access, permission.Module);

            // Every action there is, counted off the enum rather than written down:
            // Administer was added to the set and this test was the only thing holding
            // the old figure, which is exactly the drift it exists to catch.
            Assert.Equal(
                Enum.GetValues<PermissionAction>().Length, permission.Actions.Count);
        });
    }

    // Nine endpoints are gated on Administer — the sickness and workforce-risk
    // decisions, access levels, and finishing an exit. Until it was in this set no
    // seeded level held it, so all nine were the account owner's alone and every HR
    // Admin saw a refusal on a button their own screen offered them.
    [Fact]
    public void HrAdminMayAdministerTheModulesItHolds()
    {
        Assert.All(
            DefaultAccessLevels.PermissionsFor(Role.HrAdmin).Where(level => level.Access),
            permission => Assert.Contains(PermissionAction.Administer, permission.Actions));
    }

    [Fact]
    public void ReadOnlyGetsViewAndNothingElse()
    {
        IReadOnlyList<ModulePermission> permissions =
            DefaultAccessLevels.PermissionsFor(Role.ReadOnly);

        Assert.All(permissions.Where(permission => permission.Access), permission =>
            Assert.Equal([PermissionAction.View], permission.Actions));
    }

    // A revoked module must not carry actions, or PermissionEvaluator's access flag
    // would be the only thing standing between a user and the operation.
    [Fact]
    public void ARevokedModuleCarriesNoActions()
    {
        foreach (AccessLevelDefinition level in DefaultAccessLevels.All)
        {
            Assert.All(
                level.Permissions.Where(permission => !permission.Access),
                permission => Assert.Empty(permission.Actions));
        }
    }

    [Theory]
    [InlineData("employee.medical", Role.HrAdmin, true)]
    [InlineData("employee.medical", Role.HrManager, false)]
    [InlineData("employee.medical", Role.LineManager, false)]
    [InlineData("employee.disciplinary", Role.LineManager, false)]
    public void SensitiveEmployeeSectionsStayWithHrAdmin(string module, Role role, bool expected)
    {
        Assert.Equal(expected, HasAccess(role, module));
    }

    // Who may read the whole company's pay.
    //
    // Finance by its own description — "payroll, benefits, compensation and finance-side
    // reporting" — and Executive, because the payroll cost of a department is an
    // executive figure. Auditor, because a pay-equity audit is the question this answers,
    // and an auditor cannot change anything.
    //
    // Not HR Manager, which is the whole point of the key. An HR Manager runs day-to-day
    // people operations and holds contracts organisation-wide, and while pay rode on
    // operations.contracts that gave them everybody's salary as a side effect. Not
    // Read-only either, which held contracts for the same reason and is reference access
    // rather than compensation.
    [Theory]
    [InlineData(Role.SuperAdmin, true)]
    [InlineData(Role.HrAdmin, true)]
    [InlineData(Role.Finance, true)]
    [InlineData(Role.Executive, true)]
    [InlineData(Role.Auditor, true)]
    [InlineData(Role.HrManager, false)]
    [InlineData(Role.LineManager, false)]
    [InlineData(Role.Recruiter, false)]
    [InlineData(Role.ItAdmin, false)]
    [InlineData(Role.ReadOnly, false)]
    public void PayIsNarrowerThanContracts(Role role, bool expected) =>
        Assert.Equal(expected, HasAccess(role, "employee.pay"));

    // The case the key exists for, stated on its own. HR Manager and Read-only both hold
    // contracts organisation-wide and neither holds pay — so while the two were one key,
    // being able to file somebody's contract carried reading everybody's salary, and
    // view-only reference access carried it too.
    [Theory]
    [InlineData(Role.HrManager)]
    [InlineData(Role.ReadOnly)]
    public void ARoleThatHoldsContractsNeedNotHoldPay(Role role)
    {
        Assert.True(HasAccess(role, "operations.contracts"));
        Assert.False(HasAccess(role, "employee.pay"));
    }

    [Theory]
    [InlineData(Role.SuperAdmin, true)]
    [InlineData(Role.HrAdmin, true)]
    [InlineData(Role.ItAdmin, true)]
    [InlineData(Role.HrManager, false)]
    [InlineData(Role.Auditor, false)]
    public void SettingsIsAdminOnly(Role role, bool expected)
    {
        Assert.Equal(expected, HasAccess(role, "admin.settings"));
    }

    // The Read-only description promises "no Audit Trail or Settings".
    [Fact]
    public void ReadOnlyIsKeptOutOfAuditTrailAndSettings()
    {
        Assert.False(HasAccess(Role.ReadOnly, "admin.audit-trail"));
        Assert.False(HasAccess(Role.ReadOnly, "admin.settings"));
    }

    [Fact]
    public void AuditorSeesTheAuditTrailButCannotChangeAnything()
    {
        Assert.True(HasAccess(Role.Auditor, "admin.audit-trail"));

        Assert.Equal(
            [PermissionAction.View, PermissionAction.Export],
            Permission(Role.Auditor, "admin.audit-trail")!.Actions);
    }

    [Fact]
    public void LineManagerCanApproveLeaveButNotAdministerIt()
    {
        ModulePermission? leave = Permission(Role.LineManager, "time-payroll.leave");

        Assert.NotNull(leave);
        Assert.True(leave.Access);
        Assert.Contains(PermissionAction.Approve, leave.Actions);
        Assert.DoesNotContain(PermissionAction.Delete, leave.Actions);
    }

    // The generated matrix has to satisfy the evaluator that enforces it.
    [Fact]
    public void TheEvaluatorAgreesWithTheGeneratedMatrix()
    {
        AccessLevelPermissions hrAdmin = AccessLevels.For(Role.HrAdmin);
        AccessLevelPermissions readOnly = AccessLevels.For(Role.ReadOnly);

        Assert.NotEqual(PermissionScope.None, ScopeBreadth(hrAdmin, "organization.employees", PermissionAction.Delete));
        Assert.Equal(PermissionScope.None, ScopeBreadth(readOnly, "organization.employees", PermissionAction.Delete));
        Assert.NotEqual(PermissionScope.None, ScopeBreadth(readOnly, "organization.employees", PermissionAction.View));
    }

    private static PermissionScope ScopeBreadth(
        AccessLevelPermissions? level,
        string module,
        PermissionAction action) =>
        PermissionEvaluator.ScopeFor(level, module, action).Breadth;

    private static ModulePermission? Permission(Role role, string module) =>
        DefaultAccessLevels.PermissionsFor(role)
            .FirstOrDefault(permission => permission.Module == module);

    private static bool HasAccess(Role role, string module) =>
        Permission(role, module)?.Access ?? false;
}
