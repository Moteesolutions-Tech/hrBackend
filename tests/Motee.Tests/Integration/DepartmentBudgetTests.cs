using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Organisation;
using Motee.Domain.Organisation;

namespace Motee.Tests.Integration;

// Splitting a department's monthly budget across categories.
//
// The percentage is what is stored. The amount is worked out from the
// department's own budget_monthly on every read, so changing a budget moves
// every figure with it — a stored amount would disagree with the budget above
// it the first time somebody revised one.
//
// The categories belong to the company, not to the department: five companies
// have five different ideas of what a department spends money on, but one
// company's departments are compared against each other and would stop being
// comparable if each had its own list.
//
// Written before the service.
[Collection(PostgresCollection.Name)]
public class DepartmentBudgetTests(PostgresFixture fixture)
{
    private Guid _tenantId;

    // ── the starter categories ──────────────────────────────────────────────

    // Seeded at registration rather than returned as a fallback when the table
    // is empty. A fallback is a second place the list lives, and the day
    // somebody deletes a category it would come back.
    [SkippableFact]
    public async Task ANewCompanyStartsWithTheFiveStarterCategories()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        IReadOnlyList<BudgetCategoryDto> categories = await Budgets(provider)
            .CategoriesAsync();

        Assert.Equal(
            [
                "Salaries & Benefits",
                "Equipment & Tools",
                "Travel & Logistics",
                "Training & Learning",
                "Miscellaneous",
            ],
            categories.Select(category => category.Name));
    }

    [SkippableFact]
    public async Task TheStarterCategoriesAddUpToAHundred()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        IReadOnlyList<BudgetCategoryDto> categories = await Budgets(provider)
            .CategoriesAsync();

        Assert.Equal(100m, categories.Sum(category => category.Percentage));
    }

    // ── saving ──────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task TheCategoriesCanBeReplaced()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        BudgetCategoriesResult saved = await Budgets(provider).SaveCategoriesAsync(
            Categories(("People", 80m), ("Everything else", 20m)));

        Assert.True(saved.Succeeded, saved.Refusal.ToString());

        IReadOnlyList<BudgetCategoryDto> categories = await Budgets(provider)
            .CategoriesAsync();

        Assert.Equal(["People", "Everything else"], categories.Select(row => row.Name));
    }

    // The order they were sent in is the order they come back: the screen draws
    // them as a stacked list and re-sorting it on every save would make the
    // chart jump about.
    [SkippableFact]
    public async Task TheOrderTheyWereSavedInIsTheOrderTheyComeBack()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await Budgets(provider).SaveCategoriesAsync(
            Categories(("Zebra", 10m), ("Apple", 10m), ("Mango", 10m)));

        IReadOnlyList<BudgetCategoryDto> categories = await Budgets(provider)
            .CategoriesAsync();

        Assert.Equal(["Zebra", "Apple", "Mango"], categories.Select(row => row.Name));
    }

    [SkippableFact]
    public async Task ACategoryNeedsAName()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        BudgetCategoriesResult saved = await Budgets(provider).SaveCategoriesAsync(
            Categories(("   ", 50m)));

        Assert.False(saved.Succeeded);
        Assert.Equal(BudgetCategoryRefusal.NameRequired, saved.Refusal);
    }

    // Two categories with one name is two bars with one label, and nobody
    // reading the chart could tell which was which.
    [SkippableFact]
    public async Task TwoCategoriesCannotShareAName()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        BudgetCategoriesResult saved = await Budgets(provider).SaveCategoriesAsync(
            Categories(("Travel", 10m), ("travel", 10m)));

        Assert.False(saved.Succeeded);
        Assert.Equal(BudgetCategoryRefusal.DuplicateName, saved.Refusal);
    }

    [SkippableTheory]
    [InlineData(-1)]
    [InlineData(101)]
    public async Task APercentageOutsideNoughtToAHundredIsRefused(int percentage)
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        BudgetCategoriesResult saved = await Budgets(provider).SaveCategoriesAsync(
            Categories(("Travel", percentage)));

        Assert.False(saved.Succeeded);
        Assert.Equal(BudgetCategoryRefusal.PercentageOutOfRange, saved.Refusal);
    }

    [SkippableFact]
    public async Task ASplitAddingUpToOverAHundredIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        BudgetCategoriesResult saved = await Budgets(provider).SaveCategoriesAsync(
            Categories(("Salaries", 80m), ("Equipment", 15m), ("Travel", 10m)));

        Assert.False(saved.Succeeded);
        Assert.Equal(BudgetCategoryRefusal.OverAllocated, saved.Refusal);
    }

    // Under a hundred is allowed. HR building the list a row at a time is
    // under a hundred for most of the time they are doing it, and refusing
    // that would mean the form could only ever be saved complete.
    [SkippableFact]
    public async Task ASplitAddingUpToLessThanAHundredIsAllowed()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        BudgetCategoriesResult saved = await Budgets(provider).SaveCategoriesAsync(
            Categories(("Salaries", 60m)));

        Assert.True(saved.Succeeded, saved.Refusal.ToString());
    }

    // Exactly a hundred is the normal case and must not be caught by an
    // off-by-one in the over-allocation check.
    [SkippableFact]
    public async Task ASplitAddingUpToExactlyAHundredIsAllowed()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        BudgetCategoriesResult saved = await Budgets(provider).SaveCategoriesAsync(
            Categories(("Salaries", 72.5m), ("Equipment", 27.5m)));

        Assert.True(saved.Succeeded, saved.Refusal.ToString());
    }

    // A company that does not want a split at all. Allowed, and the department
    // then reports its whole budget as unallocated rather than as nothing.
    [SkippableFact]
    public async Task AllTheCategoriesCanBeRemoved()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid departmentId = await DepartmentAsync(provider, 1_000_000m);

        Assert.True((await Budgets(provider).SaveCategoriesAsync(Categories())).Succeeded);

        DepartmentBudgetDto split = (await Budgets(provider).SplitAsync(departmentId))!;

        Assert.Empty(split.Rows);
        Assert.Equal(100m, split.UnallocatedPercentage);
        Assert.Equal(1_000_000m, split.UnallocatedAmount);
    }

    [SkippableFact]
    public async Task OneCompanysCategoriesAreNotAnothers()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await Budgets(provider).SaveCategoriesAsync(Categories(("People", 90m)));

        RegisterTenantResult other = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Owner",
            LastName = "Bello",
            Email = "owner@other.com",
            CompanyName = "Other Limited",
            Password = "correct-horse",
            CountryCode = "NG",
        });

        Assert.True(other.Succeeded, string.Join("; ", other.Errors));

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = other.TenantId;

        // Their own five, not ours.
        IReadOnlyList<BudgetCategoryDto> theirs = await Budgets(provider).CategoriesAsync();

        Assert.Equal(5, theirs.Count);
        Assert.DoesNotContain(theirs, category => category.Name == "People");
    }

    // ── the split, per department ───────────────────────────────────────────

    [SkippableFact]
    public async Task TheSplitIsCostedFromTheDepartmentsOwnBudget()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid departmentId = await DepartmentAsync(provider, 2_000_000m);

        DepartmentBudgetDto split = (await Budgets(provider).SplitAsync(departmentId))!;

        Assert.Equal(2_000_000m, split.BudgetMonthly);

        DepartmentBudgetRowDto salaries = split.Rows[0];

        Assert.Equal("Salaries & Benefits", salaries.Name);
        Assert.Equal(72m, salaries.Percentage);
        Assert.Equal(1_440_000m, salaries.Amount);
    }

    // Two departments, one list of categories, two different sets of amounts.
    [SkippableFact]
    public async Task TwoDepartmentsSplitTheirOwnBudgetsBySameCategories()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid engineering = await DepartmentAsync(provider, 2_000_000m);
        Guid sales = await DepartmentAsync(provider, 500_000m, "Sales", "SAL");

        DepartmentBudgetDto first = (await Budgets(provider).SplitAsync(engineering))!;
        DepartmentBudgetDto second = (await Budgets(provider).SplitAsync(sales))!;

        Assert.Equal(1_440_000m, first.Rows[0].Amount);
        Assert.Equal(360_000m, second.Rows[0].Amount);
        Assert.Equal(first.Rows[0].Percentage, second.Rows[0].Percentage);
    }

    // Null, not nought. "Nobody has set a budget for this department" and "this
    // department's budget is nothing" are different facts, and a zero on the
    // screen claims the second.
    [SkippableFact]
    public async Task ADepartmentWithNoBudgetHasNoAmounts()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid departmentId = await DepartmentAsync(provider, budget: null);

        DepartmentBudgetDto split = (await Budgets(provider).SplitAsync(departmentId))!;

        Assert.Null(split.BudgetMonthly);
        Assert.Equal(5, split.Rows.Count);
        Assert.All(split.Rows, row => Assert.Null(row.Amount));
        Assert.Null(split.UnallocatedAmount);

        // The percentages are still a fact about the company, so they stay.
        Assert.Equal(72m, split.Rows[0].Percentage);
    }

    // What is left over, reported rather than left to the reader to subtract.
    [SkippableFact]
    public async Task WhateverIsNotAllocatedIsReported()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid departmentId = await DepartmentAsync(provider, 1_000_000m);

        await Budgets(provider).SaveCategoriesAsync(
            Categories(("Salaries", 60m), ("Equipment", 15m)));

        DepartmentBudgetDto split = (await Budgets(provider).SplitAsync(departmentId))!;

        Assert.Equal(75m, split.AllocatedPercentage);
        Assert.Equal(25m, split.UnallocatedPercentage);
        Assert.Equal(250_000m, split.UnallocatedAmount);
    }

    [SkippableFact]
    public async Task AFullyAllocatedBudgetHasNothingLeftOver()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid departmentId = await DepartmentAsync(provider, 1_000_000m);

        DepartmentBudgetDto split = (await Budgets(provider).SplitAsync(departmentId))!;

        Assert.Equal(100m, split.AllocatedPercentage);
        Assert.Equal(0m, split.UnallocatedPercentage);
        Assert.Equal(0m, split.UnallocatedAmount);
    }

    [SkippableFact]
    public async Task ADepartmentThatIsNotThereHasNoSplit()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Null(await Budgets(provider).SplitAsync(Guid.NewGuid()));
    }

    // ── helpers ─────────────────────────────────────────────────────────────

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
            CountryCode = "NG",
        });

        Assert.True(registration.Succeeded, string.Join("; ", registration.Errors));

        _tenantId = registration.TenantId;

        ServiceProvider provider = fixture.BuildProvider();

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            registration.UserId.ToString();

        return provider;
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static IDepartmentBudgetService Budgets(ServiceProvider provider) =>
        Resolve<IDepartmentBudgetService>(provider);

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

    private static BudgetCategoriesRequest Categories(
        params (string Name, decimal Percentage)[] rows) => new()
        {
            Categories =
            [
                .. rows.Select(row => new BudgetCategoryRequest
                {
                    Name = row.Name,
                    Percentage = row.Percentage,
                }),
            ],
        };
}
