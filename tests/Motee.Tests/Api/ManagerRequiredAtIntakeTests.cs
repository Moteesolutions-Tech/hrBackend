using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Employees;
using Motee.Application.Organisation;
using Motee.Domain.Common;
using Motee.Domain.Employees;
using Motee.Domain.Organisation;
using Motee.Tests.Integration;

namespace Motee.Tests.Api;

// Where the line-manager rule actually lives.
//
// It was written into EmployeeService.ValidateAsync first, which refused every way a
// record is created — recruitment conversions, imports, fixtures, the registration
// seed — and broke nine hundred tests. A hired candidate takes their manager from the
// vacancy they applied to, so refusing at the last step of that conversion tells the
// recruiter to fill in a field that is not on their screen.
//
// So it is asked at the three places a person is typed in instead, and these tests hold
// it there: the service no longer enforces it, and nothing else would notice if a
// controller dropped the check.
[Collection(PostgresCollection.Name)]
public class ManagerRequiredAtIntakeTests(PostgresFixture fixture)
{
    // The company's first employee has nobody above them. Refusing here would mean a new
    // company cannot add anybody at all.
    [SkippableFact]
    public async Task TheFirstEmployeeIsAddedWithoutOne()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        (ApiFactory api, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        using ApiFactory owned = api;
        await using ServiceProvider ownedProvider = provider;

        HttpResponseMessage response = await owned.CreateClient()
            .PostAsJsonAsync("/api/v1/employees", Body("ada@acme.com", departmentId));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [SkippableFact]
    public async Task TheManualFormRefusesABlankManagerOnceSomebodyIsInPost()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        (ApiFactory api, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        using ApiFactory owned = api;
        await using ServiceProvider ownedProvider = provider;

        await InPostAsync(ownedProvider, departmentId);

        HttpResponseMessage response = await owned.CreateClient()
            .PostAsJsonAsync("/api/v1/employees", Body("ada@acme.com", departmentId));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(
            "Line manager is required.",
            await response.Content.ReadAsStringAsync(),
            StringComparison.Ordinal);
    }

    // An invitation is somebody being taken on, so the same rule. The invite screen asks
    // for a manager, which is why this one is not a surprise to the caller.
    [SkippableFact]
    public async Task TheInviteRouteRefusesItToo()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        (ApiFactory api, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        using ApiFactory owned = api;
        await using ServiceProvider ownedProvider = provider;

        await InPostAsync(ownedProvider, departmentId);

        HttpResponseMessage response = await owned.CreateClient().PostAsJsonAsync(
            "/api/v1/employees/invite",
            new
            {
                firstName = "Ada",
                lastName = "Okafor",
                email = "ada@acme.com",
                jobTitle = "Engineer",
                departmentId,
                employmentType = nameof(EmploymentType.FullTime),
                startDate = "2026-09-01",
            });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(
            "Line manager is required.",
            await response.Content.ReadAsStringAsync(),
            StringComparison.Ordinal);
    }

    // Naming somebody gets through, so the refusals above are about the blank field and
    // not about the route having broken.
    [SkippableFact]
    public async Task NamingAManagerGetsThrough()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        (ApiFactory api, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        using ApiFactory owned = api;
        await using ServiceProvider ownedProvider = provider;

        Guid managerId = await InPostAsync(ownedProvider, departmentId);

        HttpResponseMessage response = await owned.CreateClient().PostAsJsonAsync(
            "/api/v1/employees",
            Body("ada@acme.com", departmentId) with { ManagerId = managerId });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    private sealed record CreateBody
    {
        public required string FirstName { get; init; }

        public required string LastName { get; init; }

        public required string Email { get; init; }

        public required string Phone { get; init; }

        public required string JobTitle { get; init; }

        public required Guid DepartmentId { get; init; }

        public required string EmploymentType { get; init; }

        public Guid? ManagerId { get; init; }
    }

    private static CreateBody Body(string email, Guid departmentId) => new()
    {
        FirstName = "Ada",
        LastName = "Okafor",
        Email = email,
        Phone = "08012345678",
        JobTitle = "Engineer",
        DepartmentId = departmentId,
        EmploymentType = nameof(EmploymentType.FullTime),
    };

    // Somebody actually employed, which is what NeedsManagerAsync asks about — a Pending
    // record is not in post and would not trip the rule.
    private static async Task<Guid> InPostAsync(ServiceProvider provider, Guid departmentId)
    {
        EmployeeResult boss = await provider.CreateScope().ServiceProvider
            .GetRequiredService<IEmployeeService>()
            .CreateAsync(new EmployeeRequest
            {
                FirstName = "Bola",
                LastName = "Eze",
                Email = "boss@acme.com",
                Phone = "08087654321",
                JobTitle = "Head of Engineering",
                DepartmentId = departmentId,
                EmploymentType = EmploymentType.FullTime,
                Status = EmployeeStatus.Active,
            });

        Assert.True(boss.Succeeded, boss.Outcome.ToString());

        return boss.Employee!.Id;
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

        ServiceProvider provider = fixture.BuildProvider();

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId =
            registration.TenantId;

        DepartmentResult department = await provider.CreateScope().ServiceProvider
            .GetRequiredService<IDepartmentService>()
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" });

        ApiFactory api = new(fixture.ConnectionString!)
        {
            ActingAs = registration.UserId,
            ActingTenant = registration.TenantId,

            // The owner, who has no employee record of their own.
            ActingEmployee = null,
        };

        return (api, department.Department!.Id, provider);
    }
}
