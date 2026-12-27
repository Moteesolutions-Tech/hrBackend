using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Organisation;
using Motee.Domain.Authorization;
using Motee.Domain.Common;
using Motee.Domain.Employees;
using Motee.Domain.Organisation;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Identity;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Integration;

namespace Motee.Tests.Api;

// What somebody is paid is gated by employee.pay, and the invite form carries a salary
// field — so the endpoint's own permission cannot express the rule. organization.employees
// is held by HrManager, LineManager and Recruiter; employee.pay is not held by any of
// them. Inviting somebody was therefore a way to write a salary without the permission
// that exists for exactly that, and then read it back out of the audit trail.
//
// The same shape as the medical block on the manual employee form, and checked the same
// way.
[Collection(PostgresCollection.Name)]
public class PayAtIntakeTests(PostgresFixture fixture)
{
    private Guid _tenantId;

    [SkippableFact]
    public async Task InvitingWithASalaryNeedsThePayPermission()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        (ApiFactory api, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        using ApiFactory owned = api;
        await using ServiceProvider ownedProvider = provider;

        Guid recruiterId = Guid.NewGuid();
        await GrantAsync(recruiterId, pay: false);
        owned.ActingAs = recruiterId;

        HttpResponseMessage response = await owned.CreateClient()
            .PostAsJsonAsync("/api/v1/employees/invite", Body(departmentId, salary: 4_500_000m));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        Assert.Contains(
            "permission to record what an employee is paid",
            await response.Content.ReadAsStringAsync(),
            StringComparison.Ordinal);
    }

    // The same account, the same form, no salary on it. The gate is about the field, not
    // about who may invite — a recruiter still hires.
    [SkippableFact]
    public async Task TheSameAccountInvitesFreelyWithoutOne()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        (ApiFactory api, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        using ApiFactory owned = api;
        await using ServiceProvider ownedProvider = provider;

        Guid recruiterId = Guid.NewGuid();
        await GrantAsync(recruiterId, pay: false);
        owned.ActingAs = recruiterId;

        HttpResponseMessage response = await owned.CreateClient()
            .PostAsJsonAsync("/api/v1/employees/invite", Body(departmentId, salary: null));

        Assert.True(
            response.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK,
            $"{(int)response.StatusCode}: {string.Join(" | ", owned.Failures)}");
    }

    // And somebody who does hold it gets the salary through, so the refusal above is
    // about the permission rather than about the route having broken.
    [SkippableFact]
    public async Task HoldingThePayPermissionGetsTheSalaryThrough()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        (ApiFactory api, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        using ApiFactory owned = api;
        await using ServiceProvider ownedProvider = provider;

        Guid payrollId = Guid.NewGuid();
        await GrantAsync(payrollId, pay: true);
        owned.ActingAs = payrollId;

        HttpResponseMessage response = await owned.CreateClient()
            .PostAsJsonAsync("/api/v1/employees/invite", Body(departmentId, salary: 4_500_000m));

        Assert.True(
            response.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK,
            $"{(int)response.StatusCode}: {string.Join(" | ", owned.Failures)}");
    }

    private static object Body(Guid departmentId, decimal? salary) => new
    {
        firstName = "Ada",
        lastName = "Okafor",
        email = $"ada-{Guid.NewGuid():N}@acme.com",
        jobTitle = "Engineer",
        departmentId,
        employmentType = nameof(EmploymentType.FullTime),
        startDate = "2027-09-01",
        startingSalary = salary,
        currency = salary is null ? null : "NGN",
    };

    // An account that may add employees, with or without the pay permission beside it.
    // Never the owner, who bypasses every check by design.
    private async Task GrantAsync(Guid userId, bool pay)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        Guid levelId = Guid.NewGuid();

        List<ModulePermission> permissions =
        [
            new ModulePermission
            {
                Module = "organization.employees",
                Access = true,
                Actions = [PermissionAction.View, PermissionAction.Create, PermissionAction.Edit],
            },
        ];

        if (pay)
        {
            permissions.Add(new ModulePermission
            {
                Module = "employee.pay",
                Access = true,
                Actions = [PermissionAction.View, PermissionAction.Create, PermissionAction.Edit],
            });
        }

        seed.AccessLevels.Add(new AccessLevel
        {
            Id = levelId,
            TenantId = _tenantId,
            Name = pay ? "Payroll Team" : "Recruiting Team",
            Kind = AccessLevelKind.Custom,
            Status = AccessLevelStatus.Active,
            Scope = new DataScope { Kind = DataScopeKind.All },
            Permissions = permissions,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

        seed.Users.Add(new ApplicationUser
        {
            Id = userId,
            FirstName = "Ngozi",
            LastName = "Staff",
            Email = $"ngozi-{userId:N}@acme.com",
            UserName = $"ngozi-{userId:N}@acme.com",
            NormalizedEmail = $"NGOZI-{userId:N}@ACME.COM",
            CreatedAt = DateTimeOffset.UtcNow,
        });

        seed.TenantMemberships.Add(new TenantMembership
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            TenantId = _tenantId,
            Status = MembershipStatus.Active,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        seed.UserAccessLevels.Add(new UserAccessLevel
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            UserId = userId,
            AccessLevelId = levelId,
            AssignedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();
    }

    private async Task<(ApiFactory Api, Guid DepartmentId, ServiceProvider Provider)> ArrangeAsync()
    {
        await fixture.ResetAsync();

        RegisterTenantResult registration = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Chidi",
            LastName = "Okonkwo",
            Email = "chidi@acme.com",
            CompanyName = "Acme Corporation",
            Password = "correct-horse",
            CountryCode = CountryCode.Nigeria.Value,
        });

        _tenantId = registration.TenantId;

        ServiceProvider provider = fixture.BuildProvider();
        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;

        DepartmentResult department = await provider.CreateScope().ServiceProvider
            .GetRequiredService<IDepartmentService>()
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" });

        return (
            new ApiFactory(fixture.ConnectionString!)
            {
                ActingTenant = registration.TenantId,
                ActingEmployee = null,
            },
            department.Department!.Id,
            provider);
    }
}
