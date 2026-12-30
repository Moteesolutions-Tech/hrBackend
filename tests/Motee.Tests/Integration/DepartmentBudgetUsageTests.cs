using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Organisation;
using Motee.Domain.Compensation;
using Motee.Domain.Employees;
using Motee.Domain.Expenses;
using Motee.Domain.Organisation;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// What a department has actually spent against its budget, from real records.
//
// BudgetUsageTests settles the arithmetic without a database. What is pinned here is
// which records are read at all: approved salary changes and reimbursed claims, and
// neither a raise still waiting on a chain nor a claim nobody has paid.
[Collection(PostgresCollection.Name)]
public class DepartmentBudgetUsageTests(PostgresFixture fixture)
{
    // April, so four months of the year are counted.
    private static readonly DateOnly Pinned = new(2026, 4, 20);

    private readonly MovableClock _clock = new(
        new DateTimeOffset(Pinned.ToDateTime(new TimeOnly(9, 0)), TimeSpan.Zero));

    private Guid _tenantId;

    [SkippableFact]
    public async Task SalariesAndPaidClaimsAddUpAgainstTheBudget()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid engineering = await DepartmentAsync(provider, 1_000_000m);
        Guid ada = await HireAsync(engineering, "Ada", new DateOnly(2025, 1, 1));

        await PayAsync(ada, new DateOnly(2025, 1, 1), 300_000m);
        await ClaimAsync(ada, 50_000m, new DateOnly(2026, 2, 10), ExpenseStatus.Reimbursed);

        BudgetUsageRow row = await UsageAsync(provider, engineering);

