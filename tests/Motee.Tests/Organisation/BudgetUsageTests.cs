using Motee.Domain.Compensation;
using Motee.Domain.Organisation;

namespace Motee.Tests.Organisation;

// The arithmetic behind "83% used", without a database.
//
// Every case here is one the shortcut gets wrong. Today's payroll times the months
// elapsed is right only for a department where nobody joined, nobody left and nobody was
// given a raise all year, and the figure is read by the people whose job it is to notice
// when one of those happened.
public class BudgetUsageTests
{
    // April. Four months counted, including the one in hand.
    private static readonly DateOnly Today = new(2026, 4, 20);

    private static readonly Guid Operations = Guid.NewGuid();

    private static readonly Guid Ada = Guid.NewGuid();

    private static readonly Guid Bisi = Guid.NewGuid();

    private static BudgetUsageRow Only(
        IReadOnlyList<BudgetedPerson> people,
        IReadOnlyList<BudgetedPay> pay,
        IReadOnlyList<BudgetedExpense>? expenses = null,
        decimal? budgetMonthly = 1_000_000m) =>
        Assert.Single(BudgetUsage.Of(
            [new BudgetedDepartment
            {
                Id = Operations,
                Name = "Operations",
                BudgetMonthly = budgetMonthly,
            }],
            people,
            pay,
            expenses ?? [],
            Today));

    private static BudgetedPerson Person(
        Guid id,
        DateOnly? startDate = null,
        DateOnly? leftOn = null) => new()
        {
            EmployeeId = id,
            DepartmentId = Operations,
            StartDate = startDate,
            DateOfLeaving = leftOn,
        };

    private static BudgetedPay Paid(
        Guid id,
        DateOnly from,
        decimal amount,
        SalaryPeriod period = SalaryPeriod.Monthly) => new()
        {
            EmployeeId = id,
            EffectiveDate = from,
            Amount = amount,
            Period = period,
            Currency = "NGN",
        };

    [Fact]
    public void AFullYearsEmployeeCostsTheirMonthlyPayForEveryMonthSoFar()
    {
        BudgetUsageRow row = Only(
            [Person(Ada, new DateOnly(2024, 1, 1))],
            [Paid(Ada, new DateOnly(2024, 1, 1), 300_000m)]);

        Assert.Equal(1_200_000m, row.Salaries);
        Assert.Equal(4, row.Months);
        Assert.Equal(new DateOnly(2026, 1, 1), row.From);
        Assert.Equal(new DateOnly(2026, 4, 30), row.To);
    }

    // A yearly figure is a year's pay, not a month's. Getting this wrong multiplies a
    // department's reported payroll by twelve, which is the kind of wrong that gets
    // noticed and the kind that gets a budget screen switched off.
    [Fact]
    public void AYearlyFigureIsDividedDownToTheMonth()
    {
        BudgetUsageRow row = Only(
            [Person(Ada, new DateOnly(2024, 1, 1))],
            [Paid(Ada, new DateOnly(2024, 1, 1), 3_600_000m, SalaryPeriod.Yearly)]);

        Assert.Equal(1_200_000m, row.Salaries);
    }

    // The case the shortcut gets wrong. Today's rate times four months would charge the
    // department January and February at a figure nobody was on until March.
    [Fact]
    public void ARaiseCostsTheOldRateUntilItTakesEffect()
    {
        BudgetUsageRow row = Only(
            [Person(Ada, new DateOnly(2024, 1, 1))],
            [
                Paid(Ada, new DateOnly(2024, 1, 1), 300_000m),
                Paid(Ada, new DateOnly(2026, 3, 1), 400_000m),
            ]);

        // January and February at 300,000, March and April at 400,000.
        Assert.Equal(1_400_000m, row.Salaries);
    }

    // Whole months, never pro-rated: payroll runs monthly, so a figure that splits March
    // in half reconciles against nothing. The consequence, stated rather than hidden —
    // a raise dated the 15th is charged from the following month.
    [Fact]
    public void ARaiseDatedMidMonthCountsFromTheMonthAfter()
    {
        BudgetUsageRow row = Only(
            [Person(Ada, new DateOnly(2024, 1, 1))],
            [
                Paid(Ada, new DateOnly(2024, 1, 1), 300_000m),
                Paid(Ada, new DateOnly(2026, 3, 15), 400_000m),
            ]);

        // Three months at 300,000 and April at 400,000.
        Assert.Equal(1_300_000m, row.Salaries);
    }

    [Fact]
    public void SomebodyWhoJoinedInMarchCostsNothingForJanuaryOrFebruary()
    {
        BudgetUsageRow row = Only(
            [Person(Ada, new DateOnly(2026, 3, 1))],
            [Paid(Ada, new DateOnly(2026, 3, 1), 300_000m)]);

        Assert.Equal(600_000m, row.Salaries);
    }

