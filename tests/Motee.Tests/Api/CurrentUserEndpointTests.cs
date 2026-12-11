using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Motee.Domain.Authorization;
using Motee.Domain.Common;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Identity;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Integration;

namespace Motee.Tests.Api;

// GET /auth/me is what the frontend builds its whole interface from: which nav items
// appear, which buttons render, whether the setup wizard opens.
//
// It returned an empty permission matrix to every user for a while, because it still
// derived permissions from the role claim after those moved into access levels. Every
// service test passed throughout. These are the tests that would have caught it.
[Collection(PostgresCollection.Name)]
public class CurrentUserEndpointTests(PostgresFixture fixture)
{
    private async Task<(Guid UserId, ApiFactory Api)> ArrangeAsync(
        bool isOwner = false,
        bool withLevel = true)
    {
        await fixture.ResetAsync();

        Guid tenantId = Guid.NewGuid();
        Guid userId = Guid.NewGuid();
        Guid levelId = Guid.NewGuid();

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

            // The owner flag lives on the membership now, so the account alone cannot
            // say it: owning one company must not carry the bypass into another.
            seed.TenantMemberships.Add(new Motee.Domain.Tenants.TenantMembership
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                TenantId = tenantId,
                IsOwner = isOwner,
                Status = Motee.Domain.Tenants.MembershipStatus.Active,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            await seed.SaveChangesAsync();
        }

        if (withLevel)
        {
            await using MoteeDbContext context = fixture.CreateContext(tenantId);

            context.AccessLevels.Add(new AccessLevel
            {
                Id = levelId,
                TenantId = tenantId,
                Name = "HR Admin",
                Kind = AccessLevelKind.Custom,
                Status = AccessLevelStatus.Active,
                Scope = DataScope.Everything,
                Permissions =
                [
                    new ModulePermission
                    {
                        Module = "organization.employees",
                        Access = true,
                        Actions = [PermissionAction.View, PermissionAction.Delete],
                    },
                ],
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });

            context.UserAccessLevels.Add(new UserAccessLevel
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                UserId = userId,
                AccessLevelId = levelId,
                AssignedAt = DateTimeOffset.UtcNow,
            });

            await context.SaveChangesAsync();
        }

