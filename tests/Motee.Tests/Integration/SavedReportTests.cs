using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Reports;
using Motee.Domain.Employees;
using Motee.Domain.Reports;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// Saved report definitions.
//
// The definition, never the rows — a report that stored its answer would still read as
// March in December. The rule worth pinning hardest is that a save goes through the
// same checks a run does: a saved report nobody can run is worse than a refused save,
// because it sits in the list looking usable until somebody clicks it.
[Collection(PostgresCollection.Name)]
public class SavedReportTests(PostgresFixture fixture)
{
    private readonly MovableClock _clock = new(
        new DateTimeOffset(new DateTime(2026, 6, 30, 8, 0, 0, DateTimeKind.Utc)));

    private Guid _tenantId;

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
            CountryCode = "GB",
        });

        Assert.True(registration.Succeeded, string.Join("; ", registration.Errors));

        _tenantId = registration.TenantId;

        ServiceProvider provider = fixture.BuildProvider(
            services => services.AddSingleton<TimeProvider>(_clock));

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;

        // The owner, so every dataset is readable and the catalogue checks pass.
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            registration.UserId.ToString();

        return provider;
    }

    private static IReportService Reports(ServiceProvider provider) =>
        provider.CreateScope().ServiceProvider.GetRequiredService<IReportService>();

    private static SavedReportRequest Definition(
        string name = "Active engineers",
        string dataset = "employees",
        IReadOnlyList<string>? columns = null,
        IReadOnlyDictionary<string, string?>? filters = null,
        bool shared = true) => new()
        {
            Name = name,
            Description = "The people we have, by department.",
            Dataset = dataset,
            Columns = columns ?? ["fullName", "department"],
            Filters = filters,
            IsShared = shared,
        };

    // ── saving ──────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task ADefinitionIsSavedAndListed()
    {
        ServiceProvider provider = await ArrangeAsync();

        SavedReportResult saved = await Reports(provider).SaveAsync(null, Definition());

        Assert.True(saved.Succeeded, $"{saved.Outcome} / {saved.Refusal}");

        SavedReportDto listed = Assert.Single(await Reports(provider).SavedAsync());

        Assert.Equal("Active engineers", listed.Name);
        Assert.Equal("employees", listed.Dataset);
        Assert.Equal(["fullName", "department"], listed.Columns);
        Assert.True(listed.IsShared);
        Assert.True(listed.IsMine);

        // The dataset's own label, so the list reads as "Employees" rather than
        // "employees".
        Assert.False(string.IsNullOrWhiteSpace(listed.DatasetLabel));
    }

    [SkippableFact]
    public async Task ADefinitionIsEditedInPlace()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid id = (await Reports(provider).SaveAsync(null, Definition())).Report!.Id;

        SavedReportResult updated = await Reports(provider).SaveAsync(
            id, Definition(columns: ["fullName"]));

        Assert.True(updated.Succeeded, $"{updated.Outcome} / {updated.Refusal}");
        Assert.Equal(["fullName"], updated.Report!.Columns);

        Assert.Single(await Reports(provider).SavedAsync());
    }

    // Filters survive the round trip through jsonb. Worth its own test because the
    // column is serialised behind a value converter: a missing comparer would make the
    // save a no-op and the filters would read back empty with no error anywhere.
    [SkippableFact]
    public async Task FiltersSurviveReadingTheDefinitionBack()
    {
        ServiceProvider provider = await ArrangeAsync();

        await Reports(provider).SaveAsync(null, Definition(
            filters: new Dictionary<string, string?> { ["department"] = "Engineering" }));

        SavedReportDto listed = Assert.Single(await Reports(provider).SavedAsync());

        Assert.Equal("Engineering", listed.Filters["department"]);
    }

    [SkippableFact]
    public async Task ADefinitionWithNoNameIsRefused()
    {
        ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            SavedReportRefusal.NameRequired,
            (await Reports(provider).SaveAsync(null, Definition(name: "  "))).Refusal);
    }

    // Two reports called "Headcount" is a picker nobody can use, and the figures behind
    // them differ.
    [SkippableFact]
    public async Task TwoDefinitionsCannotShareAName()
    {
        ServiceProvider provider = await ArrangeAsync();

        Assert.True((await Reports(provider).SaveAsync(null, Definition())).Succeeded);

        SavedReportResult again = await Reports(provider)
            .SaveAsync(null, Definition(name: "active engineers"));

        Assert.Equal(SavedReportRefusal.DuplicateName, again.Refusal);
    }

    // The name check has to exclude the report being edited, or saving a form without
    // touching the name refuses itself.
    [SkippableFact]
    public async Task ADefinitionCanBeSavedWithoutChangingItsOwnName()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid id = (await Reports(provider).SaveAsync(null, Definition())).Report!.Id;

        SavedReportResult updated = await Reports(provider)
            .SaveAsync(id, Definition(columns: ["fullName"]));

        Assert.True(updated.Succeeded, $"{updated.Outcome} / {updated.Refusal}");
    }

    // A dataset the catalogue does not offer could never run, so it is refused at the
    // point of saving rather than left in the list looking usable.
    [SkippableFact]
    public async Task ADefinitionNamingAnUnknownDatasetIsRefused()
    {
        ServiceProvider provider = await ArrangeAsync();

        SavedReportResult saved = await Reports(provider)
            .SaveAsync(null, Definition(dataset: "unicorns"));

        Assert.Equal(SavedReportRefusal.UnknownDataset, saved.Refusal);
        Assert.Equal("unicorns", saved.Offending);
    }

    // And a filter the dataset cannot narrow on is refused for the same reason the run
    // refuses it: a report that quietly drops a filter answers a different question.
    [SkippableFact]
    public async Task ADefinitionFilteringOnAnImpossibleColumnIsRefused()
    {
        ServiceProvider provider = await ArrangeAsync();

        SavedReportResult saved = await Reports(provider).SaveAsync(null, Definition(
            filters: new Dictionary<string, string?> { ["nonsense"] = "x" }));

        Assert.Equal(SavedReportRefusal.UnknownColumn, saved.Refusal);
        Assert.Equal("nonsense", saved.Offending);
    }

    // Columns are narrowed to the ones the caller may read, so a saved report cannot
    // smuggle a column past the catalogue's own gating.
    [SkippableFact]
    public async Task UnknownColumnsAreDroppedRatherThanStored()
    {
        ServiceProvider provider = await ArrangeAsync();

        SavedReportResult saved = await Reports(provider).SaveAsync(
            null, Definition(columns: ["fullName", "notAColumn"]));

        Assert.True(saved.Succeeded, $"{saved.Outcome} / {saved.Refusal}");
        Assert.DoesNotContain("notAColumn", saved.Report!.Columns);
    }

    // ── sharing ─────────────────────────────────────────────────────────────

    // A private draft is its author's. Another user does not see it, which is the whole
    // difference between a draft and a company report.
    [SkippableFact]
    public async Task APrivateDraftIsHiddenFromOtherUsers()
    {
        ServiceProvider provider = await ArrangeAsync();

        await Reports(provider).SaveAsync(null, Definition(shared: false));

        Assert.Single(await Reports(provider).SavedAsync());

        // Somebody else signs in.
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            Guid.NewGuid().ToString();

        Assert.Empty(await Reports(provider).SavedAsync());
    }

    // A shared report still goes through the dataset check for whoever is reading it.
    //
    // Somebody with no access level cannot read the employees dataset, so a shared
    // report over it is not listed for them — sharing a definition does not share the
    // data behind it, which is the distinction that keeps a saved report from being a
    // way around the catalogue's own gating.
    [SkippableFact]
    public async Task ASharedDefinitionIsStillHiddenFromSomebodyWhoCannotReadItsDataset()
    {
        ServiceProvider provider = await ArrangeAsync();

        await Reports(provider).SaveAsync(null, Definition());

        Assert.Single(await Reports(provider).SavedAsync());

        // Somebody with no permissions at all signs in.
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            Guid.NewGuid().ToString();

        Assert.Empty(await Reports(provider).SavedAsync());
    }

    // And they cannot edit it either — refused on the dataset before ownership is even
    // reached, which is the stricter of the two refusals and the right order.
    [SkippableFact]
    public async Task SomebodyWhoCannotReadTheDatasetCannotEditTheDefinition()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid id = (await Reports(provider).SaveAsync(null, Definition())).Report!.Id;

        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            Guid.NewGuid().ToString();

        SavedReportResult refused = await Reports(provider)
            .SaveAsync(id, Definition(name: "Renamed"));

        Assert.False(refused.Succeeded);
        Assert.Equal(SavedReportRefusal.UnknownDataset, refused.Refusal);
    }

    // ── removing ────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task ADefinitionIsRemoved()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid id = (await Reports(provider).SaveAsync(null, Definition())).Report!.Id;

        Assert.True((await Reports(provider).RemoveSavedAsync(id)).Succeeded);
        Assert.Empty(await Reports(provider).SavedAsync());
    }

    [SkippableFact]
    public async Task RemovingADefinitionThatDoesNotExistIsNotFound()
    {
        ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            SavedReportOutcome.NotFound,
            (await Reports(provider).RemoveSavedAsync(Guid.NewGuid())).Outcome);
    }

    // A shared report is the company's, so anybody can fix or remove it — one only its
    // author can touch is a report that rots the day they leave. Removal checks
    // ownership rather than the dataset, because deleting a definition reveals nothing
    // about the data behind it.
    [SkippableFact]
    public async Task ASharedDefinitionCanBeRemovedByAnotherUser()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid id = (await Reports(provider).SaveAsync(null, Definition())).Report!.Id;

        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            Guid.NewGuid().ToString();

        Assert.True((await Reports(provider).RemoveSavedAsync(id)).Succeeded);
    }

    // Somebody else's private draft is not theirs to remove.
    [SkippableFact]
    public async Task APrivateDraftCannotBeRemovedByAnotherUser()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid id = (await Reports(provider).SaveAsync(null, Definition(shared: false)))
            .Report!.Id;

        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            Guid.NewGuid().ToString();

        SavedReportResult refused = await Reports(provider).RemoveSavedAsync(id);

        Assert.Equal(SavedReportRefusal.NotYours, refused.Refusal);
    }

    // ── the saved shape still runs ──────────────────────────────────────────

    // The point of the whole feature: what was saved can be handed back to the runner
    // and produce rows. A definition that cannot run is the failure this guards.
    [SkippableFact]
    public async Task ASavedDefinitionCanBeRunAsItStands()
    {
        ServiceProvider provider = await ArrangeAsync();

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.Employees.Add(new Employee
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                FirstName = "Ada",
                LastName = "Okafor",
                Email = "ada@acme.com",
                Status = EmployeeStatus.Active,
                StartDate = new DateOnly(2021, 1, 4),
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });

            await seed.SaveChangesAsync();
        }

        SavedReportDto saved = (await Reports(provider).SaveAsync(null, Definition()))
            .Report!;

        ReportRunResult run = await Reports(provider).RunAsync(new ReportRunRequest
        {
            Dataset = saved.Dataset,
            Columns = saved.Columns,
            Filters = saved.Filters,
        });

        Assert.True(run.Succeeded, run.Outcome.ToString());
        Assert.NotEmpty(run.Table!.Rows.Items);
        Assert.Equal(["department", "fullName"], run.Table.Rows.Items[0].Keys.Order());
    }
}
