using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Common;
using Motee.Application.Employees;
using Motee.Application.Organisation;
using Motee.Domain.Authorization;
using Motee.Domain.Common;
using Motee.Domain.Contracts;
using Motee.Domain.Employees;
using Motee.Domain.Organisation;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Persistence;

namespace Motee.Tests.Integration;

[Collection(PostgresCollection.Name)]
public class EmployeeServiceTests(PostgresFixture fixture)
{
    private async Task<(Guid TenantId, Guid DepartmentId, ServiceProvider Provider)> ArrangeAsync()
    {
        await fixture.ResetAsync();

        Guid tenantId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext())
        {
            seed.Tenants.Add(new Tenant
            {
                Id = tenantId,
                Name = "Acme",
                Slug = $"acme-{tenantId:N}",
                CountryCode = CountryCode.Nigeria,
            });

            await seed.SaveChangesAsync();
        }

        ServiceProvider provider = fixture.BuildProvider();
        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = tenantId;

        DepartmentResult department = await provider.CreateScope().ServiceProvider
            .GetRequiredService<IDepartmentService>()
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" });

        return (tenantId, department.Department!.Id, provider);
    }

    private static IEmployeeService Service(ServiceProvider provider) =>
        provider.CreateScope().ServiceProvider.GetRequiredService<IEmployeeService>();

    private static EmployeeRequest Request(
        Guid departmentId,
        string email = "ada@acme.com",
        string firstName = "Ada",
        Guid? managerId = null,
        string? employeeNumber = null,
        DateOnly? startDate = null,
        WorkMode? workMode = null,
        EmploymentType employmentType = EmploymentType.FullTime) => new()
    {
        StartDate = startDate,
        WorkMode = workMode,
        FirstName = firstName,
        LastName = "Okafor",
        Email = email,
        Phone = "08012345678",
        JobTitle = "Engineer",
        DepartmentId = departmentId,
        EmploymentType = employmentType,
        ManagerId = managerId,
        EmployeeNumber = employeeNumber,
        EmergencyContactName = "Bola Okafor",
        EmergencyContactRelationship = "Sister",
        EmergencyContactPhone = "08087654321",
    };

    private static EmployeeQuery AllScope() => new() { Scope = DataScope.Everything };

    // The address that outlives the job. Email is the one they sign in with and
    // work_email closes on their last day, so neither is somewhere to send a P45.
    [SkippableFact]
    public async Task KeepsAPersonalEmailApartFromTheSignInOne()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        EmployeeResult created = await Service(owned).CreateAsync(
            Request(departmentId) with { PersonalEmail = "ada.okafor@gmail.com" });

        Assert.True(created.Succeeded, created.Outcome.ToString());
        Assert.Equal("ada.okafor@gmail.com", created.Employee!.PersonalEmail);
        Assert.Equal("ada@acme.com", created.Employee.Email);

        EmployeeDto? read = await Service(owned).GetAsync(created.Employee.Id);

        Assert.Equal("ada.okafor@gmail.com", read!.PersonalEmail);
    }

    // Notice is a contract term and is read from the contract, not stored twice.
    [SkippableFact]
    public async Task ReadsTheNoticePeriodOffTheContractInForce()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (Guid tenantId, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid id = (await Service(owned).CreateAsync(Request(departmentId))).Employee!.Id;

        // Nobody with no contract has a notice period, rather than nought days of one.
        Assert.Null((await Service(owned).GetAsync(id))!.NoticePeriodDays);

        await using (MoteeDbContext seed = fixture.CreateContext(tenantId))
        {
            seed.Contracts.Add(new Contract
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                EmployeeId = id,
                Title = "Employment contract",
                ContractType = ContractType.Employment,
                Status = ContractStatus.Active,
                StartDate = new DateOnly(2026, 1, 1),
                NoticePeriodDays = 90,
                Currency = "NGN",
            });

            // A draft is not in force, so it must not be the figure that comes back.
            seed.Contracts.Add(new Contract
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                EmployeeId = id,
                Title = "Next year's terms",
                ContractType = ContractType.Employment,
                Status = ContractStatus.Draft,
                StartDate = new DateOnly(2027, 1, 1),
                NoticePeriodDays = 30,
                Currency = "NGN",
            });

            await seed.SaveChangesAsync();
        }

        Assert.Equal(90, (await Service(owned).GetAsync(id))!.NoticePeriodDays);
    }

    [SkippableFact]
    public async Task CreatesAnEmployee()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        EmployeeResult result = await Service(owned).CreateAsync(Request(departmentId));

        Assert.True(result.Succeeded, result.Outcome.ToString());
        Assert.Equal("Ada Okafor", result.Employee!.FullName);
        Assert.Equal("Engineering", result.Employee.Department);
        Assert.Equal(EmploymentType.FullTime, result.Employee.EmploymentType);
        Assert.Equal("Bola Okafor", result.Employee.EmergencyContactName);
        Assert.Equal(EmployeeStatus.Pending, result.Employee.Status);
    }

    [SkippableFact]
    public async Task RefusesADuplicateEmail()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        await Service(owned).CreateAsync(Request(departmentId));

        Assert.Equal(
            EmployeeOutcome.DuplicateEmail,
            (await Service(owned).CreateAsync(Request(departmentId, email: "ADA@acme.com"))).Outcome);
    }

    [SkippableFact]
    public async Task RefusesADuplicateEmployeeNumber()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        await Service(owned).CreateAsync(Request(departmentId, employeeNumber: "EMP-001"));

        Assert.Equal(
            EmployeeOutcome.DuplicateEmployeeNumber,
            (await Service(owned).CreateAsync(
                Request(departmentId, email: "bola@acme.com", employeeNumber: "EMP-001"))).Outcome);
    }

    // The tenant filter makes this a cross-tenant check as well: another company's
    // department is not visible, so it reads as unknown rather than forbidden.
    [SkippableFact]
    public async Task RefusesAnUnknownDepartment()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, _, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Assert.Equal(
            EmployeeOutcome.UnknownDepartment,
            (await Service(owned).CreateAsync(Request(Guid.NewGuid()))).Outcome);
    }

    [SkippableFact]
    public async Task RefusesAnUnknownManager()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Assert.Equal(
            EmployeeOutcome.UnknownManager,
            (await Service(owned).CreateAsync(Request(departmentId, managerId: Guid.NewGuid()))).Outcome);
    }

    [SkippableFact]
    public async Task NobodyCanReportToThemselves()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid id = (await Service(owned).CreateAsync(Request(departmentId))).Employee!.Id;

        Assert.Equal(
            EmployeeOutcome.ManagerCycle,
            (await Service(owned).UpdateAsync(id, Request(departmentId, managerId: id))).Outcome);
    }

    // A closed loop would make every hierarchy walk — approval routing, org chart,
    // Team scope — run forever.
    [SkippableFact]
    public async Task AManagerCannotBeMovedUnderTheirOwnReport()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid bossId = (await Service(owned).CreateAsync(Request(departmentId))).Employee!.Id;

        Guid reportId = (await Service(owned).CreateAsync(
            Request(departmentId, email: "bola@acme.com", firstName: "Bola", managerId: bossId)))
            .Employee!.Id;

        Guid grandchildId = (await Service(owned).CreateAsync(
            Request(departmentId, email: "chidi@acme.com", firstName: "Chidi", managerId: reportId)))
            .Employee!.Id;

        Assert.Equal(
            EmployeeOutcome.ManagerCycle,
            (await Service(owned).UpdateAsync(bossId, Request(departmentId, managerId: grandchildId))).Outcome);
    }

    [SkippableFact]
    public async Task CountsDirectReports()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid bossId = (await Service(owned).CreateAsync(Request(departmentId))).Employee!.Id;

        await Service(owned).CreateAsync(
            Request(departmentId, email: "bola@acme.com", firstName: "Bola", managerId: bossId));
        await Service(owned).CreateAsync(
            Request(departmentId, email: "chidi@acme.com", firstName: "Chidi", managerId: bossId));

        EmployeeDto boss = (await Service(owned).GetAsync(bossId))!;

        Assert.Equal(2, boss.DirectReportCount);
    }

    [SkippableFact]
    public async Task ResolvesTheManagersName()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid bossId = (await Service(owned).CreateAsync(Request(departmentId))).Employee!.Id;

        EmployeeResult report = await Service(owned).CreateAsync(
            Request(departmentId, email: "bola@acme.com", firstName: "Bola", managerId: bossId));

        Assert.Equal("Ada Okafor", report.Employee!.ManagerName);
    }

    [SkippableFact]
    public async Task SearchesAcrossNameAndEmail()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        await Service(owned).CreateAsync(Request(departmentId));
        await Service(owned).CreateAsync(
            Request(departmentId, email: "bola@globex.com", firstName: "Bola"));

        Assert.Single((await Service(owned).ListAsync(AllScope() with { Search = "ada" })).Items);
        Assert.Single((await Service(owned).ListAsync(AllScope() with { Search = "globex" })).Items);
        Assert.Equal(2, ((await Service(owned).ListAsync(AllScope() with { Search = "o" })).Items).Count);
    }

    [SkippableFact]
    public async Task FiltersByStartDateRange()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        await Service(owned).CreateAsync(
            Request(departmentId, startDate: new DateOnly(2024, 1, 15)));
        await Service(owned).CreateAsync(
            Request(departmentId, email: "bola@acme.com", firstName: "Bola",
                startDate: new DateOnly(2025, 6, 1)));

        EmployeeQuery inRange = AllScope() with
        {
            StartedFrom = new DateOnly(2025, 1, 1),
            StartedTo = new DateOnly(2025, 12, 31),
        };

        Assert.Equal("Bola Okafor", (await Service(owned).ListAsync(inRange)).Items.Single().Name);
    }

    // Either end alone: "everyone who joined since April" has no upper bound.
    [SkippableFact]
    public async Task AnOpenEndedRangeFiltersFromOneSideOnly()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        await Service(owned).CreateAsync(
            Request(departmentId, startDate: new DateOnly(2024, 1, 15)));
        await Service(owned).CreateAsync(
            Request(departmentId, email: "bola@acme.com", firstName: "Bola",
                startDate: new DateOnly(2025, 6, 1)));

        Assert.Single((await Service(owned)
            .ListAsync(AllScope() with { StartedFrom = new DateOnly(2025, 1, 1) })).Items);
        Assert.Single((await Service(owned)
            .ListAsync(AllScope() with { StartedTo = new DateOnly(2024, 12, 31) })).Items);
    }

    // Both ends are inclusive, so a range that names someone's exact start date
    // includes them.
    [SkippableFact]
    public async Task TheRangeIncludesItsOwnBoundaries()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        DateOnly started = new(2025, 6, 1);
        await Service(owned).CreateAsync(Request(departmentId, startDate: started));

        Assert.Single((await Service(owned)
            .ListAsync(AllScope() with { StartedFrom = started, StartedTo = started })).Items);
    }

    // Otherwise a range would quietly include everyone whose paperwork is incomplete.
    [SkippableFact]
    public async Task AnEmployeeWithNoStartDateIsOutsideEveryRange()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        await Service(owned).CreateAsync(Request(departmentId, startDate: null));

        Assert.Empty((await Service(owned)
            .ListAsync(AllScope() with { StartedFrom = new DateOnly(2000, 1, 1) })).Items);
        Assert.Empty((await Service(owned)
            .ListAsync(AllScope() with { StartedTo = new DateOnly(2099, 1, 1) })).Items);
        Assert.Single((await Service(owned).ListAsync(AllScope())).Items);
    }

    [SkippableFact]
    public async Task FiltersByEmploymentType()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        await Service(owned).CreateAsync(
            Request(departmentId, employmentType: EmploymentType.FullTime));
        await Service(owned).CreateAsync(
            Request(departmentId, email: "bola@acme.com", firstName: "Bola",
                employmentType: EmploymentType.Contract));

        Assert.Equal("Bola Okafor", (await Service(owned).ListAsync(
            AllScope() with { EmploymentType = EmploymentType.Contract })).Items.Single().Name);
    }

    [SkippableFact]
    public async Task FiltersByWorkMode()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        await Service(owned).CreateAsync(Request(departmentId, workMode: WorkMode.Remote));
        await Service(owned).CreateAsync(
            Request(departmentId, email: "bola@acme.com", firstName: "Bola",
                workMode: WorkMode.Onsite));

        Assert.Equal("Ada Okafor", (await Service(owned).ListAsync(
            AllScope() with { WorkMode = WorkMode.Remote })).Items.Single().Name);
    }

    // Nobody recorded a work mode for them, so they are not an answer to "who is
    // remote" — the same rule as the start-date range.
    [SkippableFact]
    public async Task AnEmployeeWithNoWorkModeMatchesNoWorkModeFilter()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        await Service(owned).CreateAsync(Request(departmentId, workMode: null));

        Assert.Empty((await Service(owned)
            .ListAsync(AllScope() with { WorkMode = WorkMode.Onsite })).Items);
        Assert.Single((await Service(owned).ListAsync(AllScope())).Items);
    }

    // The search box offers department, so searching one has to find its people even
    // though the name lives on another table.
    [SkippableFact]
    public async Task SearchAlsoMatchesTheDepartmentName()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid finance = (await owned.CreateScope().ServiceProvider
            .GetRequiredService<IDepartmentService>()
            .CreateAsync(new DepartmentRequest { Name = "Finance", Code = "FIN" }))
            .Department!.Id;

        await Service(owned).CreateAsync(Request(departmentId));
        await Service(owned).CreateAsync(
            Request(finance, email: "bola@acme.com", firstName: "Bola"));

        Assert.Equal("Bola Okafor",
            (await Service(owned).ListAsync(AllScope() with { Search = "financ" }))
                .Items.Single().Name);
    }

    // Filters combine rather than replace one another.
    [SkippableFact]
    public async Task FiltersNarrowTogether()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        await Service(owned).CreateAsync(Request(departmentId,
            workMode: WorkMode.Remote, employmentType: EmploymentType.Contract));
        await Service(owned).CreateAsync(Request(departmentId, email: "bola@acme.com",
            firstName: "Bola", workMode: WorkMode.Remote, employmentType: EmploymentType.FullTime));

        Assert.Equal("Ada Okafor", (await Service(owned).ListAsync(AllScope() with
        {
            WorkMode = WorkMode.Remote,
            EmploymentType = EmploymentType.Contract,
        })).Items.Single().Name);
    }

    private static async Task<Guid> Hire(
        ServiceProvider provider,
        Guid departmentId,
        string email,
        EmployeeStatus status,
        string firstName = "Ada",
        Guid? managerId = null)
    {
        Guid id = (await Service(provider).CreateAsync(
                Request(departmentId, email: email, firstName: firstName, managerId: managerId)))
            .Employee!.Id;

        if (status != EmployeeStatus.Pending)
        {
            await Service(provider).ChangeStatusAsync(id, status);
        }

        return id;
    }

    // The staff directory. /employees is the register and is narrowed to the caller's
    // scope, which for an ordinary employee is Self — so until this existed, finding a
    // colleague or naming cover on an approval was impossible from inside the company.
    [SkippableFact]
    public async Task TheDirectoryShowsEverybodyInPost()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid bossId = await Hire(
            owned, departmentId, "boss@acme.com", EmployeeStatus.Active, firstName: "Zainab");

        await Hire(
            owned,
            departmentId,
            "chidi@acme.com",
            EmployeeStatus.Probation,
            firstName: "Chidi",
            managerId: bossId);

        PagedResult<DirectoryEntryDto> directory = await Service(owned)
            .DirectoryAsync(new DirectoryQuery());

        Assert.Equal(2, directory.TotalItems);

        // Sorted by first name, like the register.
        DirectoryEntryDto chidi = directory.Items[0];

        Assert.Equal("Chidi Okafor", chidi.Name);
        Assert.Equal("CO", chidi.Initials);
        Assert.Equal("chidi@acme.com", chidi.Email);
        Assert.Equal("Engineer", chidi.JobTitle);
        Assert.Equal("Engineering", chidi.Department);
        Assert.Equal(bossId, chidi.ManagerId);
        Assert.Equal("Zainab Okafor", chidi.ManagerName);
    }

    // Somebody entered but not yet started is not who works here.
    [SkippableFact]
    public async Task ButNotSomebodyWhoIsNotInPost()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        await Hire(
            owned, departmentId, "here@acme.com", EmployeeStatus.Active, firstName: "Ada");
        await Hire(
            owned, departmentId, "soon@acme.com", EmployeeStatus.Pending, firstName: "Bisi");
        Guid left = await Hire(
            owned, departmentId, "gone@acme.com", EmployeeStatus.Active, firstName: "Chidi");

        // Serving notice is still working here, so they stay listed.
        await Service(owned).ChangeStatusAsync(left, EmployeeStatus.Offboarding);

        Assert.Equal(
            2,
            (await Service(owned).DirectoryAsync(new DirectoryQuery())).TotalItems);

        await Service(owned).ChangeStatusAsync(left, EmployeeStatus.Inactive);

        PagedResult<DirectoryEntryDto> directory = await Service(owned)
            .DirectoryAsync(new DirectoryQuery());

        Assert.Equal("Ada Okafor", Assert.Single(directory.Items).Name);
    }

    // Names and job titles, so somebody can look up a person or a role. Not the email,
    // which would turn the directory into a way of confirming an address that somebody
    // already had a guess at.
    [SkippableFact]
    public async Task TheDirectorySearchesNamesAndRolesButNotEmails()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        await Hire(
            owned, departmentId, "zainab@acme.com", EmployeeStatus.Active, firstName: "Zainab");

        Assert.Single((await Service(owned)
            .DirectoryAsync(new DirectoryQuery { Search = "zain" })).Items);

        Assert.Single((await Service(owned)
            .DirectoryAsync(new DirectoryQuery { Search = "engine" })).Items);

        Assert.Empty((await Service(owned)
            .DirectoryAsync(new DirectoryQuery { Search = "zainab@acme.com" })).Items);
    }

    [SkippableFact]
    public async Task StatsCountEveryStatus()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        await Hire(owned, departmentId, "one@acme.com", EmployeeStatus.Active);
        await Hire(owned, departmentId, "two@acme.com", EmployeeStatus.Active);
        await Hire(owned, departmentId, "three@acme.com", EmployeeStatus.Probation);
        await Hire(owned, departmentId, "four@acme.com", EmployeeStatus.Pending);

        EmployeeStatsDto stats = await Service(owned).StatsAsync(AllScope());

        Assert.Equal(2, Count(stats, EmployeeStatus.Active));
        Assert.Equal(1, Count(stats, EmployeeStatus.Probation));
        Assert.Equal(1, Count(stats, EmployeeStatus.Pending));
        Assert.Equal(4, stats.Headcount);
    }

    // The tab strip renders from this list, so a status nobody is in still needs a
    // row — otherwise the tab disappears rather than showing zero.
    [SkippableFact]
    public async Task EveryStatusAppearsEvenAtZero()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, _, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        EmployeeStatsDto stats = await Service(owned).StatsAsync(AllScope());

        Assert.Equal(Enum.GetValues<EmployeeStatus>().Length, stats.ByStatus.Count);
        Assert.All(stats.ByStatus, entry => Assert.Equal(0, entry.Count));
        Assert.Equal(0, stats.Headcount);
    }

    // Soft-deleted rows keep their tab but are not people who work here.
    [SkippableFact]
    public async Task DeletedRowsAreCountedButExcludedFromHeadcount()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        await Hire(owned, departmentId, "kept@acme.com", EmployeeStatus.Active);
        Guid removed = await Hire(owned, departmentId, "gone@acme.com", EmployeeStatus.Active);

        await Service(owned).ChangeStatusAsync(removed, EmployeeStatus.Deleted);

        EmployeeStatsDto stats = await Service(owned).StatsAsync(AllScope());

        Assert.Equal(1, Count(stats, EmployeeStatus.Deleted));
        Assert.Equal(1, stats.Headcount);
    }

    // A card that counted the whole company while the table under it showed one team
    // would be a leak, not a rounding difference.
    [SkippableFact]
    public async Task StatsAreNarrowedByScopeLikeTheList()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid bossId = await Hire(owned, departmentId, "boss@acme.com", EmployeeStatus.Active);

        await Service(owned).CreateAsync(
            Request(departmentId, email: "report@acme.com", firstName: "Bola", managerId: bossId));
        await Hire(owned, departmentId, "stranger@acme.com", EmployeeStatus.Active);

        EmployeeStatsDto team = await Service(owned).StatsAsync(new EmployeeQuery
        {
            Scope = new DataScope { Kind = DataScopeKind.DirectReports },
            ViewerEmployeeId = bossId,
        });

        // The manager plus one direct report; the third person is not theirs to count.
        Assert.Equal(2, team.Headcount);
    }

    // The cards follow the toolbar, or clicking through to a filtered table shows a
    // different number than the card that was clicked.
    [SkippableFact]
    public async Task StatsHonourTheSameFiltersAsTheList()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (Guid tenantId, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid otherDepartment = (await owned.CreateScope().ServiceProvider
            .GetRequiredService<IDepartmentService>()
            .CreateAsync(new DepartmentRequest { Name = "Finance", Code = "FIN" }))
            .Department!.Id;

        await Hire(owned, departmentId, "eng@acme.com", EmployeeStatus.Active);
        await Hire(owned, otherDepartment, "fin@acme.com", EmployeeStatus.Active);

        EmployeeStatsDto stats = await Service(owned)
            .StatsAsync(AllScope() with { DepartmentId = otherDepartment });

        Assert.Equal(1, stats.Headcount);
        Assert.Equal(1, Count(stats, EmployeeStatus.Active));
    }

    private static int Count(EmployeeStatsDto stats, EmployeeStatus status) =>
        stats.ByStatus.Single(entry => entry.Status == status).Count;

    // A Line Manager who can edit employees must not thereby reach the whole company.
    [SkippableFact]
    public async Task TeamScopeSeesOnlyDirectReportsAndSelf()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid bossId = (await Service(owned).CreateAsync(Request(departmentId))).Employee!.Id;

        await Service(owned).CreateAsync(
            Request(departmentId, email: "bola@acme.com", firstName: "Bola", managerId: bossId));
        await Service(owned).CreateAsync(
            Request(departmentId, email: "chidi@acme.com", firstName: "Chidi"));

        IReadOnlyList<EmployeeListItemDto> visible = (await Service(owned).ListAsync(new EmployeeQuery
        {
            Scope = new DataScope { Kind = DataScopeKind.DirectReports },
            ViewerEmployeeId = bossId,
        })).Items;

        Assert.Equal(["Ada Okafor", "Bola Okafor"], visible.Select(employee => employee.Name).Order());
    }

    [SkippableFact]
    public async Task SelfScopeSeesOnlyTheirOwnRecord()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid id = (await Service(owned).CreateAsync(Request(departmentId))).Employee!.Id;
        await Service(owned).CreateAsync(
            Request(departmentId, email: "bola@acme.com", firstName: "Bola"));

        IReadOnlyList<EmployeeListItemDto> visible = (await Service(owned).ListAsync(new EmployeeQuery
        {
            Scope = new DataScope { Kind = DataScopeKind.Self },
            ViewerEmployeeId = id,
        })).Items;

        Assert.Single(visible);
        Assert.Equal("Ada Okafor", visible[0].Name);
    }

    // PermissionScope.None reaching the service is a bug upstream; it must not read
    // as "everything".
    [SkippableFact]
    public async Task NoScopeSeesNothing()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        await Service(owned).CreateAsync(Request(departmentId));

        Assert.Empty((await Service(owned).ListAsync(new EmployeeQuery { Scope = DataScope.Nothing })).Items);
    }

    [SkippableFact]
    public async Task UpdatesAnEmployee()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid id = (await Service(owned).CreateAsync(Request(departmentId))).Employee!.Id;

        EmployeeResult updated = await Service(owned).UpdateAsync(id, Request(departmentId) with
        {
            JobTitle = "Staff Engineer",
            Status = EmployeeStatus.Active,
            Grade = "L5",
        });

        Assert.True(updated.Succeeded);
        Assert.Equal("Staff Engineer", updated.Employee!.JobTitle);
        Assert.Equal(EmployeeStatus.Active, updated.Employee.Status);
        Assert.Equal("L5", updated.Employee.Grade);
    }

    [SkippableFact]
    public async Task SavingAnEmployeeUnchangedIsAllowed()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid id = (await Service(owned).CreateAsync(Request(departmentId))).Employee!.Id;

        Assert.True((await Service(owned).UpdateAsync(id, Request(departmentId))).Succeeded);
    }

    [SkippableFact]
    public async Task ReportsNotFoundForAnUnknownId()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Assert.Null(await Service(owned).GetAsync(Guid.NewGuid()));
        Assert.Equal(
            EmployeeOutcome.NotFound,
            (await Service(owned).UpdateAsync(Guid.NewGuid(), Request(departmentId))).Outcome);
    }

    [SkippableFact]
    public async Task DepartmentEmployeeCountReflectsCreatedEmployees()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        await Service(owned).CreateAsync(Request(departmentId));

        DepartmentDto department = (await provider.CreateScope().ServiceProvider
            .GetRequiredService<IDepartmentService>()
            .GetAsync(departmentId))!;

        Assert.Equal(1, department.EmployeeCount);
    }

    // ── the door ─────────────────────────────────────────────────────────────

    // Deleting an employee left their password working.
    //
    // Every authentication path reads the membership and never the employee row, so
    // marking somebody Deleted was a change to HR's record of them and to nothing else.
    // Offboarding has always closed the account properly; deleting is the other door
    // into the same room and closed nothing.
    [SkippableTheory]
    [InlineData(EmployeeStatus.Deleted)]
    [InlineData(EmployeeStatus.Inactive)]
    public async Task EndingSomebodysEmploymentClosesTheirAccount(EmployeeStatus status)
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (Guid tenantId, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid employeeId = (await Service(owned).CreateAsync(Request(departmentId))).Employee!.Id;
        Guid userId = await AccountAsync(tenantId, employeeId);

        Assert.True((await Service(owned).ChangeStatusAsync(employeeId, status)).Succeeded);

        TenantMembership membership = await MembershipAsync(tenantId, userId);

        Assert.Equal(MembershipStatus.Suspended, membership.Status);
        Assert.False(TenantMemberships.CanSignIn(membership));
        Assert.NotNull(membership.StatusReason);
        Assert.NotNull(membership.StatusChangedAt);
    }

    // The Deleted tab is a recycle bin and restoring from it is expected, so the door
    // that deleting shut has to open again. Otherwise restoring a record leaves somebody
    // employed and locked out, with no screen that explains why.
    [SkippableFact]
    public async Task RestoringFromTheDeletedTabReopensTheirAccount()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (Guid tenantId, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid employeeId = (await Service(owned).CreateAsync(Request(departmentId))).Employee!.Id;
        Guid userId = await AccountAsync(tenantId, employeeId);

        await Service(owned).ChangeStatusAsync(employeeId, EmployeeStatus.Deleted);
        Assert.True(
            (await Service(owned).ChangeStatusAsync(employeeId, EmployeeStatus.Active)).Succeeded);

        TenantMembership membership = await MembershipAsync(tenantId, userId);

        Assert.Equal(MembershipStatus.Active, membership.Status);
        Assert.True(TenantMemberships.CanSignIn(membership));
        Assert.Null(membership.StatusReason);
    }

    // A membership barred for a reason of its own is not employment's to lift. Somebody
    // locked while an investigation runs, deleted and then restored, keeps the lock —
    // which is only true because closing refuses to rewrite a door that is already shut.
    // Without that guard, delete would turn the lock into a suspension and restore would
    // then lift it.
    [SkippableFact]
    public async Task RestoringLeavesAnInvestigationLockAlone()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (Guid tenantId, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid employeeId = (await Service(owned).CreateAsync(Request(departmentId))).Employee!.Id;
        Guid userId = await AccountAsync(tenantId, employeeId);

        await ShutAsync(tenantId, userId, MembershipStatus.Locked, "Under investigation");

        await Service(owned).ChangeStatusAsync(employeeId, EmployeeStatus.Deleted);
        await Service(owned).ChangeStatusAsync(employeeId, EmployeeStatus.Active);

        TenantMembership membership = await MembershipAsync(tenantId, userId);

        Assert.Equal(MembershipStatus.Locked, membership.Status);
        Assert.Equal("Under investigation", membership.StatusReason);
    }

    // The same lock, the other way round: shutting a door that is already shut must not
    // rewrite why. Without this, deleting and then taking somebody back on would lift an
    // investigation lock by turning it into a suspension first.
    [SkippableFact]
    public async Task ClosingAnAlreadyBarredAccountKeepsTheOriginalReason()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (Guid tenantId, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid employeeId = (await Service(owned).CreateAsync(Request(departmentId))).Employee!.Id;
        Guid userId = await AccountAsync(tenantId, employeeId);

        await ShutAsync(tenantId, userId, MembershipStatus.Locked, "Under investigation");

        await Service(owned).ChangeStatusAsync(employeeId, EmployeeStatus.Deleted);

        TenantMembership membership = await MembershipAsync(tenantId, userId);

        Assert.Equal(MembershipStatus.Locked, membership.Status);
        Assert.Equal("Under investigation", membership.StatusReason);
    }

    // A leaver stays a leaver, deliberately: rehiring is a new record or an explicit
    // reinstatement, not a status change. So the account stays shut too, and there is no
    // path here that reopens it — which is the intended answer rather than a gap.
    [SkippableFact]
    public async Task ALeaverCannotBeMovedBackToActive()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid employeeId = (await Service(owned).CreateAsync(Request(departmentId))).Employee!.Id;

        await Service(owned).ChangeStatusAsync(employeeId, EmployeeStatus.Inactive);

        Assert.Equal(
            EmployeeOutcome.InvalidStatusChange,
            (await Service(owned)
                .ChangeStatusAsync(employeeId, EmployeeStatus.Active)).Outcome);
    }

    // The Restore button is one button for every row in the Deleted tab, so it cannot be
    // the caller who decides what each row goes back to. It sent Active for everybody,
    // and against a leaver that was a rehire the lifecycle refuses to do in one step —
    // with their account reopened on the way through.
    [SkippableFact]
    public async Task RestoringALeaverBringsThemBackALeaverWithTheirAccountStillShut()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (Guid tenantId, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid employeeId = (await Service(owned).CreateAsync(Request(departmentId))).Employee!.Id;
        Guid userId = await AccountAsync(tenantId, employeeId);

        await Service(owned).ChangeStatusAsync(employeeId, EmployeeStatus.Inactive);
        await Service(owned).ChangeStatusAsync(employeeId, EmployeeStatus.Deleted);

        EmployeeResult restored = await Service(owned).RestoreAsync(employeeId);

        Assert.True(restored.Succeeded);
        Assert.Equal(EmployeeStatus.Inactive, restored.Employee!.Status);

        TenantMembership membership = await MembershipAsync(tenantId, userId);

        Assert.Equal(MembershipStatus.Suspended, membership.Status);
        Assert.False(TenantMemberships.CanSignIn(membership));
    }

    // The same button on somebody who was simply deleted by mistake. They come back where
    // they were and their password works again, which is the case Restore exists for.
    //
    // Probation rather than Active on purpose: reopening used to run only on Active, so a
    // probationer restored to probation came back on the system locked out.
    [SkippableFact]
    public async Task RestoringAProbationerPutsThemBackOnProbationWithTheirAccountWorking()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (Guid tenantId, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid employeeId = (await Service(owned).CreateAsync(Request(departmentId))).Employee!.Id;
        Guid userId = await AccountAsync(tenantId, employeeId);

        await Service(owned).ChangeStatusAsync(employeeId, EmployeeStatus.Probation);
        await Service(owned).ChangeStatusAsync(employeeId, EmployeeStatus.Deleted);

        EmployeeResult restored = await Service(owned).RestoreAsync(employeeId);

        Assert.True(restored.Succeeded);
        Assert.Equal(EmployeeStatus.Probation, restored.Employee!.Status);

        TenantMembership membership = await MembershipAsync(tenantId, userId);

        Assert.Equal(MembershipStatus.Active, membership.Status);
        Assert.True(TenantMemberships.CanSignIn(membership));
    }

    // The bin is the one place the lifecycle lets a record leave from freely, because a
    // mistaken delete must not be permanent. That made it the way around every other
    // rule, so moves out of it are measured from what the record was when it went in.
    [SkippableFact]
    public async Task TheDeletedTabIsNotAWayToRehireALeaver()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid employeeId = (await Service(owned).CreateAsync(Request(departmentId))).Employee!.Id;

        await Service(owned).ChangeStatusAsync(employeeId, EmployeeStatus.Inactive);
        await Service(owned).ChangeStatusAsync(employeeId, EmployeeStatus.Deleted);

        Assert.Equal(
            EmployeeOutcome.InvalidStatusChange,
            (await Service(owned)
                .ChangeStatusAsync(employeeId, EmployeeStatus.Active)).Outcome);
    }

    // An account an administrator revoked through User Management was never employment's
    // to reopen. Saving the employee as Active ran the reopen, which found a suspended
    // membership and let them straight back in — and this runs on any save that leaves
    // the status on Active, not only on a deliberate change.
    [SkippableFact]
    public async Task AnAdministratorsRevocationIsNotLiftedByAnEmploymentChange()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (Guid tenantId, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid employeeId = (await Service(owned).CreateAsync(Request(departmentId))).Employee!.Id;
        Guid userId = await AccountAsync(tenantId, employeeId);

        await ShutAsync(tenantId, userId, MembershipStatus.Suspended, "Access revoked by IT");

        Assert.True(
            (await Service(owned)
                .ChangeStatusAsync(employeeId, EmployeeStatus.Active)).Succeeded);

        TenantMembership membership = await MembershipAsync(tenantId, userId);

        Assert.Equal(MembershipStatus.Suspended, membership.Status);
        Assert.Equal("Access revoked by IT", membership.StatusReason);
    }

    // Restricted is the one barred state that can still sign in, so closing an account
    // has to treat it as a door to shut — and reopening has to put the restriction back
    // rather than the restriction's absence. It came back Active with its reason
    // overwritten, which is an investigation quietly called off.
    [SkippableFact]
    public async Task ARestrictedAccountComesBackRestricted()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (Guid tenantId, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid employeeId = (await Service(owned).CreateAsync(Request(departmentId))).Employee!.Id;
        Guid userId = await AccountAsync(tenantId, employeeId);

        await ShutAsync(tenantId, userId, MembershipStatus.Restricted, "Under investigation");

        await Service(owned).ChangeStatusAsync(employeeId, EmployeeStatus.Deleted);

        Assert.Equal(
            MembershipStatus.Suspended, (await MembershipAsync(tenantId, userId)).Status);

        Assert.True((await Service(owned).RestoreAsync(employeeId)).Succeeded);

        TenantMembership membership = await MembershipAsync(tenantId, userId);

        Assert.Equal(MembershipStatus.Restricted, membership.Status);
        Assert.Equal("Under investigation", membership.StatusReason);
    }

    // Refused rather than answered with a cheerful 200. Restore against a record that is
    // not in the bin means the screen and the database disagree about which tab the row
    // is on, and hiding that leaves somebody clicking a button that does nothing.
    [SkippableFact]
    public async Task RestoringAnEmployeeWhoIsNotDeletedIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid employeeId = (await Service(owned).CreateAsync(Request(departmentId))).Employee!.Id;

        Assert.Equal(
            EmployeeOutcome.NotDeleted,
            (await Service(owned).RestoreAsync(employeeId)).Outcome);
    }

    // Records already in the bin when this shipped have nothing recorded to restore to.
    // Nothing can recover it, so they come back Pending: harmless, visibly unfinished,
    // and a status somebody can move on from — unlike Inactive, which reaches nothing.
    [SkippableFact]
    public async Task ARecordDeletedBeforeThisWasRecordedComesBackPending()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (Guid tenantId, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid employeeId = (await Service(owned).CreateAsync(Request(departmentId))).Employee!.Id;

        await Service(owned).ChangeStatusAsync(employeeId, EmployeeStatus.Active);
        await Service(owned).ChangeStatusAsync(employeeId, EmployeeStatus.Deleted);
        await ForgetPriorStatusAsync(tenantId, employeeId);

        EmployeeResult restored = await Service(owned).RestoreAsync(employeeId);

        Assert.True(restored.Succeeded);
        Assert.Equal(EmployeeStatus.Pending, restored.Employee!.Status);
    }

    // Plenty of employee records belong to nobody who signs in, and ending one of those
    // must not fall over looking for an account that was never there.
    [SkippableFact]
    public async Task AnEmployeeWithNoAccountIsDeletedWithoutComplaint()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid employeeId = (await Service(owned).CreateAsync(Request(departmentId))).Employee!.Id;

        Assert.True(
            (await Service(owned)
                .ChangeStatusAsync(employeeId, EmployeeStatus.Deleted)).Succeeded);
    }

    // ── which version you are looking at ──

    [SkippableFact]
    public async Task AnEmployeeSaysWhichVersionYouAreLookingAt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        EmployeeDto created = (await Service(owned).CreateAsync(Request(departmentId))).Employee!;

        Assert.False(string.IsNullOrWhiteSpace(created.RowVersion));

        // On the list as well as the single read, because a form opened from a list row
        // has the version it was opened at and nothing else.
        EmployeeListItemDto listed = Assert.Single(
            (await Service(owned).ListAsync(AllScope())).Items);

        Assert.Equal(created.RowVersion, listed.RowVersion);
        Assert.Equal(
            created.RowVersion,
            (await Service(owned).GetAsync(created.Id))!.RowVersion);
    }

    // The medical tab saves through the employee form, so the version it has to send
    // back is the employee's. Its own record has no version of its own to send.
    [SkippableFact]
    public async Task TheMedicalTabCarriesTheEmployeesVersion()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        EmployeeDto created = (await Service(owned).CreateAsync(
            Request(departmentId) with
            {
                Medical = new MedicalRequest { Allergies = "Peanuts" },
            })).Employee!;

        MedicalDto? medical = await Service(owned).GetMedicalAsync(created.Id);

        Assert.Equal("Peanuts", medical!.Allergies);
        Assert.Equal(created.RowVersion, medical.RowVersion);
    }

    [SkippableFact]
    public async Task SavingAnEmployeeAgainstAVersionThatHasMovedOnIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        EmployeeDto created = (await Service(owned).CreateAsync(Request(departmentId))).Employee!;

        // Somebody else gets there first.
        EmployeeResult theirs = await Service(owned).UpdateAsync(
            created.Id,
            Request(departmentId, firstName: "Adaeze") with { RowVersion = created.RowVersion });

        Assert.True(theirs.Succeeded, theirs.Outcome.ToString());
        Assert.NotEqual(created.RowVersion, theirs.Employee!.RowVersion);

        // And the form that was open before they did.
        Assert.Equal(
            EmployeeOutcome.StaleVersion,
            (await Service(owned).UpdateAsync(
                created.Id,
                Request(departmentId, firstName: "Adanna") with
                {
                    RowVersion = created.RowVersion,
                })).Outcome);

        // Their change stands.
        Assert.Equal("Adaeze Okafor", (await Service(owned).GetAsync(created.Id))!.FullName);
    }

    [SkippableFact]
    public async Task AnEmployeeSaveWithNoVersionIsStillAccepted()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        EmployeeDto created = (await Service(owned).CreateAsync(Request(departmentId))).Employee!;

        Assert.True(
            (await Service(owned)
                .UpdateAsync(created.Id, Request(departmentId, firstName: "Adaeze")))
                .Succeeded);
    }

    private async Task<Guid> AccountAsync(Guid tenantId, Guid employeeId)
    {
        Guid userId = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext(tenantId);

        seed.Users.Add(new Infrastructure.Identity.ApplicationUser
        {
            Id = userId,
            FirstName = "Ada",
            LastName = "Okafor",
            Email = $"ada-{userId:N}@acme.com",
            NormalizedEmail = $"ADA-{userId:N}@ACME.COM",
            EmailConfirmed = true,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        seed.TenantMemberships.Add(new TenantMembership
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            TenantId = tenantId,
            EmployeeId = employeeId,
            Status = MembershipStatus.Active,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();

        return userId;
    }

    private async Task ShutAsync(
        Guid tenantId, Guid userId, MembershipStatus status, string reason)
    {
        await using MoteeDbContext seed = fixture.CreateContext(tenantId);

        TenantMembership membership = await seed.TenantMemberships
            .IgnoreQueryFilters()
            .FirstAsync(row => row.UserId == userId);

        membership.Status = status;
        membership.StatusReason = reason;

        await seed.SaveChangesAsync();
    }

    // Stands in for a record that was already deleted before the column existed. There is
    // no other way to produce one, and it is the state every company's bin is in on the
    // day this ships.
    private async Task ForgetPriorStatusAsync(Guid tenantId, Guid employeeId)
    {
        await using MoteeDbContext seed = fixture.CreateContext(tenantId);

        Employee employee = await seed.Employees.FirstAsync(row => row.Id == employeeId);

        employee.StatusBeforeDeletion = null;

        await seed.SaveChangesAsync();
    }

    private async Task<TenantMembership> MembershipAsync(Guid tenantId, Guid userId)
    {
        await using MoteeDbContext read = fixture.CreateContext(tenantId);

        return await read.TenantMemberships
            .IgnoreQueryFilters()
            .FirstAsync(membership => membership.UserId == userId);
    }
}