        // ActingTenant matters now. Permissions are resolved per company, so a caller
        // with no tenant claim holds nothing anywhere — which is correct, and which a
        // real token never is: TokenClaimsBuilder always writes one. Leaving it unset
        // simulated a caller that cannot exist, and the tests passed only because the
        // permission read used to ignore the company entirely.
        return (
            userId,
            new ApiFactory(fixture.ConnectionString!)
            {
                ActingAs = userId,
                ActingTenant = tenantId,
            });
    }

    private static async Task<JsonElement> MeAsync(ApiFactory api)
    {
        HttpResponseMessage response = await api.CreateClient().GetAsync("/api/v1/auth/me");

        // The body on failure, or a 500 here is a stack trace nobody can see.
        Assert.True(
            response.StatusCode == HttpStatusCode.OK,
            $"{(int)response.StatusCode}: {string.Join(" | ", api.Failures)}");

        JsonElement envelope = await response.Content.ReadFromJsonAsync<JsonElement>();

        return envelope.GetProperty("data");
    }

    // The exact failure that shipped: an empty matrix, which the frontend renders as
    // an interface with every action hidden.
    [SkippableFact]
    public async Task PermissionsComeBackForSomeoneHoldingALevel()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, ApiFactory api) = await ArrangeAsync();
        using ApiFactory owned = api;

        JsonElement me = await MeAsync(owned);

        Assert.NotEmpty(me.GetProperty("permissions").EnumerateArray());
        Assert.Equal(["HR Admin"], me.GetProperty("accessLevels")
            .EnumerateArray().Select(level => level.GetString()));
    }

    // The names behind the merge, so an admin asking why someone can delete records
    // gets an answer rather than a combined matrix.
    [SkippableFact]
    public async Task TheGrantedActionsAreTheOnesTheLevelPermits()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, ApiFactory api) = await ArrangeAsync();
        using ApiFactory owned = api;

        JsonElement employees = (await MeAsync(owned))
            .GetProperty("permissions")
            .EnumerateArray()
            .Single(module => module.GetProperty("module").GetString() == "organization.employees");

        string[] actions =
            [.. employees.GetProperty("actions").EnumerateArray().Select(a => a.GetString()!)];

        Assert.Contains("view", actions);
        Assert.Contains("delete", actions);
    }

    // Scope moved to the level, so it arrives as an object carrying the ids a named
    // kind covers.
    [SkippableFact]
    public async Task TheScopeArrivesAsAnObject()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, ApiFactory api) = await ArrangeAsync();
        using ApiFactory owned = api;

        JsonElement scope = (await MeAsync(owned)).GetProperty("scope");

        Assert.Equal("all", scope.GetProperty("kind").GetString());
        Assert.True(scope.TryGetProperty("departmentIds", out _));
    }

    // The owner bypasses every check, so the UI must not hide things from them on the
    // strength of an empty matrix.
    [SkippableFact]
    public async Task TheOwnerIsFlaggedEvenHoldingNothing()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, ApiFactory api) = await ArrangeAsync(isOwner: true, withLevel: false);
        using ApiFactory owned = api;

        JsonElement me = await MeAsync(owned);

        Assert.True(me.GetProperty("isOwner").GetBoolean());
        Assert.Empty(me.GetProperty("accessLevels").EnumerateArray());
    }

    // Holding nothing is not a lockout — the self-service floor still applies — but it
    // is an empty matrix, and the flag above is what tells the two apart.
    [SkippableFact]
    public async Task SomeoneHoldingNothingIsNotTheOwner()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, ApiFactory api) = await ArrangeAsync(withLevel: false);
        using ApiFactory owned = api;

        JsonElement me = await MeAsync(owned);

        Assert.False(me.GetProperty("isOwner").GetBoolean());
        Assert.Empty(me.GetProperty("accessLevels").EnumerateArray());
    }

    [SkippableFact]
    public async Task WithoutAuthenticationItIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, ApiFactory api) = await ArrangeAsync();
        using ApiFactory owned = api;

        owned.ActingAs = null;

        HttpResponseMessage response = await owned.CreateClient().GetAsync("/api/v1/auth/me");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // The company behind the session, so the shell can name it on a cold load.
    //
    // The tenant id was already here and a name is not derivable from it, so every
    // signed-in page needed a second call to /company to put a heading on itself. This
    // endpoint already reads the tenant for OnboardingCompletedAt, so the name costs
    // nothing.
    [SkippableFact]
    public async Task ItNamesTheCompanyTheSessionIsFor()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, ApiFactory api) = await ArrangeAsync();
        using ApiFactory owned = api;

        JsonElement data = await MeAsync(owned);

        Assert.Equal("Acme", data.GetProperty("companyName").GetString());
    }

    // Present and null rather than absent, because the frontend reads it without a
    // fallback once the field exists. Nothing writes Tenant.LogoUrl yet — a logo is
    // uploaded, and that upload has never been wired to the tenant — so this is the
    // shape the field has to hold until it is.
    [SkippableFact]
    public async Task TheCompanyLogoIsCarriedWhenThereIsOne()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, ApiFactory api) = await ArrangeAsync();
        using ApiFactory owned = api;

        JsonElement before = await MeAsync(owned);

        Assert.True(before.TryGetProperty("companyLogoUrl", out JsonElement unset));
        Assert.Equal(JsonValueKind.Null, unset.ValueKind);

        await using (MoteeDbContext write = fixture.CreateContext())
        {
            Tenant tenant = await write.Tenants.FirstAsync();
            tenant.LogoUrl = "https://files.test/acme/logo.png";
            await write.SaveChangesAsync();
        }

        JsonElement after = await MeAsync(owned);

        Assert.Equal(
            "https://files.test/acme/logo.png",
            after.GetProperty("companyLogoUrl").GetString());
    }
}
