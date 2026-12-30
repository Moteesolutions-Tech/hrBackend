using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Headcount;
using Motee.Application.Organisation;
using Motee.Domain.Headcount;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// Headcount what-if scenarios: "what if we grew Engineering by twenty percent?"
//
// Storage only, which is the whole of what was asked for. The projection — expected
// leavers, hires required, the cost of them — is worked out by the frontend from the
// scenario and the live plan, and moving that here would be a second implementation of
// arithmetic that already agrees with what the screen draws.
//
// A scenario never writes back into the plan. That is what makes it a what-if, and
// keeping them in separate tables is what makes it impossible rather than merely
// discouraged: there is no path from here to headcount_plans.
//
// Adjustments are held as jsonb on the scenario rather than as rows of their own. They
// are read with their scenario, replaced with it, and never queried across — the same
// shape as a vacancy's application form.
//
// Written before the service.
[Collection(PostgresCollection.Name)]
public class HeadcountScenarioTests(PostgresFixture fixture)
{
    private readonly MovableClock _clock = new(
        new DateTimeOffset(2026, 6, 15, 9, 0, 0, TimeSpan.Zero));

    private Guid _tenantId;
    private Guid _ownerUserId;
    private Guid _engineeringId;
    private Guid _salesId;

    [SkippableFact]
    public async Task ACompanyStartsWithNoScenarios()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Empty(await Scenarios(provider).ListAsync());
    }

    [SkippableFact]
    public async Task AScenarioIsSavedWithItsAdjustments()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        ScenarioResult saved = await Scenarios(provider).SaveAsync(new ScenarioRequest
        {
            Name = "Aggressive growth",
            Description = "Platform team doubles, sales holds.",
            BasePeriod = "Q3 2026",
            Adjustments =
            [
                Adjustment(_engineeringId, 12, 10m, 2_500_000m),
                Adjustment(_salesId, 0, 15m),
            ],
        });

        Assert.True(saved.Succeeded, $"{saved.Outcome} / {saved.Refusal}");

        ScenarioDto scenario = Assert.Single(await Scenarios(provider).ListAsync());

        Assert.Equal("Aggressive growth", scenario.Name);
        Assert.Equal("Platform team doubles, sales holds.", scenario.Description);
        Assert.Equal("Q3 2026", scenario.BasePeriod);
        Assert.Equal(2, scenario.Adjustments.Count);

        ScenarioAdjustmentDto engineering = scenario.Adjustments
            .Single(row => row.DepartmentId == _engineeringId);

        Assert.Equal(12, engineering.HeadcountChange);
        Assert.Equal(10m, engineering.AttritionRate);
        Assert.Equal(2_500_000m, engineering.CostPerHire);

        // Null rather than nought where the scenario did not state one: "we have not
        // costed this" and "hiring here is free" are different claims, and the screen
        // falls back to the department's own average for the first.
        Assert.Null(scenario.Adjustments.Single(row => row.DepartmentId == _salesId).CostPerHire);
    }

    // The department's name beside its id, so the screen can render a scenario without
    // joining it back to the plan board itself.
    [SkippableFact]
    public async Task TheDepartmentNameComesBackBesideItsId()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await SaveAsync(provider);

        ScenarioDto scenario = Assert.Single(await Scenarios(provider).ListAsync());

        Assert.Equal(
            "Engineering",
            scenario.Adjustments.Single(row => row.DepartmentId == _engineeringId).DepartmentName);
    }

    // Who built it and when. A planning assumption is somebody's, and a scenario with no
    // author is one nobody can be asked about.
    [SkippableFact]
    public async Task AScenarioRecordsWhoBuiltItAndWhen()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await SaveAsync(provider);

        ScenarioDto scenario = Assert.Single(await Scenarios(provider).ListAsync());

        Assert.Equal(_clock.GetUtcNow(), scenario.CreatedAt);
        Assert.False(string.IsNullOrWhiteSpace(scenario.CreatedBy));
    }

    [SkippableFact]
    public async Task AScenarioNeedsAName()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        ScenarioResult saved = await Scenarios(provider).SaveAsync(
            Request() with { Name = "   " });

        Assert.False(saved.Succeeded);
        Assert.Equal(ScenarioRefusal.NameRequired, saved.Refusal);
    }

    // The same grammar the plan board already validates — "Q3 2026" or "FY 2026". A
    // scenario modelled against a period nothing can parse projects against nothing.
    [SkippableFact]
    public async Task AScenarioNeedsAPeriodThePlannerUnderstands()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        ScenarioResult saved = await Scenarios(provider).SaveAsync(
            Request() with { BasePeriod = "next year" });

        Assert.False(saved.Succeeded);
        Assert.Equal(ScenarioRefusal.PeriodNotUnderstood, saved.Refusal);
    }

    [SkippableFact]
    public async Task AFullYearPeriodIsFine()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        ScenarioResult saved = await Scenarios(provider).SaveAsync(
            Request() with { BasePeriod = "FY 2027" });

        Assert.True(saved.Succeeded, $"{saved.Outcome} / {saved.Refusal}");
    }

    [SkippableFact]
    public async Task AnAdjustmentMustNameADepartmentThatExists()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        ScenarioResult saved = await Scenarios(provider).SaveAsync(
            Request() with { Adjustments = [Adjustment(Guid.NewGuid(), 5, 10m)] });

        Assert.False(saved.Succeeded);
        Assert.Equal(ScenarioRefusal.UnknownDepartment, saved.Refusal);
    }

    // Another company's department is another company's. Refused the same way as one that
    // does not exist, because the scenario would otherwise name a department this company
    // cannot see and the screen would render a blank row.
    [SkippableFact]
    public async Task AnotherCompanysDepartmentIsNotADepartment()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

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

        Guid theirs;

        await using (MoteeDbContext seed = fixture.CreateContext(other.TenantId))
        {
            theirs = Guid.NewGuid();

            seed.Departments.Add(new Motee.Domain.Organisation.Department
            {
                Id = theirs,
                TenantId = other.TenantId,
                Name = "Operations",
                Code = "OPS",
                CreatedAt = _clock.GetUtcNow(),
                UpdatedAt = _clock.GetUtcNow(),
            });

            await seed.SaveChangesAsync();
        }

        ScenarioResult saved = await Scenarios(provider).SaveAsync(
            Request() with { Adjustments = [Adjustment(theirs, 5, 10m)] });

        Assert.False(saved.Succeeded);
        Assert.Equal(ScenarioRefusal.UnknownDepartment, saved.Refusal);
    }

    // Two adjustments for one department is two answers to one question, and the screen
    // would render whichever it read first.
    [SkippableFact]
    public async Task ADepartmentCannotBeAdjustedTwiceInOneScenario()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        ScenarioResult saved = await Scenarios(provider).SaveAsync(
            Request() with
            {
                Adjustments =
                [
                    Adjustment(_engineeringId, 5, 10m),
                    Adjustment(_engineeringId, 8, 12m),
                ],
            });

        Assert.False(saved.Succeeded);
        Assert.Equal(ScenarioRefusal.DepartmentAdjustedTwice, saved.Refusal);
    }

    [SkippableTheory]
    [InlineData(-1)]
    [InlineData(101)]
    public async Task AnAttritionRateOutsideNoughtToAHundredIsRefused(int rate)
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        ScenarioResult saved = await Scenarios(provider).SaveAsync(
            Request() with { Adjustments = [Adjustment(_engineeringId, 5, rate)] });

        Assert.False(saved.Succeeded);
        Assert.Equal(ScenarioRefusal.AttritionRateOutOfRange, saved.Refusal);
    }

    // Negative is how a scenario models shrinking, so it has to be allowed — but a cost
    // per hire below zero is money arriving for hiring somebody.
    [SkippableFact]
    public async Task AHeadcountChangeMayBeNegativeButACostMayNot()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Assert.True((await Scenarios(provider).SaveAsync(
            Request() with { Adjustments = [Adjustment(_engineeringId, -4, 10m)] })).Succeeded);

        ScenarioResult saved = await Scenarios(provider).SaveAsync(
            Request() with
            {
                Name = "Second",
                Adjustments = [Adjustment(_engineeringId, 4, 10m, -1m)],
            });

        Assert.False(saved.Succeeded);
        Assert.Equal(ScenarioRefusal.CostOutOfRange, saved.Refusal);
    }

    [SkippableFact]
    public async Task AScenarioIsEdited()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await SaveAsync(provider)).Scenario!.Id;

        ScenarioResult edited = await Scenarios(provider).UpdateAsync(id, new ScenarioRequest
        {
            Name = "Aggressive growth (revised)",
            BasePeriod = "Q4 2026",
            Adjustments = [Adjustment(_salesId, 3, 20m)],
        });

        Assert.True(edited.Succeeded, $"{edited.Outcome} / {edited.Refusal}");

        ScenarioDto scenario = Assert.Single(await Scenarios(provider).ListAsync());

        Assert.Equal("Aggressive growth (revised)", scenario.Name);
        Assert.Equal("Q4 2026", scenario.BasePeriod);

        // Replaced wholesale, so a department left out is a department no longer adjusted
        // — the same rule as saving an employee's skills, and for the same reason: a
        // patch would make removal indistinguishable from omission.
        ScenarioAdjustmentDto only = Assert.Single(scenario.Adjustments);

        Assert.Equal(_salesId, only.DepartmentId);
    }

    // Provenance survives an edit, which the frontend's own reducer is careful about too.
    // Revising an assumption does not make the reviser its author.
    [SkippableFact]
    public async Task EditingAScenarioKeepsWhoBuiltItAndWhen()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        ScenarioDto first = (await SaveAsync(provider)).Scenario!;

        _clock.Advance(TimeSpan.FromDays(10));

        ScenarioResult edited = await Scenarios(provider).UpdateAsync(
            first.Id, Request() with { Name = "Revised" });

        Assert.True(edited.Succeeded, $"{edited.Outcome} / {edited.Refusal}");
        Assert.Equal(first.CreatedAt, edited.Scenario!.CreatedAt);
        Assert.Equal(first.CreatedBy, edited.Scenario.CreatedBy);
    }

    [SkippableFact]
    public async Task EditingSomethingThatIsNotThereIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        ScenarioResult edited = await Scenarios(provider)
            .UpdateAsync(Guid.NewGuid(), Request());

        Assert.False(edited.Succeeded);
        Assert.Equal(ScenarioOutcome.NotFound, edited.Outcome);
    }

    [SkippableFact]
    public async Task AScenarioIsDeleted()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await SaveAsync(provider)).Scenario!.Id;

        Assert.Equal(ScenarioOutcome.Succeeded, await Scenarios(provider).DeleteAsync(id));
        Assert.Empty(await Scenarios(provider).ListAsync());
    }

    [SkippableFact]
    public async Task DeletingSomethingThatIsNotThereIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            ScenarioOutcome.NotFound, await Scenarios(provider).DeleteAsync(Guid.NewGuid()));
    }

    // A scenario is a planning assumption about a company's own people. The tenant filter
    // does the work, and this is the test that says so rather than trusting it.
    [SkippableFact]
    public async Task OneCompanysScenariosAreNotAnothers()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await SaveAsync(provider);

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

        Assert.Empty(await Scenarios(provider).ListAsync());
    }

    // Newest first. The screen lists them without sorting, so the order it is given is the
    // order it shows, and a scenario saved this morning belongs at the top.
    [SkippableFact]
    public async Task ScenariosComeBackNewestFirst()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await Scenarios(provider).SaveAsync(Request() with { Name = "First" });

        _clock.Advance(TimeSpan.FromDays(1));

        await Scenarios(provider).SaveAsync(Request() with { Name = "Second" });

        IReadOnlyList<ScenarioDto> listed = await Scenarios(provider).ListAsync();

        Assert.Equal(2, listed.Count);
        Assert.Equal("Second", listed[0].Name);
        Assert.Equal("First", listed[1].Name);
    }

    // A scenario with nothing adjusted is allowed: the screen creates one and fills in
    // departments afterwards, so refusing an empty list would block the first save.
    [SkippableFact]
    public async Task AScenarioWithNothingAdjustedYetIsAllowed()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        ScenarioResult saved = await Scenarios(provider).SaveAsync(
            Request() with { Adjustments = [] });

        Assert.True(saved.Succeeded, $"{saved.Outcome} / {saved.Refusal}");
        Assert.Empty(saved.Scenario!.Adjustments);
    }

    // ── helpers ────────────────────────────────────────────────────────────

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
        _ownerUserId = registration.UserId;

        ServiceProvider provider = fixture.BuildProvider(
            services => services.AddSingleton<TimeProvider>(_clock));

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            _ownerUserId.ToString();

        IDepartmentService departments = Resolve<IDepartmentService>(provider);

        _engineeringId = (await departments
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" }))
            .Department!.Id;

        _salesId = (await departments
            .CreateAsync(new DepartmentRequest { Name = "Sales", Code = "SAL" }))
            .Department!.Id;

        return provider;
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static IHeadcountScenarioService Scenarios(ServiceProvider provider) =>
        Resolve<IHeadcountScenarioService>(provider);

    private Task<ScenarioResult> SaveAsync(ServiceProvider provider) =>
        Scenarios(provider).SaveAsync(Request());

    private ScenarioRequest Request() => new()
    {
        Name = "Aggressive growth",
        Description = "Platform team doubles, sales holds.",
        BasePeriod = "Q3 2026",
        Adjustments = [Adjustment(_engineeringId, 12, 10m, 2_500_000m)],
    };

    private static ScenarioAdjustmentRequest Adjustment(
        Guid departmentId,
        int headcountChange,
        decimal attritionRate,
        decimal? costPerHire = null) => new()
    {
        DepartmentId = departmentId,
        HeadcountChange = headcountChange,
        AttritionRate = attritionRate,
        CostPerHire = costPerHire,
    };
}