    // Their first month is charged whole. The alternative is costing it at the rate in
    // force on the first of the month, which for a new hire is no rate at all — so
    // everybody who joined mid-month would cost the company nothing in the month they
    // arrived.
    [Fact]
    public void SomebodyWhoJoinedMidMonthIsChargedForThatWholeMonth()
    {
        BudgetUsageRow row = Only(
            [Person(Ada, new DateOnly(2026, 3, 16))],
            [Paid(Ada, new DateOnly(2026, 3, 16), 300_000m)]);

        Assert.Equal(600_000m, row.Salaries);
    }

    // A leaver's pay for the months they worked is money the department spent. Dropping
    // them would make a department look cheaper the more people left it, which is the
    // reading a budget screen exists to prevent.
    [Fact]
    public void ALeaverStillCostsTheMonthsTheyWorkedAndNoneAfter()
    {
        BudgetUsageRow row = Only(
            [Person(Ada, new DateOnly(2024, 1, 1), new DateOnly(2026, 2, 28))],
            [Paid(Ada, new DateOnly(2024, 1, 1), 300_000m)]);

        Assert.Equal(600_000m, row.Salaries);
    }

    // Imported records routinely have no start date. Reading that as "not here yet"
    // would silently drop however many of them a company has from its payroll figure.
    [Fact]
    public void NoStartDateIsReadAsInPostThroughout()
    {
        BudgetUsageRow row = Only(
            [Person(Ada)],
            [Paid(Ada, new DateOnly(2024, 1, 1), 300_000m)]);

        Assert.Equal(1_200_000m, row.Salaries);
    }

    // Nothing is invented for somebody whose pay was never recorded. Zero is the honest
    // answer, and the percentage beside it is what tells HR the figure is short.
    [Fact]
    public void SomebodyWithNoRecordedPayCostsNothing()
    {
        BudgetUsageRow row = Only([Person(Ada), Person(Bisi)], [Paid(Ada, new DateOnly(2024, 1, 1), 300_000m)]);

        Assert.Equal(1_200_000m, row.Salaries);
    }

    [Fact]
    public void PaidClaimsInTheYearAreAddedAndOnesOutsideItAreNot()
    {
        BudgetUsageRow row = Only(
            [Person(Ada, new DateOnly(2024, 1, 1))],
            [Paid(Ada, new DateOnly(2024, 1, 1), 300_000m)],
            [
                Claim(Ada, 50_000m, new DateOnly(2026, 2, 3)),
                Claim(Ada, 25_000m, new DateOnly(2026, 4, 19)),

                // Last year's, and next month's.
                Claim(Ada, 90_000m, new DateOnly(2025, 12, 30)),
                Claim(Ada, 90_000m, new DateOnly(2026, 5, 1)),
            ]);

        Assert.Equal(75_000m, row.Expenses);
        Assert.Equal(1_275_000m, row.Used);
    }

    [Fact]
    public void UsedIsMeasuredAgainstTheMonthsCountedNotTheWholeYear()
    {
        BudgetUsageRow row = Only(
            [Person(Ada, new DateOnly(2024, 1, 1))],
            [Paid(Ada, new DateOnly(2024, 1, 1), 500_000m)]);

        // Four months of a million a month is 4,000,000 budgeted, 2,000,000 spent.
        Assert.Equal(4_000_000m, row.BudgetToDate);
        Assert.Equal(12_000_000m, row.BudgetAnnual);
        Assert.Equal(50, row.UsedPercent);
    }

    // A department with no budget has no percentage to report. Zero would read as a
    // department spending nothing against a budget it has.
    [Fact]
    public void NoBudgetMeansNoPercentageRatherThanZero()
    {
        BudgetUsageRow row = Only(
            [Person(Ada, new DateOnly(2024, 1, 1))],
            [Paid(Ada, new DateOnly(2024, 1, 1), 300_000m)],
            budgetMonthly: null);

        Assert.Null(row.BudgetToDate);
        Assert.Null(row.BudgetAnnual);
        Assert.Null(row.UsedPercent);

        // The spend is still counted. A department nobody budgeted still costs money.
        Assert.Equal(1_200_000m, row.Salaries);
    }

    // Every spend against a budget of nothing is infinitely over, and any number put
    // there would be made up.
    [Fact]
    public void ABudgetOfZeroAlsoReportsNoPercentage()
    {
        BudgetUsageRow row = Only(
            [Person(Ada, new DateOnly(2024, 1, 1))],
            [Paid(Ada, new DateOnly(2024, 1, 1), 300_000m)],
            budgetMonthly: 0m);

        Assert.Equal(0m, row.BudgetToDate);
        Assert.Null(row.UsedPercent);
    }

