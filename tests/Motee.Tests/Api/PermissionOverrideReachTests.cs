using System.Net;
using System.Net.Http.Json;
using Motee.Domain.Authorization;
using Motee.Domain.Common;
using Motee.Domain.Employees;
using Motee.Domain.Organisation;
using Motee.Domain.Settings;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Identity;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Integration;

namespace Motee.Tests.Api;

// C3 — an override has to reach the endpoint, not only the grid.
//
// The merge lives where every authorized request already resolves what somebody holds,
// which is the whole argument for building it as one layer rather than per module.
// These tests are what makes that claim checkable: a granted action opening a route
// that was refused a moment ago, and a revoked one closing a route that worked.
//
// Cara holds a Line Manager level over her direct reports: the employees module, and
// nothing else. Every request below goes through the real permission handler.
[Collection(PostgresCollection.Name)]
public class PermissionOverrideReachTests(PostgresFixture fixture)
{
    // Departments is in Cara's level and Branches is not, and neither has a
    // self-service floor — so one can be closed by a revocation and the other opened by
    // a grant. Employees has a floor, which is its own test below.
    private const string Branches = "organization.branches";
    private const string Departments = "organization.departments";
    private const string Employees = "organization.employees";

    private Guid _tenantId;
    private Guid _caraUserId;
    private Guid _caraId;
    private Guid _bolaId;
    private Guid _departmentId;

    // ── what an override does to a request ──────────────────────────────────