        Assert.Equal(1_200_000m, row.Salaries);
        Assert.Equal(50_000m, row.Expenses);
        Assert.Equal(1_250_000m, row.Used);
        Assert.Equal(4_000_000m, row.BudgetToDate);
        Assert.Equal(31, row.UsedPercent);
        Assert.Equal("Engineering", row.DepartmentName);
    }

    // A raise still with an approver is not money the department has spent, and one that
    // was turned down never will be.
    [SkippableFact]
    public async Task OnlyApprovedSalaryChangesAreCounted()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid engineering = await DepartmentAsync(provider, 1_000_000m);
        Guid ada = await HireAsync(engineering, "Ada", new DateOnly(2025, 1, 1));

        await PayAsync(ada, new DateOnly(2025, 1, 1), 300_000m);
        await PayAsync(
            ada, new DateOnly(2026, 2, 1), 500_000m, SalaryChangeStatus.PendingApproval);
        await PayAsync(ada, new DateOnly(2026, 3, 1), 900_000m, SalaryChangeStatus.Rejected);

        Assert.Equal(1_200_000m, (await UsageAsync(provider, engineering)).Salaries);
    }

    // Reimbursed, not approved. Clearing the last step of the chain means the money has
    // gone; an approved claim nobody has paid is a commitment rather than a spend.
    [SkippableFact]
    public async Task OnlyReimbursedClaimsAreCounted()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid engineering = await DepartmentAsync(provider, 1_000_000m);
        Guid ada = await HireAsync(engineering, "Ada", new DateOnly(2025, 1, 1));

        await ClaimAsync(ada, 10_000m, new DateOnly(2026, 2, 10), ExpenseStatus.Reimbursed);
        await ClaimAsync(ada, 20_000m, new DateOnly(2026, 2, 11), ExpenseStatus.Approved);
        await ClaimAsync(ada, 40_000m, new DateOnly(2026, 2, 12), ExpenseStatus.Submitted);
        await ClaimAsync(ada, 80_000m, new DateOnly(2026, 2, 13), ExpenseStatus.Draft);

        Assert.Equal(10_000m, (await UsageAsync(provider, engineering)).Expenses);
    }

    [SkippableFact]
    public async Task EachDepartmentCountsItsOwnPeople()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid engineering = await DepartmentAsync(provider, 1_000_000m);
        Guid finance = await DepartmentAsync(provider, 500_000m, "Finance", "FIN");

        Guid ada = await HireAsync(engineering, "Ada", new DateOnly(2025, 1, 1));
        Guid bisi = await HireAsync(finance, "Bisi", new DateOnly(2025, 1, 1));

        await PayAsync(ada, new DateOnly(2025, 1, 1), 300_000m);
        await PayAsync(bisi, new DateOnly(2025, 1, 1), 100_000m);

        IReadOnlyList<BudgetUsageRow> rows = await Budgets(provider).UsageAsync();

        // Three: these two and the General department every company is registered with.
        Assert.Equal(3, rows.Count);
        Assert.Equal(400_000m, rows.Single(row => row.DepartmentId == finance).Salaries);
        Assert.Equal(1_200_000m, rows.Single(row => row.DepartmentId == engineering).Salaries);
    }

    // Somebody with no department belongs to no row. There is no budget they were ever
    // set against, and inventing a row would put a figure on the screen nobody planned.
    [SkippableFact]
    public async Task SomebodyWithNoDepartmentIsCountedNowhere()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid engineering = await DepartmentAsync(provider, 1_000_000m);
        Guid nobody = await HireAsync(null, "Chidi", new DateOnly(2025, 1, 1));

        await PayAsync(nobody, new DateOnly(2025, 1, 1), 300_000m);

        Assert.Equal(0m, (await UsageAsync(provider, engineering)).Used);
    }

    // A deleted employee's pay is not a department's spend. Everybody else's is, whatever
    // their status: a leaver was paid for the months they worked.
    [SkippableFact]
    public async Task ALeaverCountsAndADeletedRecordDoesNot()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid engineering = await DepartmentAsync(provider, 1_000_000m);

        Guid left = await HireAsync(
            engineering,
            "Ada",
            new DateOnly(2025, 1, 1),
            status: EmployeeStatus.Inactive,
            leftOn: new DateOnly(2026, 2, 20));

        Guid removed = await HireAsync(
            engineering, "Gone", new DateOnly(2025, 1, 1), status: EmployeeStatus.Deleted);

        await PayAsync(left, new DateOnly(2025, 1, 1), 300_000m);
        await PayAsync(removed, new DateOnly(2025, 1, 1), 900_000m);

        // January and February for the leaver, nothing at all for the deleted record.
        Assert.Equal(600_000m, (await UsageAsync(provider, engineering)).Salaries);
    }

    [SkippableFact]
    public async Task ADepartmentWithNoBudgetStillReportsItsSpend()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid engineering = await DepartmentAsync(provider, null);
        Guid ada = await HireAsync(engineering, "Ada", new DateOnly(2025, 1, 1));

        await PayAsync(ada, new DateOnly(2025, 1, 1), 300_000m);

        BudgetUsageRow row = await UsageAsync(provider, engineering);

        Assert.Equal(1_200_000m, row.Salaries);
        Assert.Null(row.BudgetToDate);
        Assert.Null(row.UsedPercent);
    }

    // A brand-new company has one department — General, seeded at registration — and
    // nobody in it. A row of zeroes rather than no row: a department with no payroll is a
    // fact the screen should state, and an empty register reads as a broken endpoint.
    [SkippableFact]
    public async Task ABrandNewCompanyReportsItsSeededDepartmentAtZero()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        BudgetUsageRow row = Assert.Single(await Budgets(provider).UsageAsync());

        Assert.Equal("General", row.DepartmentName);
        Assert.Equal(0m, row.Used);
        Assert.Equal(4, row.Months);
        Assert.Equal(new DateOnly(2026, 1, 1), row.From);
        Assert.Equal(new DateOnly(2026, 4, 30), row.To);
    }

    // ── seeding ──────────────────────────────────────────────────────────────

    private async Task<ServiceProvider> ArrangeAsync()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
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

        return provider;
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static IDepartmentBudgetService Budgets(ServiceProvider provider) =>
        Resolve<IDepartmentBudgetService>(provider);

    private static async Task<BudgetUsageRow> UsageAsync(
        ServiceProvider provider,
        Guid departmentId) =>
        (await Budgets(provider).UsageAsync()).Single(row => row.DepartmentId == departmentId);

    private static async Task<Guid> DepartmentAsync(
        ServiceProvider provider,
        decimal? budget,
        string name = "Engineering",
        string code = "ENG")
    {
        DepartmentResult created = await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest
            {
                Name = name,
                Code = code,
                BudgetMonthly = budget,
            });

        Assert.True(created.Succeeded, created.Outcome.ToString());

        return created.Department!.Id;
    }

    private async Task<Guid> HireAsync(
        Guid? departmentId,
        string firstName,
        DateOnly startDate,
        EmployeeStatus status = EmployeeStatus.Active,
        DateOnly? leftOn = null)
    {
        Guid id = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.Employees.Add(new Employee
        {
            Id = id,
            TenantId = _tenantId,
            FirstName = firstName,
            LastName = "Okafor",
            Email = $"{firstName.ToLowerInvariant()}-{id:N}@acme.com",
            JobTitle = "Analyst",
            DepartmentId = departmentId,
            EmploymentType = EmploymentType.FullTime,
            Status = status,
            StartDate = startDate,
            DateOfLeaving = leftOn,
            OnboardingMethod = OnboardingMethod.Manual,
            CreatedAt = _clock.GetUtcNow(),
            UpdatedAt = _clock.GetUtcNow(),
        });

        await seed.SaveChangesAsync();

        return id;
    }

    private async Task PayAsync(
        Guid employeeId,
        DateOnly effectiveDate,
        decimal amount,
        SalaryChangeStatus status = SalaryChangeStatus.Approved)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.SalaryChanges.Add(new SalaryChange
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            EmployeeId = employeeId,
            NewAmount = amount,
            Currency = "NGN",
            Period = SalaryPeriod.Monthly,
            EffectiveDate = effectiveDate,
            ChangeType = SalaryChangeType.Starting,
            Status = status,
            CreatedAt = _clock.GetUtcNow(),
            UpdatedAt = _clock.GetUtcNow(),
        });

        await seed.SaveChangesAsync();
    }

    private async Task ClaimAsync(
        Guid employeeId,
        decimal amount,
        DateOnly incurredOn,
        ExpenseStatus status)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.ExpenseClaims.Add(new ExpenseClaim
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            EmployeeId = employeeId,
            Title = "Taxi to the warehouse",
            Merchant = "Bolt",
            Amount = amount,
            Currency = "NGN",
            IncurredOn = incurredOn,
            Status = status,
            CreatedAt = _clock.GetUtcNow(),
            UpdatedAt = _clock.GetUtcNow(),
        });

        await seed.SaveChangesAsync();
    }
}
