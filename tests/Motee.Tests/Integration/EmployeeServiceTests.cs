using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Employees;
using Motee.Application.Organisation;
using Motee.Domain.Authorization;
using Motee.Domain.Common;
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
        EmployeeStatus status)
    {
        Guid id = (await Service(provider).CreateAsync(Request(departmentId, email: email)))
            .Employee!.Id;

        if (status != EmployeeStatus.Pending)
        {
            await Service(provider).ChangeStatusAsync(id, status);
        }

        return id;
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

    private async Task<TenantMembership> MembershipAsync(Guid tenantId, Guid userId)
    {
        await using MoteeDbContext read = fixture.CreateContext(tenantId);

        return await read.TenantMemberships
            .IgnoreQueryFilters()
            .FirstAsync(membership => membership.UserId == userId);
    }
}
