using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Leave;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// The rows behind the Adjustments figure on a balance.
//
// HR grant and dock days with a reason attached, and the reason was written to a table
// nothing outside a test ever read. A balance said "Adjustments: −2" and there was no
// route by which anybody — HR or the employee — could find out why. The whole point of
// recording an adjustment as its own row rather than editing a number is that "why do I
// have 23 days when the policy says 25" stays answerable.
//
// Written before the read.
[Collection(PostgresCollection.Name)]
public class LeaveAdjustmentLedgerTests(PostgresFixture fixture)
{
    private static readonly DateOnly Pinned = new(2026, 9, 1);

    private readonly MovableClock _clock = new(
        new DateTimeOffset(Pinned.ToDateTime(new TimeOnly(8, 0)), TimeSpan.Zero));

    private Guid _tenantId;
    private Guid _employeeId;
    private Guid _colleagueId;
    private Guid _annualTypeId;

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
            CountryCode = "GB",
        });

        Assert.True(registration.Succeeded, string.Join("; ", registration.Errors));

        _tenantId = registration.TenantId;

        ServiceProvider provider = fixture.BuildProvider(
            services => services.AddSingleton<TimeProvider>(_clock));

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;

        // The signed-in account is the owner's, so an adjustment made through the
        // service records a real user id rather than none.
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            registration.UserId.ToString();

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            _annualTypeId = await seed.LeaveTypes
                .Where(type => type.Code == "annual").Select(type => type.Id).FirstAsync();

            _employeeId = Add(seed, "Ben", "ben@acme.com");
            _colleagueId = Add(seed, "Cara", "cara@acme.com");

            await seed.SaveChangesAsync();
        }

        return provider;
    }

    private Guid Add(MoteeDbContext seed, string firstName, string email)
    {
        Guid id = Guid.NewGuid();

        seed.Employees.Add(new Employee
        {
            Id = id,
            TenantId = _tenantId,
            FirstName = firstName,
            LastName = "Adeyemi",
            Email = email,
            Status = EmployeeStatus.Active,
            StartDate = new DateOnly(2018, 3, 1),
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

        return id;
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private async Task AdjustAsync(ServiceProvider provider, Guid employeeId, decimal days, string reason)
    {
        LeaveAdjustmentResult adjusted = await Resolve<ILeaveBalanceService>(provider)
            .AdjustAsync(new LeaveAdjustmentRequest
            {
                EmployeeId = employeeId,
                LeaveTypeId = _annualTypeId,
                Days = days,
                Reason = reason,
            });

        Assert.True(adjusted.Succeeded, adjusted.Outcome.ToString());
    }

    [SkippableFact]
    public async Task EveryAdjustmentComesBackWithItsReason()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await AdjustAsync(provider, _employeeId, 3m, "Three days for the launch weekend.");

        _clock.Advance(TimeSpan.FromHours(1));

        await AdjustAsync(provider, _employeeId, -2m, "Two days taken but never booked.");

        IReadOnlyList<LeaveAdjustmentDto> ledger = (await Resolve<ILeaveBalanceService>(provider)
            .AdjustmentsAsync(Viewer.Everything, _employeeId))!;

        // Newest first: the most recent change is the one somebody querying their
        // balance is asking about.
        Assert.Collection(
            ledger,
            entry =>
            {
                Assert.Equal(-2m, entry.Days);
                Assert.Equal("Two days taken but never booked.", entry.Reason);
            },
            entry =>
            {
                Assert.Equal(3m, entry.Days);
                Assert.Equal("Three days for the launch weekend.", entry.Reason);
            });

        Assert.All(ledger, entry =>
        {
            Assert.Equal(_annualTypeId, entry.LeaveTypeId);
            Assert.Equal("Annual Leave", entry.LeaveTypeName);
            Assert.Equal("Ada Okafor", entry.AddedBy);
        });
    }

    // The figure on the balance and the rows explaining it have to be the same arithmetic,
    // or the screen shows a total its own breakdown contradicts.
    [SkippableFact]
    public async Task TheRowsAddUpToTheFigureOnTheBalance()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await AdjustAsync(provider, _employeeId, 3m, "Three days for the launch weekend.");
        await AdjustAsync(provider, _employeeId, -2m, "Two days taken but never booked.");

        ILeaveBalanceService balances = Resolve<ILeaveBalanceService>(provider);

        LeaveBalanceDto balance = (await balances.ForAsync(_employeeId, _annualTypeId))!;

        IReadOnlyList<LeaveAdjustmentDto> ledger =
            (await balances.AdjustmentsAsync(Viewer.Everything, _employeeId))!;

        Assert.Equal(balance.Adjustments, ledger.Sum(entry => entry.Days));
    }

    [SkippableFact]
    public async Task SomebodyWithNoAdjustmentsHasAnEmptyLedger()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Empty((await Resolve<ILeaveBalanceService>(provider)
            .AdjustmentsAsync(Viewer.Everything, _employeeId))!);
    }

    // The same rule as the balance itself: an employee can see their own, and not a
    // colleague's. Empty would be the wrong answer — the endpoint answers null as not
    // found, because "reachable but has nothing" and "none of your business" must not
    // read the same.
    [SkippableFact]
    public async Task AColleaguesLedgerIsOutOfReach()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await AdjustAsync(provider, _colleagueId, 3m, "Three days for the launch weekend.");

        ILeaveBalanceService balances = Resolve<ILeaveBalanceService>(provider);

        Assert.Null(await balances.AdjustmentsAsync(
            Viewer.Themselves(_employeeId), _colleagueId));

        Assert.NotNull(await balances.AdjustmentsAsync(
            Viewer.Themselves(_colleagueId), _colleagueId));
    }

    // Adjustments belong to the leave year they were made against, like the balance they
    // explain. Last year's grant must not appear in this year's breakdown and move a
    // total it no longer contributes to.
    [SkippableFact]
    public async Task LastYearsAdjustmentsStayInLastYear()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ILeaveBalanceService balances = Resolve<ILeaveBalanceService>(provider);

        Assert.True((await balances.AdjustAsync(new LeaveAdjustmentRequest
        {
            EmployeeId = _employeeId,
            LeaveTypeId = _annualTypeId,
            Days = 4m,
            Reason = "Carried by hand when the scheme changed.",
            AsAt = Pinned.AddYears(-1),
        })).Succeeded);

        await AdjustAsync(provider, _employeeId, -1m, "A day owed back.");

        LeaveAdjustmentDto thisYear = Assert.Single(
            (await balances.AdjustmentsAsync(Viewer.Everything, _employeeId))!);

        Assert.Equal(-1m, thisYear.Days);

        LeaveAdjustmentDto lastYear = Assert.Single(
            (await balances.AdjustmentsAsync(
                Viewer.Everything, _employeeId, Pinned.AddYears(-1)))!);

        Assert.Equal(4m, lastYear.Days);
    }
}
