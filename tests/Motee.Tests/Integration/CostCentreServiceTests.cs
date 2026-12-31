using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Organisation;
using Motee.Domain.Common;
using Motee.Domain.Organisation;
using Motee.Domain.Projects;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Persistence;

namespace Motee.Tests.Integration;

[Collection(PostgresCollection.Name)]
public class CostCentreServiceTests(PostgresFixture fixture)
{
    private static CostCentreRequest Request(
        string code = "HR001",
        string name = "Human Resources",
        string? businessUnit = "Corporate Services",
        Guid? departmentId = null,
        bool isActive = true) => new()
    {
        Code = code,
        Name = name,
        BusinessUnit = businessUnit,
        DepartmentId = departmentId,
        IsActive = isActive,
    };

    private async Task<(ICostCentreService Centres, Guid TenantId, Guid DepartmentId, ServiceProvider Owned)>
        ArrangeAsync()
    {
        await fixture.ResetAsync();

        Guid tenantId = Guid.NewGuid();
        Guid departmentId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext())
        {
            seed.Tenants.Add(new Tenant
            {
                Id = tenantId,
                Name = "Acme",
                Slug = $"acme-{tenantId:N}",
                CountryCode = CountryCode.Nigeria,
            });

            seed.Departments.Add(new Department
            {
                Id = departmentId,
                TenantId = tenantId,
                Name = "Engineering",
                Code = "ENG",
                Status = DepartmentStatus.Active,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });

            await seed.SaveChangesAsync();
        }

        ServiceProvider provider = fixture.BuildProvider();
        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = tenantId;

        IServiceProvider scope = provider.CreateScope().ServiceProvider;

