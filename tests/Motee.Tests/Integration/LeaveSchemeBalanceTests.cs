using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Attendance;
using Motee.Application.Auth;
using Motee.Application.Leave;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Domain.Leave;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// Where the balance figure comes from once schemes exist.
//
// The decision these pin: the scheme owns the allowance, and the leave policy's
// DaysPerYear is the fallback for anybody not enrolled. That is what makes schemes
// worth having — two groups can be given different amounts — and it is also what keeps
// a tenant who has never made one working unchanged.
//
// The failure these guard against is silent. Wire it the other way round and every
// balance still renders, still adds up, and shows the policy's number for somebody the
// company deliberately put on a different scheme.
[Collection(PostgresCollection.Name)]
public class LeaveSchemeBalanceTests(PostgresFixture fixture)
{
    // The leave year runs with the calendar here, and September is far enough in that a
    // monthly accrual has built up most of the way without reaching the year end.
    private static readonly DateOnly Pinned = new(2026, 9, 1);

    private readonly MovableClock _clock = new(
        new DateTimeOffset(Pinned.ToDateTime(new TimeOnly(8, 0)), TimeSpan.Zero));

    private Guid _tenantId;
    private Guid _employeeId;
    private Guid _annualTypeId;

    private async Task<ServiceProvider> ArrangeAsync(DateOnly? startDate = null)
    {
        await fixture.ResetAsync();

        RegisterTenantResult registration = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Ada",
            LastName = "Okafor",
            Email = "ada@acme.com",
            CompanyName = "Acme Corporation",
            Password = "correct-horse",
            CountryCode = "GB",
        });

        Assert.True(registration.Succeeded, string.Join("; ", registration.Errors));

        _tenantId = registration.TenantId;

        ServiceProvider provider = fixture.BuildProvider(
            services => services.AddSingleton<TimeProvider>(_clock));

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            _annualTypeId = await seed.LeaveTypes
                .Where(type => type.Code == "annual").Select(type => type.Id).FirstAsync();

            _employeeId = Guid.NewGuid();

            seed.Employees.Add(new Employee
            {
                Id = _employeeId,
                TenantId = _tenantId,
                FirstName = "Ben",
                LastName = "Adeyemi",
                Email = "ben@acme.com",
                Status = EmployeeStatus.Active,
                StartDate = startDate ?? new DateOnly(2018, 3, 1),
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });

            await seed.SaveChangesAsync();
        }

        return provider;
    }

    private static WorkingHoursDto Nine() =>
        new() { Start = new TimeOnly(9, 0), End = new TimeOnly(17, 0) };

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private async Task<Guid> EnrolAsync(
        ServiceProvider provider,
        decimal annualDays,
        AccrualMethod accrual = AccrualMethod.Upfront,
        LeaveUnit unit = LeaveUnit.Days,
        bool proRataJoiners = true,
        decimal maxServiceExtraDays = 0,
        IReadOnlyList<LeaveServiceIncrement>? increments = null,
        int minServiceDays = 0,
        DateOnly? from = null)
    {
        LeaveSchemeResult created = await Resolve<ILeaveSchemeService>(provider)
            .CreateAsync(new LeaveSchemeRequest
            {
                Name = "Standard Leave Scheme",
                Status = LeaveSchemeStatus.Active,
                FullTimeDaysPerWeek = 5,
                FullTimeWeeklyHours = 37.5m,
                MinServiceDays = minServiceDays,
                MaxServiceExtraDays = maxServiceExtraDays,
                ServiceIncrements = increments ?? [],
                Entitlements =
                [
                    new LeaveSchemeEntitlement
                    {
                        LeaveTypeId = _annualTypeId,
                        Amount = annualDays,
                        Unit = unit,
                        Accrual = accrual,
                        ProRataJoiners = proRataJoiners,
                    },
                ],
            });

        Assert.True(created.Succeeded, created.Outcome.ToString());

        LeaveSchemeResult assigned = await Resolve<ILeaveSchemeService>(provider)
            .AssignAsync(new AssignLeaveSchemeRequest
            {
                EmployeeId = _employeeId,
                SchemeId = created.Scheme!.Id,
                EffectiveFrom = from ?? new DateOnly(2026, 1, 1),
            });

        Assert.True(assigned.Succeeded, assigned.Outcome.ToString());

        return created.Scheme.Id;
    }

    private async Task<LeaveBalanceDto> AnnualAsync(ServiceProvider provider)
    {
        IReadOnlyList<LeaveBalanceDto>? held = await Resolve<ILeaveBalanceService>(provider)
            .ForEmployeeAsync(Viewer.Everything, _employeeId, null);

        Assert.NotNull(held);

        return held.Single(balance => balance.LeaveTypeId == _annualTypeId);
    }

    // The seeded UK annual policy grants 28 days. An employee on a scheme that says 32
    // has 32, and the policy no longer has the last word for them.
    [SkippableFact]
    public async Task TheEnrolledSchemeOverridesThePolicyAllowance()
    {
        ServiceProvider provider = await ArrangeAsync();

        await EnrolAsync(provider, annualDays: 32);

        LeaveBalanceDto annual = await AnnualAsync(provider);

        Assert.Equal(32m, annual.Entitlement);
    }

    // Nobody enrolled, nothing changes. This is the half of the decision that keeps a
    // tenant who has never opened the schemes screen working exactly as before.
    [SkippableFact]
    public async Task AnEmployeeOnNoSchemeStillGetsThePolicyAllowance()
    {
        ServiceProvider provider = await ArrangeAsync();

        LeaveBalanceDto annual = await AnnualAsync(provider);

        Assert.Equal(28m, annual.Entitlement);
    }

    // A scheme that says nothing about a leave type has no opinion on it, so the policy
    // answers for that type alone. Read as "this scheme grants none", enrolling somebody
    // on an annual-leave scheme would silently cancel their sick leave.
    [SkippableFact]
    public async Task ALeaveTypeTheSchemeIsSilentOnFallsBackToThePolicy()
    {
        ServiceProvider provider = await ArrangeAsync();

        await EnrolAsync(provider, annualDays: 32);

        IReadOnlyList<LeaveBalanceDto>? held = await Resolve<ILeaveBalanceService>(provider)
            .ForEmployeeAsync(Viewer.Everything, _employeeId, null);

        LeaveBalanceDto sick = held!.Single(balance => balance.LeaveTypeName == "Sick Leave");

        // The seeded sick policy's twelve days, untouched by a scheme that never
        // mentions sickness.
        Assert.Equal(12m, sick.Entitlement);
    }

    // The scheme's own accrual governs, not the policy's. The seeded annual policy
    // accrues monthly; a scheme granting the year up front means somebody has all 30
    // days in January, and pro-rating them would be inventing a rule the company
    // deliberately turned off.
    [SkippableFact]
    public async Task TheSchemesAccrualGovernsRatherThanThePolicys()
    {
        ServiceProvider provider = await ArrangeAsync();

        await EnrolAsync(provider, annualDays: 30, accrual: AccrualMethod.Upfront);

        LeaveBalanceDto annual = await AnnualAsync(provider);

        Assert.Equal(30m, annual.Entitlement);
        Assert.Equal(30m, annual.Accrued);
    }

    // Twelve days accruing monthly, read in the ninth month: nine of them.
    [SkippableFact]
    public async Task AMonthlySchemeAccruesByTheMonthElapsed()
    {
        ServiceProvider provider = await ArrangeAsync();

        await EnrolAsync(provider, annualDays: 12, accrual: AccrualMethod.Monthly);

        LeaveBalanceDto annual = await AnnualAsync(provider);

        Assert.Equal(12m, annual.Entitlement);
        Assert.Equal(9m, annual.Accrued);
    }

    // A weeks allowance converts using the scheme's own week before it reaches the
    // balance. Four weeks on a five-day week is twenty days — deliberately not the
    // policy's twenty-eight, so the figure could only have come from the scheme.
    [SkippableFact]
    public async Task AWeeksAllowanceReachesTheBalanceInDays()
    {
        ServiceProvider provider = await ArrangeAsync();

        await EnrolAsync(provider, annualDays: 4m, unit: LeaveUnit.Weeks);

        LeaveBalanceDto annual = await AnnualAsync(provider);

        Assert.Equal(20m, annual.Entitlement);
    }

    // Length of service adds days, capped — eight years' service against bands running
    // to +5 after six years is five extra days, not the fifteen a cumulative reading
    // would produce.
    [SkippableFact]
    public async Task LengthOfServiceAddsDaysToTheBalance()
    {
        ServiceProvider provider = await ArrangeAsync(startDate: new DateOnly(2018, 3, 1));

        await EnrolAsync(
            provider,
            annualDays: 28,
            maxServiceExtraDays: 5,
            increments:
            [
                new LeaveServiceIncrement { AfterYears = 2, ExtraDays = 1 },
                new LeaveServiceIncrement { AfterYears = 6, ExtraDays = 5 },
            ]);

        LeaveBalanceDto annual = await AnnualAsync(provider);

        Assert.Equal(33m, annual.Entitlement);
    }

    // Joining in July leaves six of the twelve months, so half the allowance.
    [SkippableFact]
    public async Task AJoinerPartWayThroughTheYearGetsTheMonthsThatRemain()
    {
        ServiceProvider provider = await ArrangeAsync(startDate: new DateOnly(2026, 7, 1));

        await EnrolAsync(provider, annualDays: 28, from: new DateOnly(2026, 7, 1));

        LeaveBalanceDto annual = await AnnualAsync(provider);

        Assert.Equal(14m, annual.Entitlement);
    }

    // With the pro-rata switched off, the same joiner gets the whole of it. Maternity is
    // the reason the switch exists: a block of time around one event, not a bank that
    // runs down with the calendar.
    [SkippableFact]
    public async Task TheProRataCanBeTurnedOffForAType()
    {
        ServiceProvider provider = await ArrangeAsync(startDate: new DateOnly(2026, 7, 1));

        // Thirty rather than the policy's twenty-eight, so a figure that fell back to
        // the policy would read differently from one the scheme produced.
        await EnrolAsync(
            provider, annualDays: 30, proRataJoiners: false, from: new DateOnly(2026, 7, 1));

        LeaveBalanceDto annual = await AnnualAsync(provider);

        Assert.Equal(30m, annual.Entitlement);
    }

    // A waiting period the employee has not served means no entitlement yet, rather
    // than an allowance they cannot actually book against.
    [SkippableFact]
    public async Task AWaitingPeriodNotYetServedLeavesNothingEntitled()
    {
        ServiceProvider provider = await ArrangeAsync(startDate: new DateOnly(2026, 8, 20));

        await EnrolAsync(
            provider, annualDays: 28, minServiceDays: 90, from: new DateOnly(2026, 8, 20));

        LeaveBalanceDto annual = await AnnualAsync(provider);

        Assert.Equal(0m, annual.Entitlement);
        Assert.Equal(0m, annual.Accrued);
    }

    // Part-time by the days worked: three days on a five-day scheme is 28 × 3/5 = 16.8,
    // rounded to the nearest half day. The work schedule is where the week comes from,
    // so this also pins that the balance reads it rather than assuming five.
    [SkippableFact]
    public async Task PartTimeStaffAreProRatedFromTheirWorkSchedule()
    {
        ServiceProvider provider = await ArrangeAsync();

        WorkScheduleResult schedule = await Resolve<IWorkScheduleService>(provider)
            .CreateAsync(new WorkScheduleRequest
            {
                Name = "Three days",
                BreakMinutes = 60,
                Days = new Dictionary<string, WorkingHoursDto>
                {
                    ["monday"] = Nine(),
                    ["tuesday"] = Nine(),
                    ["wednesday"] = Nine(),
                },
            });

        Assert.True(schedule.Succeeded, schedule.Outcome.ToString());

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            Employee employee = await seed.Employees.FirstAsync(row => row.Id == _employeeId);
            employee.WorkScheduleId = schedule.Schedule!.Id;
            await seed.SaveChangesAsync();
        }

        await EnrolAsync(provider, annualDays: 28);

        LeaveBalanceDto annual = await AnnualAsync(provider);

        Assert.Equal(17m, annual.Entitlement);
    }
}