    // The starting point, so the test below is not green because the route was open
    // anyway. Her level says nothing about branches.
    [SkippableFact]
    public async Task AModuleNoLevelGrantsIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        using ApiFactory api = await ArrangeAsync();

        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await api.CreateClient().GetAsync("/api/v1/branches")).StatusCode);
    }

    [SkippableFact]
    public async Task AGrantedActionOpensARouteThatWasRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        using ApiFactory api = await ArrangeAsync();

        await OverrideAsync(Branches, PermissionAction.View, OverrideEffect.Granted);

        Assert.Equal(
            HttpStatusCode.OK,
            (await api.CreateClient().GetAsync("/api/v1/branches")).StatusCode);
    }

    [SkippableFact]
    public async Task ARevokedActionClosesARouteThatWorked()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        using ApiFactory api = await ArrangeAsync();

        Assert.Equal(
            HttpStatusCode.OK,
            (await api.CreateClient().GetAsync("/api/v1/departments")).StatusCode);

        await OverrideAsync(Departments, PermissionAction.View, OverrideEffect.Revoked);

        // A second server, because the first request above put this account's resolved
        // permissions in that one's cache and a row written straight into the table has
        // no way to evict it. Saving through the endpoint does evict it — that is
        // AnOverrideSavedThroughTheEndpointTakesEffectAtOnce below, and the two
        // together are what the claim rests on. Asserting it on the same server would
        // be asserting the cache's lifetime, not the merge.
        using ApiFactory after = Server();

        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await after.CreateClient().GetAsync("/api/v1/departments")).StatusCode);
    }

    // A revocation cannot take away self-service, and must not.
    //
    // SelfServicePolicy grants View and Edit on the employees module to any signed-in
    // employee, independent of any level, so that a company deleting the wrong level
    // does not lock its whole workforce out of their own profiles. An override sits
    // above the levels and below that floor — revoking View on employees takes away
    // the register, not somebody's own record.
    [SkippableFact]
    public async Task ARevocationCannotTakeAwaySelfService()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        using ApiFactory api = await ArrangeAsync();

        await OverrideAsync(Employees, PermissionAction.View, OverrideEffect.Revoked);

        using ApiFactory after = Server();

        Assert.Equal(
            HttpStatusCode.OK,
            (await after.CreateClient().GetAsync($"/api/v1/employees/{_caraId:D}")).StatusCode);
    }

    // An expiry that has passed leaves the row in place and the access as the level
    // describes it. A revocation that outlived its own end date would be a permanent one
    // wearing a date.
    [SkippableFact]
    public async Task AnExpiredRevocationNoLongerCloses()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        using ApiFactory api = await ArrangeAsync();

        await OverrideAsync(
            Departments,
            PermissionAction.View,
            OverrideEffect.Revoked,
            expiresAt: DateTimeOffset.UtcNow.AddHours(-1));

        Assert.Equal(
            HttpStatusCode.OK,
            (await api.CreateClient().GetAsync("/api/v1/departments")).StatusCode);
    }

    // The reason the merge belongs in one place: /auth/me reports what the UI renders
    // from, and it has to agree with what the endpoints enforce. A grid showing an
    // action the API refuses is the bug this layer exists to prevent.
    [SkippableFact]
    public async Task TheOverrideShowsUpInWhatTheClientIsTold()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        using ApiFactory api = await ArrangeAsync();

        await OverrideAsync(Branches, PermissionAction.View, OverrideEffect.Granted);

        string body = await (await api.CreateClient().GetAsync("/api/v1/auth/me"))
            .Content.ReadAsStringAsync();

        // Branches, because it is not in her level — finding departments there would
        // prove only that the level was reported, which it always was.
        Assert.Contains(Branches, body, StringComparison.Ordinal);
    }

    // An override never widens reach. Cara granted Export on employees still exports
    // her own team, not the company.
    [SkippableFact]
    public async Task AGrantedActionStillOnlyReachesWhatTheLevelReaches()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        using ApiFactory api = await ArrangeAsync();

        await OverrideAsync(Employees, PermissionAction.Export, OverrideEffect.Granted);

        string body = await (await api.CreateClient()
                .GetAsync("/api/v1/employees?scope=all&pageSize=100"))
            .Content.ReadAsStringAsync();

        // Cara and Bola are hers. Dayo reports to nobody and must not appear.
        Assert.Contains("Bola", body, StringComparison.Ordinal);
        Assert.DoesNotContain("Dayo", body, StringComparison.Ordinal);
    }

    // ── saving them ─────────────────────────────────────────────────────────

    // Cara holds nothing on admin.access-levels, so she cannot hand herself an
    // exception. The screen is behind Administer precisely because whoever can grant
    // one can grant it to themselves.
    [SkippableFact]
    public async Task SomebodyWhoCannotAdministerAccessLevelsCannotSaveAnOverride()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        using ApiFactory api = await ArrangeAsync();

        HttpResponseMessage response = await api.CreateClient().PutAsJsonAsync(
            $"/api/v1/access-levels/overrides/{_caraUserId:D}",
            new
            {
                module = Departments,
                reason = "Because I would like to.",
                cells = new[] { new { action = "view", effect = "granted" } },
            });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [SkippableFact]
    public async Task AnOverrideWithoutAReasonIsRefusedAtTheEndpoint()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        using ApiFactory api = await ArrangeAsync(administers: true);

        HttpResponseMessage response = await api.CreateClient().PutAsJsonAsync(
            $"/api/v1/access-levels/overrides/{_caraUserId:D}",
            new
            {
                module = Departments,
                reason = "   ",
                cells = new[] { new { action = "view", effect = "granted" } },
            });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [SkippableFact]
    public async Task AnOverrideSavedThroughTheEndpointTakesEffectAtOnce()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        using ApiFactory api = await ArrangeAsync(administers: true);

        HttpClient client = api.CreateClient();

        HttpResponseMessage saved = await client.PutAsJsonAsync(
            $"/api/v1/access-levels/overrides/{_caraUserId:D}",
            new
            {
                module = Branches,
                reason = "Covering the audit until the end of March.",
                cells = new[] { new { action = "view", effect = "granted" } },
            });

        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

        // The cache is evicted on save rather than left to lapse: an access change an
        // administrator has just made and cannot see is one they make again, and the
        // second attempt is the one that goes wrong.
        Assert.Equal(
            HttpStatusCode.OK,
            (await client.GetAsync("/api/v1/branches")).StatusCode);
    }

    [SkippableFact]
    public async Task ClearingAModuleGoesBackToInherited()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        using ApiFactory api = await ArrangeAsync(administers: true);

        HttpClient client = api.CreateClient();

        await client.PutAsJsonAsync(
            $"/api/v1/access-levels/overrides/{_caraUserId:D}",
            new
            {
                module = Branches,
                reason = "Covering the audit.",
                cells = new[] { new { action = "view", effect = "granted" } },
            });

        Assert.Equal(
            HttpStatusCode.OK,
            (await client.GetAsync("/api/v1/branches")).StatusCode);

        Assert.Equal(
            HttpStatusCode.OK,
            (await client.DeleteAsync(
                $"/api/v1/access-levels/overrides/{_caraUserId:D}/{Branches}")).StatusCode);

        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await client.GetAsync("/api/v1/branches")).StatusCode);
    }

    // The grid read, for somebody other than the caller.
    [SkippableFact]
    public async Task TheGridReadsWhatSomebodyCanActuallyDo()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        using ApiFactory api = await ArrangeAsync(administers: true);

        await OverrideAsync(Branches, PermissionAction.View, OverrideEffect.Granted);

        string body = await (await api.CreateClient()
                .GetAsync($"/api/v1/access-levels/overrides/{_caraUserId:D}"))
            .Content.ReadAsStringAsync();

        Assert.Contains(Branches, body, StringComparison.Ordinal);
        Assert.Contains("Line Manager", body, StringComparison.Ordinal);
        Assert.Contains("granted", body, StringComparison.OrdinalIgnoreCase);
    }

    [SkippableFact]
    public async Task TheGridForSomebodyWhoIsNotAMemberIsNotFound()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        using ApiFactory api = await ArrangeAsync(administers: true);

        Assert.Equal(
            HttpStatusCode.NotFound,
            (await api.CreateClient()
                .GetAsync($"/api/v1/access-levels/overrides/{Guid.NewGuid():D}")).StatusCode);
    }

    // ── helpers ─────────────────────────────────────────────────────────────

    private async Task OverrideAsync(
        string module,
        PermissionAction action,
        OverrideEffect effect,
        DateTimeOffset? expiresAt = null)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.PermissionOverrides.Add(new PermissionOverride
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            UserId = _caraUserId,
            Module = module,
            Action = action,
            Effect = effect,
            Reason = "Covering the audit.",
            ExpiresAt = expiresAt,
            SetByUserId = _caraUserId,
            SetAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();
    }

    private async Task<ApiFactory> ArrangeAsync(bool administers = false)
    {
        await fixture.ResetAsync();

        _tenantId = Guid.NewGuid();
        _caraUserId = Guid.NewGuid();
        _caraId = Guid.NewGuid();
        _bolaId = Guid.NewGuid();
        _departmentId = Guid.NewGuid();

        Guid levelId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext())
        {
            seed.Tenants.Add(new Tenant
            {
                Id = _tenantId,
                Name = "Acme",
                Slug = $"acme-{_tenantId:N}",
                CountryCode = CountryCode.Nigeria,

                // Every feature on, so a refusal can only have come from the permission
                // layer rather than from a module being switched off.
                Settings = new TenantSettings
                {
                    EnabledModules = [.. FeatureCatalogue.All.Select(feature => feature.Id)],
                },
            });

            await seed.SaveChangesAsync();
        }

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.Departments.Add(new Department
            {
                Id = _departmentId,
                TenantId = _tenantId,
                Name = "Engineering",
                Code = "ENG",
            });

            Add(seed, _caraId, "Cara");

            seed.Users.Add(new ApplicationUser
            {
                Id = _caraUserId,
                FirstName = "Cara",
                LastName = "Okafor",
                Email = "cara@acme.com",
                UserName = "cara@acme.com",
                NormalizedEmail = "CARA@ACME.COM",
                EmailConfirmed = true,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            seed.TenantMemberships.Add(new TenantMembership
            {
                Id = Guid.NewGuid(),
                UserId = _caraUserId,
                TenantId = _tenantId,
                EmployeeId = _caraId,
                Status = MembershipStatus.Active,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            // Employees and departments over her own reports, and — only where a test
            // needs to save an override — the authorisation module itself.
            string[] modules = administers
                ? [Employees, Departments, "admin.access-levels"]
                : [Employees, Departments];

            seed.AccessLevels.Add(new AccessLevel
            {
                Id = levelId,
                TenantId = _tenantId,
                Name = "Line Manager",
                Kind = AccessLevelKind.Custom,
                Status = AccessLevelStatus.Active,
                Scope = new DataScope { Kind = DataScopeKind.DirectReports },
                Permissions =
                [
                    .. modules.Select(module => new ModulePermission
                    {
                        Module = module,
                        Access = true,
                        Actions = ActionDependencies.Expand(
                            [PermissionAction.View, PermissionAction.Administer]),
                    }),
                ],
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });

            seed.UserAccessLevels.Add(new UserAccessLevel
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                UserId = _caraUserId,
                AccessLevelId = levelId,
                AssignedAt = DateTimeOffset.UtcNow,
            });

            await seed.SaveChangesAsync();
        }

        // A second save: these point at Cara by foreign key, and EF orders inserts
        // within one SaveChanges by its own graph walk.
        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            Add(seed, _bolaId, "Bola", managerId: _caraId);
            Add(seed, Guid.NewGuid(), "Dayo");

            await seed.SaveChangesAsync();
        }

        return Server();
    }

    private ApiFactory Server() =>
        new(fixture.ConnectionString!)
        {
            ActingAs = _caraUserId,
            ActingTenant = _tenantId,
            ActingEmployee = _caraId,
        };

    private void Add(MoteeDbContext seed, Guid employeeId, string first, Guid? managerId = null) =>
        seed.Employees.Add(new Employee
        {
            Id = employeeId,
            TenantId = _tenantId,
            FirstName = first,
            LastName = "Okafor",
            Email = $"{first.ToLowerInvariant()}@acme.com",
            JobTitle = "Engineer",
            DepartmentId = _departmentId,
            ManagerId = managerId,
            Status = EmployeeStatus.Active,
            StartDate = new DateOnly(2022, 1, 10),
        });
}
