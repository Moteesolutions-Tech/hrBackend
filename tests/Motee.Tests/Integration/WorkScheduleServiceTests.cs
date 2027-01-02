using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Attendance;
using Motee.Application.Auth;
using Motee.Application.Employees;
using Motee.Application.Organisation;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Domain.Organisation;
using Motee.Infrastructure.Persistence;

namespace Motee.Tests.Integration;

// Working hours, and who is held to which.
//
// The module's foundation: every attendance judgement is relative to a schedule, so
// the question that matters is not "can I create one" but "what is this person held
// to, always" — which has to have an answer for everybody, on day one, before anybody
// has configured anything.
[Collection(PostgresCollection.Name)]
public class WorkScheduleServiceTests(PostgresFixture fixture)
{
    private Guid _tenantId;
    private Guid _departmentId;

    private async Task<ServiceProvider> ArrangeAsync(string country = "NG")
    {
        await fixture.ResetAsync();

        RegisterTenantResult registration = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Ada",
            LastName = "Okafor",
            Email = "ada@acme.com",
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

    private async Task<Guid> HireAsync(ServiceProvider provider, string email = "bola@acme.com")
    {
        EmployeeResult result = await Resolve<IEmployeeService>(provider)
            .CreateAsync(new EmployeeRequest
            {
                FirstName = "Bola",
                LastName = "Okafor",
                Email = email,
                Phone = "08012345678",
                JobTitle = "Engineer",
                DepartmentId = _departmentId,
                EmploymentType = EmploymentType.FullTime,
                Status = EmployeeStatus.Active,
            });

        Assert.True(result.Succeeded, result.Outcome.ToString());

        return result.Employee!.Id;
    }

    private static WorkScheduleRequest Nights(string name = "Night Shift") => new()
    {
        Name = name,
        Days = new Dictionary<string, WorkingHoursDto>(StringComparer.Ordinal)
        {
            ["monday"] = new() { Start = new TimeOnly(22, 0), End = new TimeOnly(6, 0) },
            ["tuesday"] = new() { Start = new TimeOnly(22, 0), End = new TimeOnly(6, 0) },
        },
        BreakMinutes = 30,
        GraceMinutes = 15,
    };

    // Without this, attendance has nothing to judge a punch against on day one and
    // every row reads "present, lateness unknown".
    [SkippableFact]
    public async Task ANewCompanyStartsWithADefaultSchedule()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        WorkScheduleDto schedule = Assert.Single(await Resolve<IWorkScheduleService>(provider)
            .ListAsync());

        Assert.True(schedule.IsDefault);

        // 08:00–17:00 is a nine-hour span; an hour of it is unpaid lunch.
        Assert.Equal(40m, schedule.WeeklyHours);
    }

    // Country dependent for the same reason leave is. A UK company's standard day is
    // not a Nigerian one's, and a shared default would be wrong for one of them from
    // the day it was written.
    [SkippableFact]
    public async Task TheDefaultHoursFollowTheCountry()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync(country: "GB");

        WorkScheduleDto schedule = Assert.Single(
            await Resolve<IWorkScheduleService>(provider).ListAsync());