    [Fact]
    public void OverspendingReadsPastOneHundred()
    {
        BudgetUsageRow row = Only(
            [Person(Ada, new DateOnly(2024, 1, 1))],
            [Paid(Ada, new DateOnly(2024, 1, 1), 1_500_000m)]);

        Assert.Equal(150, row.UsedPercent);
    }

    // Added up without being converted, and said so. A company paying some people in
    // GBP and others in NGN needs to know the figure is not comparable; refusing to show
    // it at all helps nobody, and showing it silently is worse than both.
    [Fact]
    public void TwoCurrenciesInOneTotalAreFlagged()
    {
        BudgetUsageRow mixed = Only(
            [Person(Ada), Person(Bisi)],
            [
                Paid(Ada, new DateOnly(2024, 1, 1), 300_000m),
                new BudgetedPay
                {
                    EmployeeId = Bisi,
                    EffectiveDate = new DateOnly(2024, 1, 1),
                    Amount = 4_000m,
                    Period = SalaryPeriod.Monthly,
                    Currency = "GBP",
                },
            ]);

        Assert.True(mixed.MixedCurrency);

        BudgetUsageRow single = Only(
            [Person(Ada)],
            [Paid(Ada, new DateOnly(2024, 1, 1), 300_000m)]);

        Assert.False(single.MixedCurrency);
    }

    // Somebody else's department is somebody else's figure.
    [Fact]
    public void PeopleInAnotherDepartmentAreNotCountedHere()
    {
        Guid finance = Guid.NewGuid();

        IReadOnlyList<BudgetUsageRow> rows = BudgetUsage.Of(
            [
                new BudgetedDepartment { Id = Operations, Name = "Operations", BudgetMonthly = 1_000_000m },
                new BudgetedDepartment { Id = finance, Name = "Finance", BudgetMonthly = 1_000_000m },
            ],
            [
                Person(Ada),
                new BudgetedPerson { EmployeeId = Bisi, DepartmentId = finance },
            ],
            [
                Paid(Ada, new DateOnly(2024, 1, 1), 300_000m),
                Paid(Bisi, new DateOnly(2024, 1, 1), 100_000m),
            ],
            [],
            Today);

        Assert.Equal(2, rows.Count);

        // Alphabetical, so a register reads the same way twice.
        Assert.Equal("Finance", rows[0].DepartmentName);
        Assert.Equal(400_000m, rows[0].Salaries);
        Assert.Equal(1_200_000m, rows[1].Salaries);
    }

    // Nobody in it, nothing spent — and still a row, because a department with no
    // payroll is a fact a budget screen should state rather than omit.
    [Fact]
    public void ADepartmentWithNobodyInItStillReportsZero()
    {
        BudgetUsageRow row = Only([], []);

        Assert.Equal(0m, row.Salaries);
        Assert.Equal(0m, row.Used);
        Assert.Equal(0, row.UsedPercent);
    }

    [Fact]
    public void NoDepartmentsMeansNoRows()
    {
        Assert.Empty(BudgetUsage.Of([], [Person(Ada)], [], [], Today));
    }

    // January, where the year so far is one month. The boundary that an off-by-one in
    // the month count lands on: zero months budgeted makes every department infinitely
    // over on New Year's Day.
    [Fact]
    public void InJanuaryTheYearSoFarIsOneMonth()
    {
        BudgetUsageRow row = Assert.Single(BudgetUsage.Of(
            [new BudgetedDepartment
            {
                Id = Operations,
                Name = "Operations",
                BudgetMonthly = 1_000_000m,
            }],
            [Person(Ada)],
            [Paid(Ada, new DateOnly(2024, 1, 1), 300_000m)],
            [],
            new DateOnly(2026, 1, 1)));

        Assert.Equal(1, row.Months);
        Assert.Equal(300_000m, row.Salaries);
        Assert.Equal(1_000_000m, row.BudgetToDate);
        Assert.Equal(30, row.UsedPercent);
        Assert.Equal(new DateOnly(2026, 1, 31), row.To);
    }

    [Fact]
    public void FebruaryInALeapYearEndsOnTheTwentyNinth()
    {
        BudgetUsageRow row = Assert.Single(BudgetUsage.Of(
            [new BudgetedDepartment { Id = Operations, Name = "Operations" }],
            [],
            [],
            [],
            new DateOnly(2028, 2, 10)));

        Assert.Equal(new DateOnly(2028, 2, 29), row.To);
    }

    private static BudgetedExpense Claim(Guid id, decimal amount, DateOnly incurredOn) => new()
    {
        EmployeeId = id,
        Amount = amount,
        IncurredOn = incurredOn,
        Currency = "NGN",
    };
}
