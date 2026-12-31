using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Employees;
using Motee.Application.Organisation;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Domain.Organisation;
using Motee.Infrastructure.Persistence;

namespace Motee.Tests.Integration;

// The company-wide data quality figure.
//
// The tile computed this in the browser from whatever employees were loaded, so a
// company with four hundred people saw an average from a page's worth of them and
// "profiles below target" counted only the ones on screen.
[Collection(PostgresCollection.Name)]
public class WorkforceDataQualityTests(PostgresFixture fixture)
{
    private Guid _tenantId;
    private Guid _departmentId;

    private async Task<ServiceProvider> ArrangeAsync(string country = "NG")
    {
        await fixture.ResetAsync();

        RegisterTenantResult registration = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Owner",
            LastName = "Bello",
            Email = "owner@acme.com",
            CompanyName = "Acme Corporation",
            Password = "correct-horse",
            CountryCode = country,
        });

        Assert.True(registration.Succeeded, string.Join("; ", registration.Errors));

        _tenantId = registration.TenantId;

        ServiceProvider provider = fixture.BuildProvider();
        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;

        _departmentId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" }))
            .Department!.Id;

        return provider;
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private async Task<Guid> HireAsync(
        ServiceProvider provider,
        string first,
        EmployeeStatus status = EmployeeStatus.Active,
        bool fillTheProfile = false)
    {
        EmployeeResult created = await Resolve<IEmployeeService>(provider).CreateAsync(
            new EmployeeRequest
            {
                FirstName = first,
                LastName = "Okafor",
                Email = $"{first.ToLowerInvariant()}@acme.com",
                Phone = "08012345678",
                JobTitle = "Engineer",
                DepartmentId = _departmentId,
                EmploymentType = EmploymentType.FullTime,
                Status = status,
            });

        Assert.True(created.Succeeded, created.Outcome.ToString());

        Guid id = created.Employee!.Id;

        if (fillTheProfile)
        {
            await FillAsync(id);
        }

        return id;
    }

    // Enough of a record to clear the personal-information checks, which is what makes
    // the difference between two profiles visible in an average.
    private async Task FillAsync(Guid employeeId)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        Employee person = await seed.Employees.FindAsync(employeeId)
            ?? throw new InvalidOperationException("Seeded employee is missing.");

        person.DateOfBirth = new DateOnly(1990, 4, 18);
        person.Gender = "Female";
        person.Nationality = "Nigerian";
        person.MaritalStatus = "Single";
        person.Address = "12 Allen Avenue";
        person.State = "Lagos";
        person.EmergencyContactName = "Ngozi Okafor";
        person.EmergencyContactPhone = "08098765432";

        seed.EmployeeBankDetails.Add(new EmployeeBankDetails
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            EmployeeId = employeeId,
            BankName = "GTBank",
            AccountNumber = "0123456789",
            UpdatedAt = DateTimeOffset.UtcNow,
        });

        seed.EmployeeIdentityDocuments.Add(new EmployeeIdentityDocuments
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            EmployeeId = employeeId,
            NationalIdNumber = "12345678901",
            TaxIdNumber = "TIN-001",
            PensionId = "PEN-001",
            UpdatedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();
    }

    [SkippableFact]
    public async Task AnEmptyCompanyIsCompleteRatherThanNoughtPerCent()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        DataQualityDto quality = await Resolve<IWorkforceDataQualityService>(provider)
            .SummaryAsync(Viewer.Everything);

        // A company with no employees has no incomplete records. Showing 0% on its first
        // day reads as a failure rather than an empty state.
        Assert.Equal(0, quality.Summary.Profiles);
        Assert.Equal(100, quality.Summary.AverageCompletion);
        Assert.Equal(0, quality.Summary.BelowTarget);
        Assert.Empty(quality.Rows);
    }

    [SkippableFact]
    public async Task TheFigureCoversEverybodyRatherThanWhoeverWasLoaded()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", fillTheProfile: true);
        await HireAsync(provider, "Ben");
        await HireAsync(provider, "Cara");

        DataQualityDto quality = await Resolve<IWorkforceDataQualityService>(provider)
            .SummaryAsync(Viewer.Everything);

        Assert.Equal(3, quality.Summary.Profiles);
        Assert.Equal(ProfileCompletion.Target, quality.Summary.Target);

        // Nobody here has uploaded anything, so every profile is short of a document.
        Assert.Equal(3, quality.Summary.MissingDocuments);
        Assert.Equal(3, quality.Summary.BelowTarget);
    }

    [SkippableFact]
    public async Task AFullerProfileScoresHigherThanAnEmptyOne()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid ada = await HireAsync(provider, "Ada", fillTheProfile: true);
        Guid ben = await HireAsync(provider, "Ben");

        IWorkforceDataQualityService quality = Resolve<IWorkforceDataQualityService>(provider);

        int adas = (await quality.ForAsync(ada, Viewer.Everything))!.Score;
        int bens = (await quality.ForAsync(ben, Viewer.Everything))!.Score;

        Assert.True(adas > bens, $"Ada {adas}%, Ben {bens}%");
    }

    [SkippableFact]
    public async Task TheLeastCompleteComeFirstSoTheCapTakesTheOnesWorthChasing()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", fillTheProfile: true);
        Guid ben = await HireAsync(provider, "Ben");

        DataQualityDto quality = await Resolve<IWorkforceDataQualityService>(provider)
            .SummaryAsync(Viewer.Everything, lowest: 1);

        EmployeeCompletionRowDto row = Assert.Single(quality.Rows);

        Assert.Equal(ben, row.EmployeeId);

        // Still counted in the summary, which is the point of capping the list rather
        // than the query: the tile shows three names and the average covers everybody.
        Assert.Equal(2, quality.Summary.Profiles);
    }

    [SkippableFact]
    public async Task ALeaverStopsCountingAgainstTheCompany()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", fillTheProfile: true);
        await HireAsync(provider, "Ben", EmployeeStatus.Inactive);

        DataQualityDto quality = await Resolve<IWorkforceDataQualityService>(provider)
            .SummaryAsync(Viewer.Everything);

        // Counting somebody's unfinished profile after they go would make the figure
        // worse every time anybody left.
        Assert.Equal(1, quality.Summary.Profiles);
        Assert.DoesNotContain(quality.Rows, row => row.FullName.StartsWith("Ben", StringComparison.Ordinal));
    }

    [SkippableFact]
    public async Task AJoinerIsCountedWhileTheGapIsStillCheapToClose()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", EmployeeStatus.Pending);
        await HireAsync(provider, "Ben", EmployeeStatus.Onboarded);

        DataQualityDto quality = await Resolve<IWorkforceDataQualityService>(provider)
            .SummaryAsync(Viewer.Everything);

        // The half-filled joiner record is exactly what this is for. Excluding them
        // would hide the gap until it is somebody's second year.
        Assert.Equal(2, quality.Summary.Profiles);
    }

    [SkippableFact]
    public async Task EachRowNamesThePersonAndWhereTheyWork()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada");

        EmployeeCompletionRowDto row = Assert.Single(
            (await Resolve<IWorkforceDataQualityService>(provider).SummaryAsync(Viewer.Everything))
                .Rows);

        Assert.Equal("Ada Okafor", row.FullName);
        Assert.Equal("Engineering", row.DepartmentName);
        Assert.Equal("Engineer", row.JobTitle);

        // The to-do list, not a verdict.
        Assert.NotEmpty(row.Completion.Missing);
        Assert.All(row.Completion.Missing, check => Assert.NotEmpty(check.Detail));
    }

    [SkippableFact]
    public async Task SomebodyOutOfReachIsNeitherCountedNorNamed()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid ada = await HireAsync(provider, "Ada");
        await HireAsync(provider, "Ben");

        IWorkforceDataQualityService quality = Resolve<IWorkforceDataQualityService>(provider);

        // This names people and links to their records, so it can be no broader than the
        // register itself.
        DataQualityDto theirs = await quality.SummaryAsync(Viewer.Themselves(ada));

        Assert.Equal(1, theirs.Summary.Profiles);
        Assert.Equal(ada, Assert.Single(theirs.Rows).EmployeeId);

        Assert.Null(await quality.ForAsync(
            (await quality.SummaryAsync(Viewer.Everything)).Rows
                .First(row => row.EmployeeId != ada).EmployeeId,
            Viewer.Themselves(ada)));
    }

    [SkippableFact]
    public async Task ABritishCompanyIsScoredOnRightToWorkAndNotOnGuarantors()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync("GB");

        Guid ada = await HireAsync(provider, "Ada");

        ProfileCompletionDto completion = (await Resolve<IWorkforceDataQualityService>(provider)
            .ForAsync(ada, Viewer.Everything))!;

        Assert.Contains(completion.Checks, check => check.Key == "doc-rtw");
        Assert.DoesNotContain(completion.Checks, check => check.Key == "guarantors");
    }

    [SkippableFact]
    public async Task SomebodyWhoDoesNotWorkHereHasNoProfileToScore()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Null(await Resolve<IWorkforceDataQualityService>(provider)
            .ForAsync(Guid.NewGuid(), Viewer.Everything));
    }
}
