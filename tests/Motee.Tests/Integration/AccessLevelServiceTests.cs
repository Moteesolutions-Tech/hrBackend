using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Approvals;
using Motee.Application.Auth;
using Motee.Application.Authorization;
using Motee.Domain.Approvals;
using Motee.Domain.Authorization;
using Motee.Domain.Common;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Identity;
using Motee.Infrastructure.Persistence;

namespace Motee.Tests.Integration;

[Collection(PostgresCollection.Name)]
public class AccessLevelServiceTests(PostgresFixture fixture)
{
    private const string Employees = "organization.employees";

    // Kept, so a test that has to reach past the service — switching a chain off, which
    // nothing exposes — can open a context scoped to the same company.
    private Guid _tenantId;

    private async Task<(Guid UserId, ServiceProvider Provider)> ArrangeAsync()
    {
        await fixture.ResetAsync();

        Guid tenantId = Guid.NewGuid();
        Guid userId = Guid.NewGuid();

        _tenantId = tenantId;

        await using (MoteeDbContext seed = fixture.CreateContext())
        {
            seed.Tenants.Add(new Tenant
            {
                Id = tenantId,
                Name = "Acme",
                Slug = $"acme-{tenantId:N}",
                CountryCode = CountryCode.Nigeria,
            });

            seed.Users.Add(new ApplicationUser
            {
                Id = userId,
                FirstName = "Ada",
                LastName = "Okafor",
                Email = "ada@acme.com",
                UserName = "ada@acme.com",
                NormalizedEmail = "ADA@ACME.COM",
                CreatedAt = DateTimeOffset.UtcNow,
            });

            // Ties this account to the company: ICurrentEmployee reads the membership.
            seed.TenantMemberships.Add(new Motee.Domain.Tenants.TenantMembership
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                TenantId = tenantId,
                Status = Motee.Domain.Tenants.MembershipStatus.Active,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            await seed.SaveChangesAsync();
        }

        ServiceProvider provider = fixture.BuildProvider();
        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = tenantId;

        return (userId, provider);
    }

    private static IAccessLevelService Levels(ServiceProvider provider) =>
        provider.CreateScope().ServiceProvider.GetRequiredService<IAccessLevelService>();

    private static AccessLevelRequest Request(
        string name = "Payroll Clerk",
        params PermissionAction[] actions) => new()
    {
        Name = name,
        Scope = DataScope.Everything,
        Permissions =
        [
            new ModulePermission
            {
                Module = Employees,
                Access = true,
                Actions = actions.Length > 0 ? actions : [PermissionAction.View],
            },
        ],
    };

    // A level live the moment it is created is how someone is handed payroll access
    // by accident, five clicks in.
    [SkippableFact]
    public async Task ANewLevelStartsAsDraft()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        AccessLevelResult created = await Levels(owned).CreateAsync(Request());

        Assert.True(created.Succeeded, created.Outcome.ToString());
        Assert.Equal(AccessLevelStatus.Draft, created.AccessLevel!.Status);
        Assert.Equal(AccessLevelKind.Custom, created.AccessLevel.Kind);
    }

    // Stored expanded, so the row explains its own grants. An audit reading "approve"
    // without "view" has no way to know the evaluator supplies it.
    [SkippableFact]
    public async Task DependenciesAreStoredNotInferred()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        AccessLevelResult created = await Levels(owned)
            .CreateAsync(Request(actions: PermissionAction.Administer));

        IReadOnlyCollection<PermissionAction> actions =
            created.AccessLevel!.Permissions.Single().Actions;