        Assert.Equal(37.5m, schedule.WeeklyHours);
        Assert.Equal(new TimeOnly(9, 0), schedule.Days["monday"].Start);
    }

    // The question attendance asks for every judgement it makes. It must have an
    // answer for somebody nobody has configured, which is nearly everybody.
    [SkippableFact]
    public async Task SomebodyWithNoScheduleOfTheirOwnFollowsTheDefault()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid employeeId = await HireAsync(provider);

        WorkScheduleDto? effective = await Resolve<IWorkScheduleService>(provider)
            .EffectiveForAsync(employeeId);

        Assert.NotNull(effective);
        Assert.True(effective.IsDefault);
    }

    // Reported as B19. AssignAsync checked that the employee and the schedule existed and
    // never asked whose employee it was, so a Line Manager with Edit over their direct
    // reports could put anybody in the company on a night shift by putting their id in the
    // URL — the gap the employee writes had, in a service that had not been swept.
    //
    // Out of reach reads as not working here, the same answer the narrowed reads give.
    [SkippableFact]
    public async Task SomebodyOutsideTheCallersReachCannotBePutOnASchedule()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IWorkScheduleService schedules = Resolve<IWorkScheduleService>(provider);

        Guid strangerId = await HireAsync(provider);
        Guid nightsId = (await schedules.CreateAsync(Nights())).Schedule!.Id;

        // A manager with nobody reporting to them: the stranger is not theirs.
        Viewer manager = Viewer.Of(
            new DataScope { Kind = DataScopeKind.DirectReports }, Guid.NewGuid());

        Assert.Equal(
            WorkScheduleOutcome.EmployeeNotFound,
            await schedules.AssignAsync(strangerId, nightsId, manager));

        // Refused, and nothing written — the fault was that it went through. They are
        // still on the company default rather than on nights.
        Assert.NotEqual(nightsId, (await schedules.EffectiveForAsync(strangerId))!.Id);
    }

    [SkippableFact]
    public async Task AManagerCanStillPutTheirOwnReportOnASchedule()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IWorkScheduleService schedules = Resolve<IWorkScheduleService>(provider);

        Guid managerId = await HireAsync(provider, "cara@acme.com");
        Guid reportId = await HireAsync(provider);

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            Employee report = await seed.Employees.FirstAsync(row => row.Id == reportId);

            report.ManagerId = managerId;

            await seed.SaveChangesAsync();
        }

        Guid nightsId = (await schedules.CreateAsync(Nights())).Schedule!.Id;

        Assert.Equal(
            WorkScheduleOutcome.Succeeded,
            await schedules.AssignAsync(
                reportId,
                nightsId,
                Viewer.Of(new DataScope { Kind = DataScopeKind.DirectReports }, managerId)));

        Assert.Equal(nightsId, (await schedules.EffectiveForAsync(reportId))!.Id);
    }

    [SkippableFact]
    public async Task SomebodyOnTheirOwnScheduleFollowsThatOne()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IWorkScheduleService schedules = Resolve<IWorkScheduleService>(provider);

        Guid employeeId = await HireAsync(provider);
        Guid nightsId = (await schedules.CreateAsync(Nights())).Schedule!.Id;

        Assert.Equal(
            WorkScheduleOutcome.Succeeded,
            await schedules.AssignAsync(employeeId, nightsId, Viewer.Everything));

        WorkScheduleDto effective = (await schedules.EffectiveForAsync(employeeId))!;

        Assert.Equal(nightsId, effective.Id);

        // Two nights of 22:00–06:00 less a half-hour break each.
        Assert.Equal(15m, effective.WeeklyHours);
    }

    // A retired schedule must not keep judging people. Left as it was, somebody would
    // be held to hours the company has withdrawn, invisibly — the row still reads fine.
    [SkippableFact]
    public async Task ADeactivatedScheduleFallsBackToTheDefault()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IWorkScheduleService schedules = Resolve<IWorkScheduleService>(provider);

        Guid employeeId = await HireAsync(provider);
        Guid nightsId = (await schedules.CreateAsync(Nights())).Schedule!.Id;

        await schedules.AssignAsync(employeeId, nightsId, Viewer.Everything);

        await using (MoteeDbContext retire = fixture.CreateContext(_tenantId))
        {
            Domain.Attendance.WorkSchedule nights = await retire.WorkSchedules
                .FirstAsync(schedule => schedule.Id == nightsId);

            nights.IsActive = false;
            await retire.SaveChangesAsync();
        }

        Assert.True((await schedules.EffectiveForAsync(employeeId))!.IsDefault);
    }

    // Null is a choice, not an omission: it is how somebody comes off a night shift.
    [SkippableFact]
    public async Task AssigningNullPutsThemBackOnTheDefault()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IWorkScheduleService schedules = Resolve<IWorkScheduleService>(provider);

        Guid employeeId = await HireAsync(provider);
        Guid nightsId = (await schedules.CreateAsync(Nights())).Schedule!.Id;

        await schedules.AssignAsync(employeeId, nightsId, Viewer.Everything);
        await schedules.AssignAsync(employeeId, null, Viewer.Everything);

        Assert.True((await schedules.EffectiveForAsync(employeeId))!.IsDefault);
    }

    // Adding a night shift must not quietly change what every new hire is held to.
    [SkippableFact]
    public async Task CreatingOneNeverMakesItTheDefault()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.False((await Resolve<IWorkScheduleService>(provider)
            .CreateAsync(Nights())).Schedule!.IsDefault);
    }

    // Exactly one default, so the move clears the old one in the same breath.
    [SkippableFact]
    public async Task MakingOneTheDefaultMovesItRatherThanAddingASecond()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IWorkScheduleService schedules = Resolve<IWorkScheduleService>(provider);

        Guid nightsId = (await schedules.CreateAsync(Nights())).Schedule!.Id;

        Assert.Equal(
            WorkScheduleOutcome.Succeeded,
            await schedules.MakeDefaultAsync(nightsId));

        IReadOnlyList<WorkScheduleDto> all = await schedules.ListAsync();

        Assert.Equal(nightsId, Assert.Single(all, schedule => schedule.IsDefault).Id);
    }

    // Something has to catch the next hire. A company that deletes its only schedule
    // finds out one punch at a time.
    [SkippableFact]
    public async Task TheDefaultCannotBeDeleted()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IWorkScheduleService schedules = Resolve<IWorkScheduleService>(provider);

        Guid defaultId = (await schedules.ListAsync()).Single(s => s.IsDefault).Id;

        Assert.Equal(WorkScheduleOutcome.IsDefault, await schedules.DeleteAsync(defaultId));
    }

    // Refused rather than cascading them onto the default. Moving people between
    // schedules changes what counts as late for them, and doing it as a side effect of
    // a delete is a change nobody would find afterwards.
    [SkippableFact]
    public async Task AScheduleWithPeopleOnItCannotBeDeleted()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IWorkScheduleService schedules = Resolve<IWorkScheduleService>(provider);

        Guid employeeId = await HireAsync(provider);
        Guid nightsId = (await schedules.CreateAsync(Nights())).Schedule!.Id;

        await schedules.AssignAsync(employeeId, nightsId, Viewer.Everything);

        Assert.Equal(WorkScheduleOutcome.InUse, await schedules.DeleteAsync(nightsId));
    }

    [SkippableFact]
    public async Task AnEmptyScheduleIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            WorkScheduleOutcome.NoWorkingDays,
            (await Resolve<IWorkScheduleService>(provider).CreateAsync(new WorkScheduleRequest
            {
                Name = "Never",
                Days = new Dictionary<string, WorkingHoursDto>(StringComparer.Ordinal),
            })).Outcome);
    }

    // A break longer than the shift leaves negative paid hours, which would read as a
    // day somebody owes the company.
    [SkippableFact]
    public async Task ABreakLongerThanTheShiftIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            WorkScheduleOutcome.BreakLongerThanShift,
            (await Resolve<IWorkScheduleService>(provider).CreateAsync(new WorkScheduleRequest
            {
                Name = "Lunch Only",
                Days = new Dictionary<string, WorkingHoursDto>(StringComparer.Ordinal)
                {
                    ["monday"] = new() { Start = new TimeOnly(9, 0), End = new TimeOnly(10, 0) },
                },
                BreakMinutes = 90,
            })).Outcome);
    }

    [SkippableFact]
    public async Task TwoSchedulesCannotShareAName()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IWorkScheduleService schedules = Resolve<IWorkScheduleService>(provider);

        await schedules.CreateAsync(Nights());

        Assert.Equal(
            WorkScheduleOutcome.DuplicateName,
            (await schedules.CreateAsync(Nights())).Outcome);
    }

    // Answers "who would I have to move before deleting this", so it counts the people
    // explicitly on it rather than everybody the default happens to catch.
    [SkippableFact]
    public async Task TheAssignedCountIsThePeopleExplicitlyOnIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IWorkScheduleService schedules = Resolve<IWorkScheduleService>(provider);

        Guid first = await HireAsync(provider, "bola@acme.com");
        await HireAsync(provider, "cara@acme.com");

        Guid nightsId = (await schedules.CreateAsync(Nights())).Schedule!.Id;
        await schedules.AssignAsync(first, nightsId, Viewer.Everything);

        IReadOnlyList<WorkScheduleDto> all = await schedules.ListAsync();

        Assert.Equal(1, all.Single(schedule => schedule.Id == nightsId).AssignedCount);
        Assert.Equal(0, all.Single(schedule => schedule.IsDefault).AssignedCount);
    }

    // ── one person's own hours ───────────────────────────────────────────────
    //
    // Not everybody fits a pattern the company would write down. The person on four
    // mornings, the one who starts at seven because of the school run: before this there
    // was no way to record either without adding "Bola's hours" to the list everybody
    // else chooses from.

    private static OwnHoursRequest Mornings() => new()
    {
        Days = new Dictionary<string, WorkingHoursDto>(StringComparer.Ordinal)
        {
            ["monday"] = new() { Start = new TimeOnly(7, 0), End = new TimeOnly(12, 0) },
            ["tuesday"] = new() { Start = new TimeOnly(7, 0), End = new TimeOnly(12, 0) },
            ["wednesday"] = new() { Start = new TimeOnly(7, 0), End = new TimeOnly(12, 0) },
            ["thursday"] = new() { Start = new TimeOnly(7, 0), End = new TimeOnly(12, 0) },
        },
        BreakMinutes = 0,
        GraceMinutes = 5,
    };

    [SkippableFact]
    public async Task SomebodysOwnHoursAreWhatAttendanceHoldsThemTo()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IWorkScheduleService schedules = Resolve<IWorkScheduleService>(provider);

        Guid employeeId = await HireAsync(provider);

        WorkScheduleResult saved = await schedules.SaveOwnHoursAsync(
            employeeId, Mornings(), Viewer.Everything);

        Assert.True(saved.Succeeded, saved.Outcome.ToString());

        // The same read attendance uses, so a punch at 07:05 is judged by these.
        WorkScheduleDto effective = (await schedules.EffectiveForAsync(employeeId))!;

        Assert.Equal(saved.Schedule!.Id, effective.Id);
        Assert.Equal(employeeId, effective.OwnerEmployeeId);
        Assert.Equal(20m, effective.WeeklyHours);
        Assert.Equal(5, effective.GraceMinutes);
    }

    [SkippableFact]
    public async Task TheirOwnHoursAreNotOnTheCompanysListOfPatterns()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IWorkScheduleService schedules = Resolve<IWorkScheduleService>(provider);

        Guid employeeId = await HireAsync(provider);
        Guid ownId = (await schedules.SaveOwnHoursAsync(
            employeeId, Mornings(), Viewer.Everything)).Schedule!.Id;

        // The whole reason it is not a shared pattern: a company of two hundred would
        // otherwise have two hundred entries on the screen that configures shifts.
        Assert.DoesNotContain(await schedules.ListAsync(), schedule => schedule.Id == ownId);
        Assert.DoesNotContain(await schedules.ChoicesAsync(), schedule => schedule.Id == ownId);
    }

    [SkippableFact]
    public async Task TheirOwnHoursAreNamedAfterThem()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IWorkScheduleService schedules = Resolve<IWorkScheduleService>(provider);

        Guid employeeId = await HireAsync(provider);

        // Bola Okafor — a surname ending in r, so the possessive is the ordinary one.
        Assert.Equal(
            "Bola Okafor's hours",
            (await schedules.SaveOwnHoursAsync(
                employeeId, Mornings(), Viewer.Everything)).Schedule!.Name);
    }

    [SkippableFact]
    public async Task SavingThemAgainRewritesTheSameHoursRatherThanAddingASecondSet()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IWorkScheduleService schedules = Resolve<IWorkScheduleService>(provider);

        Guid employeeId = await HireAsync(provider);

        Guid first = (await schedules.SaveOwnHoursAsync(
            employeeId, Mornings(), Viewer.Everything)).Schedule!.Id;

        WorkScheduleResult second = await schedules.SaveOwnHoursAsync(
            employeeId,
            Mornings() with { BreakMinutes = 30 },
            Viewer.Everything);

        Assert.True(second.Succeeded, second.Outcome.ToString());

        // The same row, edited. A second one would leave the first behind as hours
        // nothing reads and the one-per-person rule would refuse the third.
        Assert.Equal(first, second.Schedule!.Id);
        Assert.Equal(18m, second.Schedule.WeeklyHours);

        await using MoteeDbContext check = fixture.CreateContext(_tenantId);

        Assert.Equal(
            1,
            await check.WorkSchedules.CountAsync(row => row.OwnerEmployeeId == employeeId));
    }

    // Validated by the same rules, because hours nothing can judge a punch against are
    // no more usable for being one person's.
    [SkippableTheory]
    [InlineData(0, 0, WorkScheduleOutcome.NoWorkingDays)]
    [InlineData(4, 600, WorkScheduleOutcome.BreakLongerThanShift)]
    public async Task TheSameRulesAsASharedPatternApply(
        int days, int breakMinutes, WorkScheduleOutcome expected)
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IWorkScheduleService schedules = Resolve<IWorkScheduleService>(provider);

        Guid employeeId = await HireAsync(provider);

        OwnHoursRequest request = Mornings() with
        {
            Days = Mornings().Days.Take(days).ToDictionary(StringComparer.Ordinal),
            BreakMinutes = breakMinutes,
        };

        Assert.Equal(
            expected,
            (await schedules.SaveOwnHoursAsync(employeeId, request, Viewer.Everything)).Outcome);

        // And nothing written, so a refused save does not leave them on half a week.
        Assert.Null(await schedules.OwnHoursAsync(employeeId, Viewer.Everything));
    }

    // The name is derived, so it can collide with one a company typed. The uniqueness
    // rule covers the shared list only, which is the list a name has to be unique on.
    [SkippableFact]
    public async Task TheirOwnHoursMayShareANameWithACompanyPattern()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IWorkScheduleService schedules = Resolve<IWorkScheduleService>(provider);

        Guid employeeId = await HireAsync(provider);

        Assert.True((await schedules.CreateAsync(
            Nights("Bola Okafor's hours"))).Succeeded);

        WorkScheduleResult saved = await schedules.SaveOwnHoursAsync(
            employeeId, Mornings(), Viewer.Everything);

        Assert.True(saved.Succeeded, saved.Outcome.ToString());
    }

    // ── and what may be done to them ─────────────────────────────────────────

    [SkippableFact]
    public async Task TheirOwnHoursAreNotManagedAsACompanyPattern()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IWorkScheduleService schedules = Resolve<IWorkScheduleService>(provider);

        Guid employeeId = await HireAsync(provider);
        Guid ownId = (await schedules.SaveOwnHoursAsync(
            employeeId, Mornings(), Viewer.Everything)).Schedule!.Id;

        // Told what it is rather than that it does not exist: the screen that asked has
        // the id in front of it, so denying the row would read as a bug.
        Assert.Equal(
            WorkScheduleOutcome.PersonalSchedule,
            (await schedules.UpdateAsync(ownId, Nights())).Outcome);

        Assert.Equal(
            WorkScheduleOutcome.PersonalSchedule,
            await schedules.MakeDefaultAsync(ownId));

        Assert.Equal(
            WorkScheduleOutcome.PersonalSchedule,
            await schedules.DeleteAsync(ownId));

        // Still theirs, after all three.
        Assert.Equal(ownId, (await schedules.EffectiveForAsync(employeeId))!.Id);
    }

    [SkippableFact]
    public async Task NobodyElseCanBePutOnSomebodysOwnHours()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IWorkScheduleService schedules = Resolve<IWorkScheduleService>(provider);

        Guid employeeId = await HireAsync(provider);
        Guid otherId = await HireAsync(provider, "cara@acme.com");

        Guid ownId = (await schedules.SaveOwnHoursAsync(
            employeeId, Mornings(), Viewer.Everything)).Schedule!.Id;

        Assert.Equal(
            WorkScheduleOutcome.PersonalSchedule,
            await schedules.AssignAsync(otherId, ownId, Viewer.Everything));

        Assert.NotEqual(ownId, (await schedules.EffectiveForAsync(otherId))!.Id);
    }

    [SkippableFact]
    public async Task PuttingThemBackOnASharedPatternTakesTheirOwnHoursAway()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IWorkScheduleService schedules = Resolve<IWorkScheduleService>(provider);

        Guid employeeId = await HireAsync(provider);
        Guid nightsId = (await schedules.CreateAsync(Nights())).Schedule!.Id;

        await schedules.SaveOwnHoursAsync(employeeId, Mornings(), Viewer.Everything);

        Assert.Equal(
            WorkScheduleOutcome.Succeeded,
            await schedules.ClearOwnHoursAsync(employeeId, nightsId, Viewer.Everything));

        Assert.Equal(nightsId, (await schedules.EffectiveForAsync(employeeId))!.Id);
        Assert.Null(await schedules.OwnHoursAsync(employeeId, Viewer.Everything));

        // Taken away rather than left behind: a set of hours belonging to somebody no
        // longer on them is a row nothing will read again.
        await using MoteeDbContext check = fixture.CreateContext(_tenantId);

        Assert.Equal(
            0,
            await check.WorkSchedules.CountAsync(row => row.OwnerEmployeeId == employeeId));
    }

    [SkippableFact]
    public async Task OrBackOnTheCompanyDefaultWhenNoPatternIsNamed()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IWorkScheduleService schedules = Resolve<IWorkScheduleService>(provider);

        Guid employeeId = await HireAsync(provider);

        await schedules.SaveOwnHoursAsync(employeeId, Mornings(), Viewer.Everything);

        Assert.Equal(
            WorkScheduleOutcome.Succeeded,
            await schedules.ClearOwnHoursAsync(employeeId, null, Viewer.Everything));

        Assert.True((await schedules.EffectiveForAsync(employeeId))!.IsDefault);
    }

    // The checked-before-taken-away rule. A pattern that does not exist must not leave
    // somebody with no hours at all, which is attendance with nothing to judge.
    [SkippableFact]
    public async Task ClearingOntoAPatternThatDoesNotExistChangesNothing()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IWorkScheduleService schedules = Resolve<IWorkScheduleService>(provider);

        Guid employeeId = await HireAsync(provider);
        Guid ownId = (await schedules.SaveOwnHoursAsync(
            employeeId, Mornings(), Viewer.Everything)).Schedule!.Id;

        Assert.Equal(
            WorkScheduleOutcome.NotFound,
            await schedules.ClearOwnHoursAsync(employeeId, Guid.NewGuid(), Viewer.Everything));

        Assert.Equal(ownId, (await schedules.EffectiveForAsync(employeeId))!.Id);
    }

    // The one-per-person rule is about what is in force, not what ever existed. Without
    // the row going with them, the index would refuse their next set of hours.
    [SkippableFact]
    public async Task AfterAMoveTheirOwnHoursCanBeSetAgain()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IWorkScheduleService schedules = Resolve<IWorkScheduleService>(provider);

        Guid employeeId = await HireAsync(provider);
        Guid nightsId = (await schedules.CreateAsync(Nights())).Schedule!.Id;

        await schedules.SaveOwnHoursAsync(employeeId, Mornings(), Viewer.Everything);

        // Moved by the ordinary assign route this time, rather than by clearing.
        Assert.Equal(
            WorkScheduleOutcome.Succeeded,
            await schedules.AssignAsync(employeeId, nightsId, Viewer.Everything));

        Assert.Null(await schedules.OwnHoursAsync(employeeId, Viewer.Everything));

        WorkScheduleResult again = await schedules.SaveOwnHoursAsync(
            employeeId, Mornings(), Viewer.Everything);

        Assert.True(again.Succeeded, again.Outcome.ToString());
        Assert.Equal(again.Schedule!.Id, (await schedules.EffectiveForAsync(employeeId))!.Id);
    }

    [SkippableFact]
    public async Task SomebodyOnASharedPatternHasNoOwnHoursToRead()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IWorkScheduleService schedules = Resolve<IWorkScheduleService>(provider);

        Guid employeeId = await HireAsync(provider);
        Guid nightsId = (await schedules.CreateAsync(Nights())).Schedule!.Id;

        await schedules.AssignAsync(employeeId, nightsId, Viewer.Everything);

        // Null rather than the pattern they are on: the question is "has this person
        // hours of their own", and answering with a shared pattern would have the screen
        // offering to edit everybody's nights on one person's record.
        Assert.Null(await schedules.OwnHoursAsync(employeeId, Viewer.Everything));
    }

    [SkippableFact]
    public async Task SomebodyOutsideTheCallersReachHasNoHoursToSaveOrRead()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IWorkScheduleService schedules = Resolve<IWorkScheduleService>(provider);

        Guid strangerId = await HireAsync(provider);

        Viewer manager = Viewer.Of(
            new DataScope { Kind = DataScopeKind.DirectReports }, Guid.NewGuid());

        Assert.Equal(
            WorkScheduleOutcome.EmployeeNotFound,
            (await schedules.SaveOwnHoursAsync(strangerId, Mornings(), manager)).Outcome);

        Assert.Null(await schedules.OwnHoursAsync(strangerId, manager));

        Assert.Equal(
            WorkScheduleOutcome.EmployeeNotFound,
            await schedules.ClearOwnHoursAsync(strangerId, null, manager));

        // And the refusal wrote nothing.
        Assert.True((await schedules.EffectiveForAsync(strangerId))!.IsDefault);
    }
}
