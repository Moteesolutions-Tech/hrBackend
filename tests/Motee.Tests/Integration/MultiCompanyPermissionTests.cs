using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Domain.Authorization;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Persistence;

namespace Motee.Tests.Integration;

// What an account is allowed to do at one company, when it belongs to two.
//
// These are the tests for three bugs that appeared the moment a membership table existed,
// and every one of them was privilege escalation across companies. They were in code that
// had been right for as long as an account belonged to exactly one company:
//
//   users.IsOwner carried the owner bypass — which skips every permission check there is
//   — into every other company the address belonged to.
//
//   Access levels were read filtered on the user alone, on the stated grounds that "a
//   level always belongs to the same tenant as the user holding it". True then, false
//   now: the account would have been granted the union of what it holds at both.
//
//   The permission cache was keyed on the account alone, so even with both queries fixed
//   it would hand one company's permissions to the other's session for up to a minute.
//
// The third is the reason these are tested together rather than by reading the code: two
// correct queries behind one wrong cache key is still wrong, and it only shows up when
// the same account is resolved at two companies in quick succession — which is exactly
// what somebody using the company switcher does.
[Collection(PostgresCollection.Name)]
public class MultiCompanyPermissionTests(PostgresFixture fixture)
{
    private Guid _ownedCompany;
    private Guid _clientCompany;
    private Guid _userId;

    // An address that owns one company and is ordinary staff at another — the case the
    // product rule exists for, and the one that breaks all three of the above.
    private async Task<ServiceProvider> ArrangeAsync()
    {
        await fixture.ResetAsync();

        RegisterTenantResult registration = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Ada",
            LastName = "Okafor",
            Email = "ada@example.com",
            CompanyName = "Ada Consulting",
            Password = "correct-horse",
            CountryCode = "NG",
        });

        Assert.True(registration.Succeeded, string.Join("; ", registration.Errors));

        _ownedCompany = registration.TenantId;
        _userId = registration.UserId;
        _clientCompany = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext())
        {
            seed.Tenants.Add(new Tenant
            {
                Id = _clientCompany,
                Name = "Big Client Plc",
                Slug = $"client-{_clientCompany:N}",
                CountryCode = Domain.Common.CountryCode.Nigeria,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            // Staff, not owner. No level either: an ordinary employee holds nothing and
            // reaches their own record through the self-service floor.
            seed.TenantMemberships.Add(new TenantMembership
            {
                Id = Guid.NewGuid(),
                UserId = _userId,
                TenantId = _clientCompany,
                IsOwner = false,
                Status = MembershipStatus.Active,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            await seed.SaveChangesAsync();
        }

        return fixture.BuildProvider();
    }

    private static async Task<ResolvedPermissions> AtAsync(
        ServiceProvider provider,
        Guid tenantId,
        Guid userId)
    {
        // The current company, as the token would have established it.
        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = tenantId;

        return await provider.CreateScope().ServiceProvider
            .GetRequiredService<IUserPermissions>()
            .ForAsync(userId);
    }

    // The bypass is a property of owning *that* company.
    [SkippableFact]
    public async Task OwningOneCompanyIsNotTheBypassAtAnother()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.True((await AtAsync(provider, _ownedCompany, _userId)).IsOwner);

        // Where she is staff, she is staff. The bypass skips every permission check, so
        // leaking it here would have made her an administrator at the client.
        Assert.False((await AtAsync(provider, _clientCompany, _userId)).IsOwner);
    }

    // And the same read in the other order, because the cache is the thing being tested
    // as much as the queries: whichever company is resolved first must not answer for
    // the second.
    [SkippableFact]
    public async Task TheBypassDoesNotSurviveSwitchingCompany()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.False((await AtAsync(provider, _clientCompany, _userId)).IsOwner);
        Assert.True((await AtAsync(provider, _ownedCompany, _userId)).IsOwner);
        Assert.False((await AtAsync(provider, _clientCompany, _userId)).IsOwner);
    }

    // A level granted at one company grants nothing at the other.
    [SkippableFact]
    public async Task ALevelHeldAtOneCompanyGrantsNothingAtAnother()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        // A real level at the client, which she does *not* hold, and one she does.
        Guid heldAtClient = await LevelAsync(_clientCompany, "Client Timesheets", "time-payroll.attendance");
        Guid heldAtOwned = await LevelAsync(_ownedCompany, "Consulting Admin", "organization.employees");

        await GrantAsync(heldAtClient, _clientCompany);
        await GrantAsync(heldAtOwned, _ownedCompany);

        ResolvedPermissions atClient = await AtAsync(provider, _clientCompany, _userId);
        ResolvedPermissions atOwned = await AtAsync(provider, _ownedCompany, _userId);

        // Each company sees only its own level. The union would have been the bug.
        Assert.Equal(["Client Timesheets"], atClient.LevelNames.Order().ToArray());
        Assert.Equal(["Consulting Admin"], atOwned.LevelNames.Order().ToArray());
    }

    // The permission cache's own test. Both companies resolved inside the one-minute
    // lifetime, which is what the switcher does and what a shared key would spoil.
    [SkippableFact]
    public async Task TheCacheDoesNotServeOneCompanysPermissionsToAnother()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid level = await LevelAsync(_ownedCompany, "Consulting Admin", "organization.employees");
        await GrantAsync(level, _ownedCompany);

        // Warm the cache for the company that holds the level, then ask about the other
        // one immediately — no delay, so any shared entry is still live.
        Assert.Equal(
            ["Consulting Admin"],
            (await AtAsync(provider, _ownedCompany, _userId)).LevelNames.Order().ToArray());

        Assert.Empty((await AtAsync(provider, _clientCompany, _userId)).LevelNames);

        // And back, to prove the first entry was not simply evicted by the second.
        Assert.Equal(
            ["Consulting Admin"],
            (await AtAsync(provider, _ownedCompany, _userId)).LevelNames.Order().ToArray());
    }

    private async Task<Guid> LevelAsync(Guid tenantId, string name, string module)
    {
        Guid levelId = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext();

        seed.AccessLevels.Add(new AccessLevel
        {
            Id = levelId,
            TenantId = tenantId,
            Name = name,
            Status = AccessLevelStatus.Active,
            Kind = AccessLevelKind.Custom,
            Scope = DataScope.Everything,
            Permissions =
            [
                new ModulePermission
                {
                    Module = module,
                    Access = true,
                    Actions = [PermissionAction.View],
                },
            ],
        });

        await seed.SaveChangesAsync();

        return levelId;
    }

    private async Task GrantAsync(Guid levelId, Guid tenantId)
    {
        await using MoteeDbContext seed = fixture.CreateContext();

        seed.UserAccessLevels.Add(new UserAccessLevel
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            UserId = _userId,
            AccessLevelId = levelId,
            AssignedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();
    }
}
