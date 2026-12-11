using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Employees;
using Motee.Application.Organisation;
using Motee.Domain.Common;
using Motee.Domain.Organisation;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Integration;

namespace Motee.Tests.Api;

// What somebody invited through HR → Onboarding → Send Invite can actually do.
//
// That screen sends name, email, job title, department, employment type and start date.
// It has no access level field, so every joiner through it arrives on the Employee level
// — the self-service floor, which reaches their own record and nothing else. The company
// setup wizard's first-employee step does have a picker; the HR one does not.
//
// Written because the answer kept being discovered the hard way: the account signs in,
// the dashboard renders, and then every HR screen answers 403. It is the product working
// as built, and it looks exactly like a permissions bug. These two tests state which it
// is, so the next person asking does not have to find out by onboarding somebody.
[Collection(PostgresCollection.Name)]
public class InvitedWithoutALevelTests(PostgresFixture fixture)
{
    [SkippableFact]
    public async Task TheyReachTheirOwnRecord()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        using ApiFactory api = await OnboardAsync();

        HttpResponseMessage response = await api.CreateClient()
            .GetAsync("/api/v1/employees?page=1&pageSize=5");

        // 200, not 403: SelfServicePolicy grants View at Self scope to every signed-in
        // employee, so the list answers with them in it. This is why the account looks
        // like it works.
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [SkippableFact]
    public async Task TheyAreRefusedEverythingAnHrAdminNeeds()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        using ApiFactory api = await OnboardAsync();

        HttpClient client = api.CreateClient();

        foreach (string route in (string[])[
            // Settings and the people admin: the two places an HR Admin lives, and
            // both plain GETs so a 405 cannot be mistaken for a refusal.
            "/api/v1/access-levels",
            "/api/v1/users",
        ])
        {
            HttpResponseMessage response = await client.GetAsync(route);

            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }
    }

    // The other half of the answer: whoever registers the company holds nothing either,
    // and reaches everything. The owner bypasses the permission check rather than being
    // granted a level, which is why registering and then testing as yourself never shows
    // the problem an invited colleague hits immediately.
    [SkippableFact]
    public async Task WhoeverRegisteredTheCompanyIsRefusedNothing()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await fixture.ResetAsync();

        RegisterTenantResult registration = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Bola",
            LastName = "Okafor",
            Email = "bola@acme.com",
            CompanyName = "Acme Corporation",
            Password = "correct-horse",
            CountryCode = CountryCode.Nigeria.Value,
        });

        using ApiFactory api = new(fixture.ConnectionString!)
        {
            ActingAs = registration.UserId,
            ActingTenant = registration.TenantId,

            // No employee record of their own, which is the ordinary case for an owner.
            ActingEmployee = null,
        };

        HttpResponseMessage response = await api.CreateClient().GetAsync("/api/v1/access-levels");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // Register, invite exactly as the HR screen does — no access level — and accept.
    private async Task<ApiFactory> OnboardAsync()
    {
        await fixture.ResetAsync();

        RegisterTenantResult registration = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Bola",
            LastName = "Okafor",
            Email = "bola@acme.com",
            CompanyName = "Acme Corporation",
            Password = "correct-horse",
            CountryCode = CountryCode.Nigeria.Value,
        });

        await using ServiceProvider provider = fixture.BuildProvider();

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId =
            registration.TenantId;

        DepartmentResult department = await provider.CreateScope().ServiceProvider
            .GetRequiredService<IDepartmentService>()
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" });

        IEmployeeInvitationService invitations = provider.CreateScope().ServiceProvider
            .GetRequiredService<IEmployeeInvitationService>();

        InviteResult invited = await invitations.InviteAsync(new InviteRequest
        {
            FirstName = "Ada",
            LastName = "Okafor",
            Email = "ada@acme.com",
            JobTitle = "Engineer",
            DepartmentId = department.Department!.Id,
            EmploymentType = EmploymentType.FullTime,
            StartDate = new DateOnly(2026, 9, 1),
        });

        Assert.True(invited.Succeeded, invited.Outcome.ToString());

        AcceptInviteResult accepted = await invitations.AcceptAsync(
            invited.Token!,
            new AcceptInviteRequest
            {
                Password = "correct-horse",
                Phone = "08012345678",
                Nationality = "Nigerian",
                EmergencyContactName = "Bola Okafor",
                EmergencyContactRelationship = "Sister",
                EmergencyContactPhone = "08087654321",
            });

        Assert.True(accepted.Succeeded, accepted.Outcome.ToString());

        await using MoteeDbContext read = fixture.CreateContext();

        Guid userId = await read.Users
            .IgnoreQueryFilters()
            .Where(user => user.NormalizedEmail == "ADA@ACME.COM")
            .Select(user => user.Id)
            .FirstAsync();

        return new ApiFactory(fixture.ConnectionString!)
        {
            ActingAs = userId,
            ActingTenant = registration.TenantId,
            ActingEmployee = invited.Employee!.Id,
        };
    }
}
