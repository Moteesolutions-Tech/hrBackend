using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Common;
using Motee.Application.Employees;
using Motee.Application.Onboarding;
using Motee.Application.Organisation;
using Motee.Domain.Employees;
using Motee.Domain.Organisation;
using Motee.Domain.Workflows;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// Migrating a company's existing staff is not onboarding them.
//
// Every employee got an onboarding record, "whichever route they came in by" — so a
// company moving two hundred long-serving people onto Motee got two hundred packs at
// PreBoarding, and, once lifecycle events started runs, a checklist each. The pipeline
// read as the whole company arriving on Monday, and two hundred people were asked for
// documents they had filed years ago.
//
// Written before the rule.
[Collection(PostgresCollection.Name)]
public class MigratedStaffTests(PostgresFixture fixture)
{
    private static readonly DateOnly Today = new(2026, 6, 15);

    private readonly MovableClock _clock = new(
        new DateTimeOffset(Today.ToDateTime(new TimeOnly(9, 0)), TimeSpan.Zero));

    private Guid _tenantId;
    private Guid _departmentId;

    // The acceptance criterion, in miniature: existing staff in, no packs, no runs.
    [SkippableFact]
    public async Task ImportingExistingStaffCreatesNoPacksAndNoChecklists()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        EmployeeImportResult imported = await Resolve<IEmployeeImportService>(provider)
            .ImportAsync(Rows(3), sendInvitations: false);

        Assert.Equal(3, imported.Imported);
        Assert.Equal(0, imported.Failed);

        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        Assert.Equal(3, await read.Employees.CountAsync());
        Assert.Equal(0, await read.OnboardingRecords.CountAsync());
        Assert.Equal(
            0,
            await read.WorkflowRuns.CountAsync(
                run => run.SubjectKind == RunSubjectKind.OnboardingRecord));

        // And they are on the books, which is the half that must not change.
        Assert.True(await read.Employees.AllAsync(
            employee => employee.Status == EmployeeStatus.Active));
    }

    // The other real case: a company that recruits in intakes uploads twenty people
    // starting in March and wants every one of them onboarded.
    [SkippableFact]
    public async Task ImportingNewHiresDoesGiveThemPacksAndChecklists()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        EmployeeImportResult imported = await Resolve<IEmployeeImportService>(provider)
            .ImportAsync(
                Rows(2, Today.AddDays(14)),
                sendInvitations: false,
                EmployeeImportKind.NewHire);

        Assert.Equal(2, imported.Imported);

        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        Assert.Equal(2, await read.OnboardingRecords.CountAsync());
        Assert.Equal(
            2,
            await read.WorkflowRuns.CountAsync(
                run => run.SubjectKind == RunSubjectKind.OnboardingRecord));

        Assert.True(await read.Employees.AllAsync(
            employee => employee.Status == EmployeeStatus.Pending));
    }

    // The switch decides what an unstated status means, and no more. A file of existing
    // staff with one row marked Pending is a company recording one person who has not
    // started yet, and that person onboards.
    [SkippableFact]
    public async Task ARowThatStatesItsOwnStatusStillWins()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        List<EmployeeImportRow> rows =
        [
            Row(1),
            Row(2, Today.AddDays(14)) with { Status = EmployeeStatus.Pending },
        ];

        await Resolve<IEmployeeImportService>(provider).ImportAsync(rows, sendInvitations: false);

        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        Guid joinerId = await read.Employees
            .Where(employee => employee.Status == EmployeeStatus.Pending)
            .Select(employee => employee.Id)
            .SingleAsync();

        Assert.Equal(
            joinerId,
            (await read.OnboardingRecords.SingleAsync()).EmployeeId);
    }

    // Typed in by hand, not imported. The route is not the question — somebody entered
    // as Active is already employed however they got here.
    [SkippableFact]
    public async Task SomebodyAddedAsActiveByHandGetsNoPackEither()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        EmployeeResult created = await Resolve<IEmployeeService>(provider)
            .CreateAsync(Employee("ada", EmployeeStatus.Active));

        Assert.True(created.Succeeded, created.Outcome.ToString());

        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        Assert.Equal(0, await read.OnboardingRecords.CountAsync());
    }

    [SkippableFact]
    public async Task ANewHireAddedByHandStillGetsOne()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        EmployeeResult created = await Resolve<IEmployeeService>(provider)
            .CreateAsync(Employee("bola", EmployeeStatus.Pending));

        Assert.True(created.Succeeded, created.Outcome.ToString());

        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        Assert.Equal(
            created.Employee!.Id,
            (await read.OnboardingRecords.SingleAsync()).EmployeeId);
    }

    // Nothing downstream may assume the record exists. The joiner's own screen asks for
    // it by identity, and a migrated employee opening Motee is a person with no pack —
    // which has to answer "nothing to do" rather than fail.
    [SkippableFact]
    public async Task AMigratedEmployeeHasNoPackToShowAndThatIsNotAnError()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await Resolve<IEmployeeService>(provider)
            .CreateAsync(Employee("ada", EmployeeStatus.Active));

        Assert.Null(await Resolve<IOnboardingService>(provider).MineAsync());
    }

    // ── arrangement ─────────────────────────────────────────────────────────

    private async Task<ServiceProvider> ArrangeAsync()
    {
        await fixture.ResetAsync();

        RegisterTenantResult registration = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Ada",
            LastName = "Okafor",
            Email = "owner@acme.com",
            CompanyName = "Acme Corporation",
            Password = "correct-horse",
            CountryCode = "NG",
        });

        Assert.True(registration.Succeeded, string.Join("; ", registration.Errors));

        _tenantId = registration.TenantId;

        ServiceProvider provider = fixture.BuildProvider(
            services => services.AddSingleton<TimeProvider>(_clock));

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            registration.UserId.ToString();

        _departmentId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" }))
            .Department!.Id;

        return provider;
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private EmployeeRequest Employee(string handle, EmployeeStatus status) => new()
    {
        FirstName = char.ToUpperInvariant(handle[0]) + handle[1..],
        LastName = "Okafor",
        Email = $"{handle}@acme.com",
        Phone = "08012345678",
        JobTitle = "Engineer",
        DepartmentId = _departmentId,
        EmploymentType = EmploymentType.FullTime,
        Status = status,
        StartDate = Today.AddDays(7),
    };

    private static List<EmployeeImportRow> Rows(int count, DateOnly? startDate = null) =>
        [.. Enumerable.Range(1, count).Select(number => Row(number, startDate))];

    // Three years ago by default: these are a company's existing staff, and the whole
    // question this file asks is whether moving them onto Motee reads as onboarding
    // them. A row for somebody who has not started yet says so, because the calendar
    // now moves people into post on their first day and a start date in the past means
    // they are already there.
    private static EmployeeImportRow Row(int number, DateOnly? startDate = null) => new()
    {
        FirstName = $"Person{number}",
        LastName = "Okafor",
        Email = $"person{number}@acme.com",
        JobTitle = "Engineer",
        Department = "Engineering",
        EmploymentType = EmploymentType.FullTime,
        StartDate = startDate ?? Today.AddYears(-3),
    };
}
