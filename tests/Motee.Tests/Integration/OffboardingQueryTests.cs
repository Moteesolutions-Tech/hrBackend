using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Common;
using Motee.Application.Employees;
using Motee.Application.Offboarding;
using Motee.Application.Organisation;
using Motee.Domain.Employees;
using Motee.Domain.Offboarding;
using Motee.Domain.Organisation;

namespace Motee.Tests.Integration;

// Narrowing the leavers register to one person.
//
// The register is read whole by the Offboarding screen and by one tile on an
// employee's profile, and only the screen had a filter for it. The profile was
// pulling every leaver the company has ever had and matching in the browser,
// which is a page of data to answer a question about one row.
//
// Written before the filter.
[Collection(PostgresCollection.Name)]
public class OffboardingQueryTests(PostgresFixture fixture)
{
    private Guid _leaverId;
    private Guid _stayerId;

    private async Task<ServiceProvider> ArrangeAsync()
    {
        await fixture.ResetAsync();

        RegisterTenantResult registration = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Ada",
            LastName = "Okafor",
            Email = "ada@acme.com",
            CompanyName = "Acme Corporation",
            Password = "correct-horse",
            CountryCode = "NG",
        });

        Assert.True(registration.Succeeded, string.Join("; ", registration.Errors));

        ServiceProvider provider = fixture.BuildProvider();
        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = registration.TenantId;

        Guid departmentId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" }))
            .Department!.Id;

        _leaverId = await EmployeeAsync(provider, "Bola", "bola@acme.com", departmentId);
        _stayerId = await EmployeeAsync(provider, "Chidi", "chidi@acme.com", departmentId);

        IOffboardingService offboarding = Resolve<IOffboardingService>(provider);

        foreach (Guid employeeId in new[] { _leaverId, _stayerId })
        {
            OffboardingResult started = await offboarding.InitiateAsync(
                new InitiateOffboardingRequest
                {
                    EmployeeId = employeeId,
                    ExitReason = ExitReason.Resignation,
                    LastWorkingDate = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(30),
                });

            Assert.True(started.Succeeded, started.Outcome.ToString());
        }

        return provider;
    }

    private static async Task<Guid> EmployeeAsync(
        ServiceProvider provider,
        string firstName,
        string email,
        Guid departmentId) =>
        (await Resolve<IEmployeeService>(provider).CreateAsync(new EmployeeRequest
        {
            FirstName = firstName,
            LastName = "Okafor",
            Email = email,
            Phone = "08012345678",
            JobTitle = "Engineer",
            DepartmentId = departmentId,
            EmploymentType = EmploymentType.FullTime,
            Status = EmployeeStatus.Active,
        })).Employee!.Id;

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    [SkippableFact]
    public async Task TheRegisterNarrowsToOnePerson()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        PagedResult<OffboardingListItemDto> theirs = await Resolve<IOffboardingService>(provider)
            .ListAsync(new OffboardingQuery { EmployeeId = _leaverId });

        OffboardingListItemDto only = Assert.Single(theirs.Items);

        Assert.Equal(_leaverId, only.EmployeeId);
        Assert.Equal(1, theirs.TotalItems);
    }

    [SkippableFact]
    public async Task WithoutTheFilterTheWholeRegisterComesBack()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        PagedResult<OffboardingListItemDto> everybody = await Resolve<IOffboardingService>(provider)
            .ListAsync(new OffboardingQuery());

        Assert.Equal(2, everybody.TotalItems);
    }

    // Somebody who is not leaving has no record, which is a different answer from
    // "this filter did nothing".
    [SkippableFact]
    public async Task AnEmployeeWithNoRecordComesBackEmpty()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        PagedResult<OffboardingListItemDto> none = await Resolve<IOffboardingService>(provider)
            .ListAsync(new OffboardingQuery { EmployeeId = Guid.NewGuid() });

        Assert.Empty(none.Items);
        Assert.Equal(0, none.TotalItems);
    }
}
