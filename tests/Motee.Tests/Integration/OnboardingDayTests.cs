using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Motee.Api.Jobs;
using Motee.Application.Auth;
using Motee.Application.Employees;
using Motee.Application.Onboarding;
using Motee.Application.Organisation;
using Motee.Domain.Employees;
using Motee.Domain.Onboarding;
using Motee.Domain.Organisation;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// The day turning, for a company.
//
// Every onboarding record was created at PreBoarding and moved only by hand, and nothing
// anywhere moved a new hire past Onboarded. A company that does not babysit its pipeline
// had people three months in filed under "signed, not started", and somebody at their
// desk for a fortnight read as not employed — which every figure that counts people took
// at its word.
//
// Written before the job.
[Collection(PostgresCollection.Name)]
public class OnboardingDayTests(PostgresFixture fixture)
{
    // A Monday, so nothing here depends on a weekend.
    private static readonly DateOnly Today = new(2027, 1, 4);

    private readonly MovableClock _clock = new(
        new DateTimeOffset(Today.ToDateTime(new TimeOnly(9, 0)), TimeSpan.Zero));

    private Guid _tenantId;
    private Guid _departmentId;

    // The acceptance criterion: starting soon on the 4th, started on the 5th, whether or
    // not their paperwork is finished.
    [SkippableFact]
    public async Task AHireIsEmployedOnTheirFirstDayWhateverTheirPaperworkSays()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid employeeId = await HireAsync(provider, startsIn: 1);

        // The day before: still preparing, and not yet employed.
        Assert.Equal(OnboardingStage.PreBoarding, await StageAsync(employeeId));
        Assert.Equal(EmployeeStatus.Pending, await StatusAsync(employeeId));

        _clock.Advance(TimeSpan.FromDays(1));
        OnboardingDayResult result = await AdvanceAsync(provider, Today.AddDays(1));

        Assert.Equal(OnboardingStage.DayOne, await StageAsync(employeeId));
        Assert.Equal(EmployeeStatus.Active, await StatusAsync(employeeId));
        Assert.Equal(1, result.StagesMoved);
        Assert.Equal(1, result.Started);