        Assert.Contains(PermissionAction.View, actions);
        Assert.Contains(PermissionAction.Edit, actions);
    }

    [SkippableFact]
    public async Task TwoLevelsCannotShareAName()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        await Levels(owned).CreateAsync(Request("HR Manager"));

        Assert.Equal(
            AccessLevelOutcome.DuplicateName,
            (await Levels(owned).CreateAsync(Request("hr manager"))).Outcome);
    }

    // A module the catalogue does not contain can never be evaluated, so storing it
    // would be a permission that silently does nothing for ever.
    [SkippableFact]
    public async Task AnUnknownModuleIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        AccessLevelRequest bad = Request() with
        {
            Permissions =
            [
                new ModulePermission
                {
                    Module = "not.a.module",
                    Access = true,
                    Actions = [PermissionAction.View],
                },
            ],
        };

        Assert.Equal(AccessLevelOutcome.UnknownModule, (await Levels(owned).CreateAsync(bad)).Outcome);
    }

    // Draft is unfinished. Handing it to someone would grant nothing while looking
    // like it had worked.
    [SkippableFact]
    public async Task ADraftLevelCannotBeAssigned()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (Guid userId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid levelId = (await Levels(owned).CreateAsync(Request())).AccessLevel!.Id;

        Assert.Equal(
            AccessLevelOutcome.NotAssignable,
            (await Levels(owned).AssignAsync(userId, levelId)).Outcome);
    }

    [SkippableFact]
    public async Task AnActivatedLevelCanBeAssignedAndTakesEffectAtOnce()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (Guid userId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid levelId = (await Levels(owned)
            .CreateAsync(Request("Payroll Clerk", PermissionAction.View, PermissionAction.Delete)))
            .AccessLevel!.Id;

        await Levels(owned).ChangeStatusAsync(levelId, AccessLevelStatus.Active);
        await Levels(owned).AssignAsync(userId, levelId);

        IUserPermissions permissions = owned.CreateScope().ServiceProvider
            .GetRequiredService<IUserPermissions>();

        Assert.Equal(
            DataScopeKind.All,
            AccessDecision.Resolve(
                (await permissions.ForAsync(userId)).Permissions,
                Employees,
                PermissionAction.Delete).Kind);
    }

    // Deactivating has to bite immediately, or it is a label rather than a control.
    // The cache is evicted for every holder rather than left to lapse.
    [SkippableFact]
    public async Task DeactivatingRevokesWithoutWaitingForTheCache()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (Guid userId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid levelId = (await Levels(owned)
            .CreateAsync(Request("Payroll Clerk", PermissionAction.View, PermissionAction.Delete)))
            .AccessLevel!.Id;

        await Levels(owned).ChangeStatusAsync(levelId, AccessLevelStatus.Active);
        await Levels(owned).AssignAsync(userId, levelId);

        IUserPermissions permissions = owned.CreateScope().ServiceProvider
            .GetRequiredService<IUserPermissions>();

        // Resolved once, so it is now cached.
        Assert.NotEmpty((await permissions.ForAsync(userId)).LevelNames);

        await Levels(owned).ChangeStatusAsync(levelId, AccessLevelStatus.Inactive);

        Assert.Empty((await permissions.ForAsync(userId)).LevelNames);
    }

    // Deleting a level out from under the people holding it is not something anyone
    // means to do. Deactivating says the same thing without the data loss.
    [SkippableFact]
    public async Task ALevelInUseCannotBeDeleted()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (Guid userId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid levelId = (await Levels(owned).CreateAsync(Request())).AccessLevel!.Id;

        await Levels(owned).ChangeStatusAsync(levelId, AccessLevelStatus.Active);
        await Levels(owned).AssignAsync(userId, levelId);

        Assert.Equal(
            AccessLevelOutcome.InUse,
            (await Levels(owned).DeleteAsync(levelId)).Outcome);

        // Withdrawn, and now it goes.
        await Levels(owned).WithdrawAsync(userId, levelId);

        Assert.True((await Levels(owned).DeleteAsync(levelId)).Succeeded);
    }

    // Nobody holding a level is not the same as nothing pointing at it. An approval step
    // names the level by id with no foreign key behind it — deliberately, so a step's
    // snapshot survives a rename — so deleting one left every chain that asked for it
    // resolving to nobody. A required step then stalls each request that reaches it and
    // an optional one is skipped unreviewed, and neither says why.
    [SkippableFact]
    public async Task ALevelAnApprovalChainUsesCannotBeDeleted()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid levelId = (await Levels(owned).CreateAsync(Request())).AccessLevel!.Id;
        await Levels(owned).ChangeStatusAsync(levelId, AccessLevelStatus.Active);

        await ChainAsync(owned, levelId, "Standard leave request");

        AccessLevelResult refused = await Levels(owned).DeleteAsync(levelId);

        Assert.Equal(AccessLevelOutcome.UsedByChain, refused.Outcome);

        // Named, because "a chain uses it" without saying which leaves somebody opening
        // each one to find out.
        Assert.Contains("Payroll Clerk", refused.Reason);
        Assert.Contains("Standard leave request", refused.Reason);
    }

    // The same protection on deactivating, which had none at all. It is the worse of the
    // two: a deactivated level still exists, so the chain looks intact on screen while
    // every step asking for it resolves to nobody.
    [SkippableFact]
    public async Task ALevelAnApprovalChainUsesCannotBeDeactivated()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid levelId = (await Levels(owned).CreateAsync(Request())).AccessLevel!.Id;
        await Levels(owned).ChangeStatusAsync(levelId, AccessLevelStatus.Active);

        await ChainAsync(owned, levelId, "Standard loan request");

        Assert.Equal(
            AccessLevelOutcome.UsedByChain,
            (await Levels(owned).ChangeStatusAsync(levelId, AccessLevelStatus.Inactive)).Outcome);

        // Still live, rather than refused and deactivated anyway.
        Assert.Equal(
            AccessLevelStatus.Active,
            (await Levels(owned).GetAsync(levelId))!.Status);
    }

    // Only while something live points at it. A company that has switched a chain off
    // should be able to tidy up the levels it used to ask for, or the refusal becomes a
    // level nothing can ever remove.
    [SkippableFact]
    public async Task ALevelOnlyASwitchedOffChainUsesCanGo()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid levelId = (await Levels(owned).CreateAsync(Request())).AccessLevel!.Id;
        await Levels(owned).ChangeStatusAsync(levelId, AccessLevelStatus.Active);

        Guid templateId = await ChainAsync(owned, levelId, "Standard leave request");

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            Motee.Domain.Approvals.ApprovalTemplate template = await seed.ApprovalTemplates
                .FirstAsync(item => item.Id == templateId);

            template.IsActive = false;

            await seed.SaveChangesAsync();
        }

        Assert.True((await Levels(owned).DeleteAsync(levelId)).Succeeded);
    }

    private static async Task<Guid> ChainAsync(
        ServiceProvider provider,
        Guid levelId,
        string name)
    {
        ApprovalTemplateResult created = await provider.CreateScope().ServiceProvider
            .GetRequiredService<IApprovalTemplateService>()
            .CreateAsync(new ApprovalTemplateRequest
            {
                DocumentType = ApprovalDocumentTypes.LeaveRequest,
                Name = name,
                IsDefault = true,
                Steps =
                [
                    new ApprovalTemplateStepRequest
                    {
                        Label = "HR review",
                        Approver = ApproverResolver.Role,
                        RoleId = levelId,
                        Required = true,
                    },
                ],
            });

        Assert.True(created.Succeeded, created.Outcome.ToString());

        return created.Template!.Id;
    }

    // Duplicating is what makes seven shipped levels enough: a niche role is a
    // two-minute edit of the closest match rather than a blank 42-module grid.
    [SkippableFact]
    public async Task ALevelCanStartAsACopyOfAnother()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        AccessLevelResult source = await Levels(owned)
            .CreateAsync(Request("Read-only") with { Description = "Sees everything." });

        AccessLevelResult copy = await Levels(owned).CreateAsync(
            Request("Health & Safety Officer") with { CopyFromId = source.AccessLevel!.Id });

        Assert.True(copy.Succeeded, copy.Outcome.ToString());
        Assert.Equal("Sees everything.", copy.AccessLevel!.Description);
    }

    [SkippableFact]
    public async Task AssignedCountReflectsWhoHoldsIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (Guid userId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid levelId = (await Levels(owned).CreateAsync(Request())).AccessLevel!.Id;

        await Levels(owned).ChangeStatusAsync(levelId, AccessLevelStatus.Active);
        await Levels(owned).AssignAsync(userId, levelId);

        Assert.Equal(1, (await Levels(owned).GetAsync(levelId))!.AssignedCount);
    }

    // ── which version you are looking at ──

    [SkippableFact]
    public async Task AnAccessLevelSaysWhichVersionYouAreLookingAt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        AccessLevelDto created = (await Levels(owned).CreateAsync(Request())).AccessLevel!;

        Assert.False(string.IsNullOrWhiteSpace(created.RowVersion));

        // On the list as well as the single read, because the level form opens from a
        // list row without loading the record again.
        AccessLevelDto listed = (await Levels(owned).ListAsync())
            .Single(level => level.Id == created.Id);

        Assert.Equal(created.RowVersion, listed.RowVersion);
        Assert.Equal(
            created.RowVersion,
            (await Levels(owned).GetAsync(created.Id))!.RowVersion);
    }

    [SkippableFact]
    public async Task SavingALevelAgainstAVersionThatHasMovedOnIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        AccessLevelDto created = (await Levels(owned).CreateAsync(Request())).AccessLevel!;

        // Somebody else gets there first.
        AccessLevelResult theirs = await Levels(owned).UpdateAsync(
            created.Id,
            Request(name: "Payroll Lead") with { RowVersion = created.RowVersion });

        Assert.True(theirs.Succeeded, theirs.Outcome.ToString());
        Assert.NotEqual(created.RowVersion, theirs.AccessLevel!.RowVersion);

        // And the form that was open before they did. A level is a grant of access, so
        // the save that loses here is the one that would have put back permissions
        // somebody had just taken away.
        Assert.Equal(
            AccessLevelOutcome.StaleVersion,
            (await Levels(owned).UpdateAsync(
                created.Id,
                Request(name: "Payroll Viewer") with { RowVersion = created.RowVersion }))
                .Outcome);

        Assert.Equal("Payroll Lead", (await Levels(owned).GetAsync(created.Id))!.Name);
    }

    [SkippableFact]
    public async Task ALevelSaveWithNoVersionIsStillAccepted()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        AccessLevelDto created = (await Levels(owned).CreateAsync(Request())).AccessLevel!;

        Assert.True(
            (await Levels(owned).UpdateAsync(created.Id, Request(name: "Payroll Lead")))
                .Succeeded);
    }
}