        return (scope.GetRequiredService<ICostCentreService>(), tenantId, departmentId, provider);
    }

    [SkippableFact]
    public async Task ACreatedCentreComesBackWithNothingBookedAgainstIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (ICostCentreService centres, _, _, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        CostCentreResult result = await centres.CreateAsync(Request());

        Assert.True(result.Succeeded);
        Assert.Equal("HR001", result.CostCentre!.Code);
        Assert.Equal("Human Resources", result.CostCentre.Name);
        Assert.Equal("Corporate Services", result.CostCentre.BusinessUnit);
        Assert.True(result.CostCentre.IsActive);
        Assert.Equal(0, result.CostCentre.UsageCount);
        Assert.Null(result.CostCentre.DepartmentId);
        Assert.Null(result.CostCentre.DepartmentName);
    }

    [SkippableFact]
    public async Task TheCodeIsUppercasedSoOneCentreCannotBeTwo()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (ICostCentreService centres, _, _, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        CostCentreResult created = await centres.CreateAsync(Request(code: " hr001 "));

        Assert.True(created.Succeeded);
        Assert.Equal("HR001", created.CostCentre!.Code);

        // The same code in the other case is the same code, and the list has to say so
        // rather than offer the picker two rows that read alike.
        CostCentreResult again = await centres.CreateAsync(Request(code: "Hr001", name: "HR"));

        Assert.Equal(CostCentreOutcome.DuplicateCode, again.Outcome);
    }

    [SkippableFact]
    public async Task ACentreCanBeTheDefaultForADepartment()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (ICostCentreService centres, _, Guid departmentId, ServiceProvider provider) =
            await ArrangeAsync();
        await using ServiceProvider owned = provider;

        CostCentreResult result = await centres.CreateAsync(
            Request(code: "ENG500", name: "Engineering", departmentId: departmentId));

        Assert.True(result.Succeeded);
        Assert.Equal(departmentId, result.CostCentre!.DepartmentId);

        // Resolved here so the screen prints one column without joining departments.
        Assert.Equal("Engineering", result.CostCentre.DepartmentName);
    }

    [SkippableFact]
    public async Task ADepartmentThatDoesNotExistIsRefusedRatherThanStored()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (ICostCentreService centres, _, _, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        CostCentreResult result = await centres.CreateAsync(
            Request(departmentId: Guid.NewGuid()));

        Assert.Equal(CostCentreOutcome.DepartmentNotFound, result.Outcome);
    }

    [SkippableFact]
    public async Task RenamingACentreKeepsItsCode()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (ICostCentreService centres, _, _, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        CostCentreResult created = await centres.CreateAsync(Request());

        CostCentreResult updated = await centres.UpdateAsync(
            created.CostCentre!.Id,
            Request(name: "People & Culture"));

        Assert.True(updated.Succeeded);
        Assert.Equal("People & Culture", updated.CostCentre!.Name);
        Assert.Equal("HR001", updated.CostCentre.Code);
    }

    [SkippableFact]
    public async Task ACentreCanBeRetiredWithoutBeingDeleted()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (ICostCentreService centres, _, _, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        CostCentreResult created = await centres.CreateAsync(Request());

        CostCentreResult retired = await centres.UpdateAsync(
            created.CostCentre!.Id,
            Request(isActive: false));

        Assert.True(retired.Succeeded);
        Assert.False(retired.CostCentre!.IsActive);

        // Still listed. The maintenance screen has to show what it is being asked to
        // turn back on, and a record booked against it still resolves to a name.
        IReadOnlyList<CostCentreDto> all = await centres.ListAsync();

        Assert.Contains(all, centre => centre.Code == "HR001" && !centre.IsActive);
    }

    [SkippableFact]
    public async Task TwoCentresCannotShareACode()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (ICostCentreService centres, _, _, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        await centres.CreateAsync(Request());
        await centres.CreateAsync(Request(code: "FIN001", name: "Finance"));

        CostCentreResult clash = await centres.UpdateAsync(
            (await centres.ListAsync()).First(centre => centre.Code == "FIN001").Id,
            Request(code: "HR001", name: "Finance"));

        Assert.Equal(CostCentreOutcome.DuplicateCode, clash.Outcome);
    }

    [SkippableFact]
    public async Task ACentreKeepingItsOwnCodeIsNotAClashWithItself()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (ICostCentreService centres, _, _, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        CostCentreResult created = await centres.CreateAsync(Request());

        CostCentreResult updated = await centres.UpdateAsync(
            created.CostCentre!.Id,
            Request(businessUnit: "Shared Services"));

        Assert.True(updated.Succeeded);
        Assert.Equal("Shared Services", updated.CostCentre!.BusinessUnit);
    }

    [SkippableFact]
    public async Task AnUnusedCentreCanBeDeleted()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (ICostCentreService centres, _, _, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        CostCentreResult created = await centres.CreateAsync(Request());

        Assert.Equal(
            CostCentreOutcome.Succeeded,
            await centres.DeleteAsync(created.CostCentre!.Id));

        Assert.Empty(await centres.ListAsync());
    }

    [SkippableFact]
    public async Task ACentreWithSpendBookedAgainstItIsNotDeleted()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (ICostCentreService centres, Guid tenantId, _, ServiceProvider provider) =
            await ArrangeAsync();
        await using ServiceProvider owned = provider;

        CostCentreResult created = await centres.CreateAsync(Request());

        await BookAProjectAsync(tenantId, "HR001");

        // Deleting would leave that project pointing at a code resolving to nothing, and
        // the project carries no copy of the name.
        Assert.Equal(
            CostCentreOutcome.InUse,
            await centres.DeleteAsync(created.CostCentre!.Id));

        CostCentreDto? still = await centres.GetAsync(created.CostCentre.Id);

        Assert.NotNull(still);
        Assert.Equal(1, still.UsageCount);
    }

    [SkippableFact]
    public async Task TheListComesBackByCode()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (ICostCentreService centres, _, _, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        await centres.CreateAsync(Request(code: "OPS300", name: "Operations"));
        await centres.CreateAsync(Request(code: "FIN001", name: "Finance"));
        await centres.CreateAsync(Request());

        IReadOnlyList<CostCentreDto> all = await centres.ListAsync();

        Assert.Equal(["FIN001", "HR001", "OPS300"], all.Select(centre => centre.Code));
    }

    [SkippableFact]
    public async Task OneCompanysCentresAreNotAnothers()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (ICostCentreService centres, _, _, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        await centres.CreateAsync(Request());

        Guid other = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext())
        {
            seed.Tenants.Add(new Tenant
            {
                Id = other,
                Name = "Other",
                Slug = $"other-{other:N}",
                CountryCode = CountryCode.UnitedKingdom,
            });

            await seed.SaveChangesAsync();
        }

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = other;

        ICostCentreService theirs = provider.CreateScope().ServiceProvider
            .GetRequiredService<ICostCentreService>();

        Assert.Empty(await theirs.ListAsync());

        // The same code is free for them, which is the point of the index being per
        // tenant rather than global.
        Assert.True((await theirs.CreateAsync(Request())).Succeeded);
    }

    [SkippableFact]
    public async Task ACentreThatDoesNotExistIsNotFoundRatherThanThrown()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (ICostCentreService centres, _, _, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Assert.Null(await centres.GetAsync(Guid.NewGuid()));
        Assert.Equal(CostCentreOutcome.NotFound, await centres.DeleteAsync(Guid.NewGuid()));
        Assert.Equal(
            CostCentreOutcome.NotFound,
            (await centres.UpdateAsync(Guid.NewGuid(), Request())).Outcome);
    }

    [SkippableFact]
    public async Task EveryStarterCentreTheWebAppHardcodesIsOnTheSeededList()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await fixture.ResetAsync();

        ServiceProvider provider = fixture.BuildProvider();
        await using ServiceProvider owned = provider;

        RegisterTenantResult registered = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Ada",
            LastName = "Lovelace",
            Email = "owner@seeded.com",
            CompanyName = "Seeded Limited",
            Password = "correct-horse",
            CountryCode = "GB",
        });

        Assert.True(registered.Succeeded, string.Join("; ", registered.Errors));

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId =
            registered.TenantId;

        IReadOnlyList<CostCentreDto> seeded = await provider.CreateScope().ServiceProvider
            .GetRequiredService<ICostCentreService>()
            .ListAsync();

        // The five the browser has been falling back to. Seeded so the dropdown offers
        // rows that exist rather than ids that live only in the front end.
        Assert.Equal(
            CostCentres.Seeds.Select(seed => seed.Code).Order(),
            seeded.Select(centre => centre.Code).Order());

        Assert.All(seeded, centre => Assert.True(centre.IsActive));
        Assert.All(seeded, centre => Assert.NotNull(centre.BusinessUnit));
    }

    private async Task BookAProjectAsync(Guid tenantId, string code)
    {
        await using MoteeDbContext context = fixture.CreateContext(tenantId);

        context.Projects.Add(new Project
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            Name = "Rebuild",
            Code = $"P-{Guid.NewGuid():N}"[..8],
            Status = ProjectStatus.Active,
            CostCentreCode = code,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

        await context.SaveChangesAsync();
    }
}