        // And their pack is still open, which is the other half of the criterion: an
        // unfinished pack is an overdue item, not a reason to read as not employed.
        Assert.NotEqual(OnboardingStage.Completed, await StageAsync(employeeId));
    }

    // The milestones, walked. One arrangement rather than six, because each pass of the
    // job has to be happy to find a record the previous pass already moved.
    [SkippableFact]
    public async Task TheStageKeepsUpWithTheCalendar()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid employeeId = await HireAsync(provider, startsIn: 0);

        foreach ((int day, OnboardingStage expected) in new[]
        {
            (0, OnboardingStage.DayOne),
            (3, OnboardingStage.FirstWeek),
            (20, OnboardingStage.ThirtyDay),
            (45, OnboardingStage.SixtyDay),
            (90, OnboardingStage.NinetyDay),
            (400, OnboardingStage.NinetyDay),
        })
        {
            await AdvanceAsync(provider, Today.AddDays(day));

            Assert.Equal(expected, await StageAsync(employeeId));
        }
    }

    // HR moving a late starter back, and finding them at ThirtyDay the next morning, is
    // the system arguing with the person who knows why.
    [SkippableFact]
    public async Task AStageSomebodyMovedByHandIsLeftAlone()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid employeeId = await HireAsync(provider, startsIn: -20);
        Guid recordId = await RecordIdAsync(employeeId);

        Assert.True((await Resolve<IOnboardingService>(provider)
            .MoveAsync(recordId, OnboardingStage.PreBoarding)).Succeeded);

        OnboardingDayResult result = await AdvanceAsync(provider, Today);

        Assert.Equal(OnboardingStage.PreBoarding, await StageAsync(employeeId));
        Assert.Equal(0, result.StagesMoved);
    }

    [SkippableFact]
    public async Task AFinishedRecordIsNotReopened()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid employeeId = await HireAsync(provider, startsIn: -20);

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            OnboardingRecord record = await seed.OnboardingRecords
                .SingleAsync(item => item.EmployeeId == employeeId);

            record.Stage = OnboardingStage.Completed;
            record.CompletedAt = _clock.GetUtcNow();
            await seed.SaveChangesAsync();
        }

        await AdvanceAsync(provider, Today);

        Assert.Equal(OnboardingStage.Completed, await StageAsync(employeeId));
    }

    // Nobody has said when they start, so they have not. Measuring from the record's
    // creation would walk them through every milestone and out the other side.
    [SkippableFact]
    public async Task WithNoStartDateNothingMoves()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid employeeId = await HireAsync(provider, startsIn: null);

        OnboardingDayResult result = await AdvanceAsync(provider, Today.AddDays(90));

        Assert.Equal(OnboardingStage.PreBoarding, await StageAsync(employeeId));
        Assert.Equal(EmployeeStatus.Pending, await StatusAsync(employeeId));
        Assert.Equal(0, result.StagesMoved);
        Assert.Equal(0, result.Started);
    }

    // Full-time is seeded with six months' probation, so a company that has changed
    // nothing hires people onto it. Probation is in post — the point of the rule is that
    // they are employed, not which of the two doors they came through.
    [SkippableFact]
    public async Task WhereTheCompanyRunsProbationTheyStartOnIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid employeeId = await HireAsync(
            provider, startsIn: 1, employmentType: EmploymentType.FullTime);

        _clock.Advance(TimeSpan.FromDays(1));
        await AdvanceAsync(provider, Today.AddDays(1));

        Assert.Equal(EmployeeStatus.Probation, await StatusAsync(employeeId));
    }

    // Somebody added a fortnight after they started is employed now, not tomorrow.
    [SkippableFact]
    public async Task AHireAddedAfterTheyStartedIsEmployedImmediately()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid employeeId = await HireAsync(provider, startsIn: -14);

        // No job has run.
        Assert.Equal(EmployeeStatus.Active, await StatusAsync(employeeId));

        // And they still have a pack. They are onboarding and employed at the same
        // time, which is the normal state of a first fortnight.
        Assert.Equal(1, await PackCountAsync(employeeId));
    }

    // The same rule on an edit: a start date corrected to one already past.
    [SkippableFact]
    public async Task CorrectingAStartDateIntoThePastStartsThemToo()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid employeeId = await HireAsync(provider, startsIn: 30);

        Assert.Equal(EmployeeStatus.Pending, await StatusAsync(employeeId));

        EmployeeResult updated = await Resolve<IEmployeeService>(provider).UpdateAsync(
            employeeId,
            Request(startsIn: -3) with { Status = EmployeeStatus.Pending });

        Assert.True(updated.Succeeded, updated.Outcome.ToString());
        Assert.Equal(EmployeeStatus.Active, await StatusAsync(employeeId));
    }

    // Somebody already in post is not restarted, and a leaver is not brought back.
    [SkippableFact]
    public async Task NobodyElsesStatusIsTouched()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid employeeId = await HireAsync(
            provider, startsIn: -400, status: EmployeeStatus.Inactive);

        OnboardingDayResult result = await AdvanceAsync(provider, Today);

        Assert.Equal(EmployeeStatus.Inactive, await StatusAsync(employeeId));
        Assert.Equal(0, result.Started);
    }

    // The whole reason the job runs hourly rather than nightly. At half past eleven at
    // night in London it is already tomorrow in Lagos, and a company there should not
    // watch their joiner start a day late.
    [SkippableFact]
    public async Task TheDayTurnsInTheCompanysOwnTimeZone()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid employeeId = await HireAsync(provider, startsIn: 1);

        // 23:30 UTC on the 4th is 00:30 on the 5th in Lagos, where this company is.
        _clock.Advance(TimeSpan.FromHours(14) + TimeSpan.FromMinutes(30));

        await RunJobAsync(provider);

        Assert.Equal(EmployeeStatus.Active, await StatusAsync(employeeId));
        Assert.Equal(OnboardingStage.DayOne, await StageAsync(employeeId));
    }

    // ── arrangement ─────────────────────────────────────────────────────────

    private async Task<ServiceProvider> ArrangeAsync()
    {
        await fixture.ResetAsync();

        RegisterTenantResult registration = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Owner",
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

    // Run as the service, with the tenant already resolved — the job's own loop is
    // covered by TheDayTurnsInTheCompanysOwnTimeZone.
    private static async Task<OnboardingDayResult> AdvanceAsync(
        ServiceProvider provider,
        DateOnly today) =>
        await Resolve<IOnboardingDay>(provider).AdvanceAsync(today);

    // Run as a worker would: with no tenant of its own, so AmbientTenant.Use inside the
    // job is what resolves one. Leaving a tenant set would test a coincidence.
    private async Task RunJobAsync(ServiceProvider provider)
    {
        PostgresFixture.MutableTenant current =
            provider.GetRequiredService<PostgresFixture.MutableTenant>();

        Guid? acting = current.TenantId;
        current.TenantId = null;

        try
        {
            using IServiceScope scope = provider.CreateScope();

            await new OnboardingDayJob(
                    scope.ServiceProvider.GetRequiredService<MoteeDbContext>(),
                    provider.GetRequiredService<IServiceScopeFactory>(),
                    _clock,
                    scope.ServiceProvider
                        .GetRequiredService<ILoggerFactory>()
                        .CreateLogger<OnboardingDayJob>())
                .RunAsync();
        }
        finally
        {
            current.TenantId = acting;
        }
    }

    private async Task<Guid> HireAsync(
        ServiceProvider provider,
        int? startsIn,
        EmploymentType employmentType = EmploymentType.Contract,
        EmployeeStatus status = EmployeeStatus.Pending)
    {
        EmployeeResult created = await Resolve<IEmployeeService>(provider).CreateAsync(
            Request(startsIn, employmentType) with { Status = status });

        Assert.True(created.Succeeded, created.Outcome.ToString());

        return created.Employee!.Id;
    }

    // Contract by default: the seeded full-time type carries six months' probation, and
    // most of these tests are about whether somebody started at all rather than about
    // which door they came through.
    private EmployeeRequest Request(
        int? startsIn,
        EmploymentType employmentType = EmploymentType.Contract) => new()
    {
        FirstName = "Ada",
        LastName = "Okafor",
        Email = "ada@acme.com",
        Phone = "08012345678",
        JobTitle = "Engineer",
        DepartmentId = _departmentId,
        EmploymentType = employmentType,
        Status = EmployeeStatus.Pending,
        StartDate = startsIn is int days ? Today.AddDays(days) : null,
    };

    private async Task<OnboardingStage> StageAsync(Guid employeeId)
    {
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        return (await read.OnboardingRecords
            .AsNoTracking()
            .SingleAsync(record => record.EmployeeId == employeeId))
            .Stage;
    }

    private async Task<Guid> RecordIdAsync(Guid employeeId)
    {
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        return (await read.OnboardingRecords
            .AsNoTracking()
            .SingleAsync(record => record.EmployeeId == employeeId))
            .Id;
    }

    private async Task<int> PackCountAsync(Guid employeeId)
    {
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        return await read.OnboardingRecords
            .AsNoTracking()
            .CountAsync(record => record.EmployeeId == employeeId);
    }

    private async Task<EmployeeStatus> StatusAsync(Guid employeeId)
    {
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        return (await read.Employees.AsNoTracking().SingleAsync(e => e.Id == employeeId)).Status;
    }
}
