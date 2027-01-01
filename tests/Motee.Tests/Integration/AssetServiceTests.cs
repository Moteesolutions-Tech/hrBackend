using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Assets;
using Motee.Application.Common;
using Motee.Application.Employees;
using Motee.Application.Organisation;
using Motee.Domain.Assets;
using Motee.Domain.Authorization;
using Motee.Domain.Common;
using Motee.Domain.Employees;
using Motee.Domain.Files;
using Motee.Domain.Organisation;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Persistence;

namespace Motee.Tests.Integration;

[Collection(PostgresCollection.Name)]
public class AssetServiceTests(PostgresFixture fixture)
{
    private async Task<(Guid TenantId, Guid DepartmentId, ServiceProvider Provider)> ArrangeAsync()
    {
        await fixture.ResetAsync();

        Guid tenantId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext())
        {
            seed.Tenants.Add(new Tenant
            {
                Id = tenantId,
                Name = "Acme",
                Slug = $"acme-{tenantId:N}",
                CountryCode = CountryCode.Nigeria,
            });

            await seed.SaveChangesAsync();
        }

        ServiceProvider provider = fixture.BuildProvider();
        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = tenantId;

        Guid departmentId = (await provider.CreateScope().ServiceProvider
            .GetRequiredService<IDepartmentService>()
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" }))
            .Department!.Id;

        return (tenantId, departmentId, provider);
    }

    private static IAssetService Service(ServiceProvider provider) =>
        provider.CreateScope().ServiceProvider.GetRequiredService<IAssetService>();

    private static IEmployeeService Employees(ServiceProvider provider) =>
        provider.CreateScope().ServiceProvider.GetRequiredService<IEmployeeService>();

    private static AssetRequest Request(
        string tag = "AST-0142",
        string name = "MacBook Pro 14",
        string serial = "C02X1234") =>
        new() { Tag = tag, Name = name, Category = "Laptop", SerialNumber = serial };

    private async Task<Guid> PhotoAsync(Guid tenantId)
    {
        Guid id = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext(tenantId);

        seed.StoredFiles.Add(new StoredFile
        {
            Id = id,
            TenantId = tenantId,
            Purpose = FilePurpose.CompanyDocument,
            FileName = "laptop.jpg",
            ContentType = "image/jpeg",
            SizeBytes = 4096,
            StorageKey = $"assets/{id}",
            UploadedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();

        return id;
    }

    // The form has had an image picker all along; there was nowhere to put the file, so
    // every photo taken at handover was dropped on save.
    [SkippableFact]
    public async Task KeepsThePictureOfTheThing()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (Guid tenantId, _, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid photo = await PhotoAsync(tenantId);

        AssetResult created = await Service(owned).CreateAsync(
            Request() with { PhotoFileId = photo });

        Assert.True(created.Succeeded, created.Outcome.ToString());
        Assert.Equal(photo, created.Asset!.PhotoFileId);

        // Signed on read, never stored, so the screen can put it straight in an <img>.
        Assert.NotNull(created.Asset.PhotoUrl);

        AssetDto read = (await Service(owned).GetAsync(created.Asset.Id))!;

        Assert.Equal(photo, read.PhotoFileId);
        Assert.NotNull(read.PhotoUrl);
    }

    // A picture is a nicety beside the serial number: an id naming nothing loses the
    // photo, not the asset.
    [SkippableFact]
    public async Task AndIgnoresAFileIdThatNamesNothing()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, _, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        AssetResult created = await Service(owned).CreateAsync(
            Request() with { PhotoFileId = Guid.NewGuid() });

        Assert.True(created.Succeeded, created.Outcome.ToString());
        Assert.Null(created.Asset!.PhotoFileId);
        Assert.Null(created.Asset.PhotoUrl);
    }

    private static AssetQuery AllScope() => new() { Scope = DataScope.Everything };

    private static async Task<Guid> HireAsync(
        ServiceProvider provider,
        Guid departmentId,
        string email = "ada@acme.com") =>
        (await Employees(provider).CreateAsync(new EmployeeRequest
        {
            FirstName = "Ada",
            LastName = "Okafor",
            Email = email,
            Phone = "08012345678",
            JobTitle = "Engineer",
            DepartmentId = departmentId,
            EmploymentType = EmploymentType.FullTime,
        })).Employee!.Id;

    [SkippableFact]
    public async Task CreatesAnAssetAsAvailable()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, _, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        AssetResult result = await Service(owned).CreateAsync(Request());

        Assert.True(result.Succeeded, result.Outcome.ToString());
        Assert.Equal(AssetStatus.Available, result.Asset!.Status);
        Assert.Null(result.Asset.AssignedToEmployeeId);
    }

    // The tag is what someone reads off the sticker, so two assets cannot share one.
    [SkippableFact]
    public async Task RefusesADuplicateTag()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, _, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        await Service(owned).CreateAsync(Request());

        Assert.Equal(
            AssetOutcome.DuplicateTag,
            (await Service(owned).CreateAsync(Request(tag: "ast-0142"))).Outcome);
    }

    [SkippableFact]
    public async Task AssigningRecordsTheHolderAndTheDate()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid assetId = (await Service(owned).CreateAsync(Request())).Asset!.Id;
        Guid employeeId = await HireAsync(owned, departmentId);

        AssetResult result = await Service(owned).AssignAsync(assetId, new AssignAssetRequest
        {
            EmployeeId = employeeId,
            AssignedDate = new DateOnly(2026, 5, 1),
        });

        Assert.Equal(AssetStatus.Assigned, result.Asset!.Status);
        Assert.Equal(employeeId, result.Asset.AssignedToEmployeeId);
        Assert.Equal("Ada Okafor", result.Asset.AssignedToName);
        Assert.Equal(new DateOnly(2026, 5, 1), result.Asset.AssignedDate);
    }

    // Two people cannot both be holding the same machine.
    [SkippableFact]
    public async Task RefusesToAssignSomethingSomeoneElseHolds()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid assetId = (await Service(owned).CreateAsync(Request())).Asset!.Id;
        Guid first = await HireAsync(owned, departmentId);
        Guid second = await HireAsync(owned, departmentId, "bola@acme.com");

        await Service(owned).AssignAsync(assetId, new AssignAssetRequest { EmployeeId = first });

        Assert.Equal(
            AssetOutcome.AlreadyAssigned,
            (await Service(owned).AssignAsync(assetId, new AssignAssetRequest { EmployeeId = second }))
                .Outcome);
    }

    [SkippableFact]
    public async Task ReturningPutsItBackOnTheShelf()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid assetId = (await Service(owned).CreateAsync(Request())).Asset!.Id;
        Guid employeeId = await HireAsync(owned, departmentId);

        await Service(owned).AssignAsync(assetId, new AssignAssetRequest { EmployeeId = employeeId });

        AssetResult returned = await Service(owned).ReturnAsync(assetId);

        Assert.Equal(AssetStatus.Available, returned.Asset!.Status);
        Assert.Null(returned.Asset.AssignedToEmployeeId);
        Assert.Null(returned.Asset.AssignedDate);
    }

    [SkippableFact]
    public async Task AssigningToSomeoneWhoDoesNotExistIsRejected()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, _, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid assetId = (await Service(owned).CreateAsync(Request())).Asset!.Id;

        Assert.Equal(
            AssetOutcome.UnknownEmployee,
            (await Service(owned).AssignAsync(
                assetId, new AssignAssetRequest { EmployeeId = Guid.NewGuid() })).Outcome);
    }

    // Scrapped is scrapped. Bringing one back is a new record.
    [SkippableFact]
    public async Task ARetiredAssetCannotBeAssignedOrRevived()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid assetId = (await Service(owned).CreateAsync(Request())).Asset!.Id;
        Guid employeeId = await HireAsync(owned, departmentId);

        await Service(owned).ChangeStatusAsync(assetId, AssetStatus.Retired);

        Assert.Equal(
            AssetOutcome.InvalidStatusChange,
            (await Service(owned).AssignAsync(
                assetId, new AssignAssetRequest { EmployeeId = employeeId })).Outcome);

        Assert.Equal(
            AssetOutcome.InvalidStatusChange,
            (await Service(owned).ChangeStatusAsync(assetId, AssetStatus.Available)).Outcome);
    }

    // A laptop that goes missing while someone holds it is nobody's any more.
    [SkippableFact]
    public async Task MarkingSomethingLostClearsTheHolder()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid assetId = (await Service(owned).CreateAsync(Request())).Asset!.Id;
        Guid employeeId = await HireAsync(owned, departmentId);

        await Service(owned).AssignAsync(assetId, new AssignAssetRequest { EmployeeId = employeeId });

        AssetResult lost = await Service(owned).ChangeStatusAsync(assetId, AssetStatus.Lost);

        Assert.Equal(AssetStatus.Lost, lost.Asset!.Status);
        Assert.Null(lost.Asset.AssignedToEmployeeId);
    }

    // Away being fixed, then back on the shelf. The holder goes with it: a laptop at
    // the repair shop is not on somebody's desk, which is what Assigned claims.
    [SkippableFact]
    public async Task AnAssetGoesInForRepairAndComesBack()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid assetId = (await Service(owned).CreateAsync(Request())).Asset!.Id;
        Guid employeeId = await HireAsync(owned, departmentId);

        await Service(owned).AssignAsync(assetId, new AssignAssetRequest { EmployeeId = employeeId });

        AssetResult away = await Service(owned)
            .ChangeStatusAsync(assetId, AssetStatus.UnderMaintenance);

        Assert.Equal(AssetStatus.UnderMaintenance, away.Asset!.Status);
        Assert.Null(away.Asset.AssignedToEmployeeId);

        AssetResult back = await Service(owned)
            .ChangeStatusAsync(assetId, AssetStatus.Available);

        Assert.Equal(AssetStatus.Available, back.Asset!.Status);
    }

    // Beyond economical repair, straight from the bench. And it cannot be handed to
    // somebody while it is still away — it comes back to Available first, so "who has
    // it" is never answered by a row that is sitting in a workshop.
    [SkippableFact]
    public async Task SomethingUnderRepairIsRetiredButNotHandedOut()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid employeeId = await HireAsync(owned, departmentId);
        Guid handedOut = (await Service(owned).CreateAsync(Request())).Asset!.Id;
        Guid scrapped = (await Service(owned)
            .CreateAsync(Request(tag: "AST-0200", serial: "F17Y9999"))).Asset!.Id;

        await Service(owned).ChangeStatusAsync(handedOut, AssetStatus.UnderMaintenance);
        await Service(owned).ChangeStatusAsync(scrapped, AssetStatus.UnderMaintenance);

        Assert.Equal(
            AssetOutcome.InvalidStatusChange,
            (await Service(owned).AssignAsync(
                handedOut, new AssignAssetRequest { EmployeeId = employeeId })).Outcome);

        Assert.Equal(
            AssetStatus.Retired,
            (await Service(owned).ChangeStatusAsync(scrapped, AssetStatus.Retired)).Asset!.Status);
    }

    [SkippableFact]
    public async Task SearchesTagNameAndSerial()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, _, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        await Service(owned).CreateAsync(Request());
        await Service(owned).CreateAsync(
            Request(tag: "AST-0200", name: "iPhone 15", serial: "F17Y9999"));

        Assert.Single((await Service(owned).ListAsync(AllScope() with { Search = "0142" })).Items);
        Assert.Single((await Service(owned).ListAsync(AllScope() with { Search = "iphone" })).Items);
        Assert.Single((await Service(owned).ListAsync(AllScope() with { Search = "f17y" })).Items);
    }

    // Self-service grants View on assets, and it must mean "mine", not "everyone's".
    [SkippableFact]
    public async Task SelfScopeSeesOnlyWhatTheViewerHolds()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid mine = (await Service(owned).CreateAsync(Request())).Asset!.Id;
        await Service(owned).CreateAsync(Request(tag: "AST-0200", name: "iPhone 15"));

        Guid viewer = await HireAsync(owned, departmentId);
        await Service(owned).AssignAsync(mine, new AssignAssetRequest { EmployeeId = viewer });

        PagedResult<AssetDto> visible = await Service(owned).ListAsync(new AssetQuery
        {
            Scope = new DataScope { Kind = DataScopeKind.Self },
            ViewerEmployeeId = viewer,
        });

        Assert.Equal("AST-0142", visible.Items.Single().Tag);
    }

    [SkippableFact]
    public async Task NoScopeSeesNothing()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, _, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        await Service(owned).CreateAsync(Request());

        Assert.Empty((await Service(owned)
            .ListAsync(new AssetQuery { Scope = DataScope.Nothing })).Items);
    }

    [SkippableFact]
    public async Task AnAssetIsInvisibleToAnotherTenant()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, _, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid assetId = (await Service(owned).CreateAsync(Request())).Asset!.Id;

        owned.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = Guid.NewGuid();

        Assert.Null(await Service(owned).GetAsync(assetId));
        Assert.Empty((await Service(owned).ListAsync(AllScope())).Items);
    }

    // Two companies may both label something "AST-0001".
    [SkippableFact]
    public async Task TheSameTagIsFreeInAnotherTenant()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, _, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        await Service(owned).CreateAsync(Request());

        Guid other = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext())
        {
            seed.Tenants.Add(new Tenant
            {
                Id = other,
                Name = "Globex",
                Slug = $"globex-{other:N}",
                CountryCode = CountryCode.UnitedKingdom,
            });

            await seed.SaveChangesAsync();
        }

        owned.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = other;

        Assert.True((await Service(owned).CreateAsync(Request())).Succeeded);
    }

    // ---- the wizard's Assets step ----

    [SkippableFact]
    public async Task TheWizardCreatesAndAssignsKitWithTheEmployee()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        EmployeeResult hired = await Employees(owned).CreateAsync(new EmployeeRequest
        {
            FirstName = "Ada",
            LastName = "Okafor",
            Email = "ada@acme.com",
            Phone = "08012345678",
            JobTitle = "Engineer",
            DepartmentId = departmentId,
            EmploymentType = EmploymentType.FullTime,
            Assets = [Request(), Request(tag: "AST-0200", name: "iPhone 15")],
        });

        Assert.True(hired.Succeeded, hired.Outcome.ToString());

        PagedResult<AssetDto> theirs = await Service(owned)
            .ListAsync(AllScope() with { AssignedToEmployeeId = hired.Employee!.Id });

        Assert.Equal(2, theirs.TotalItems);
        Assert.All(theirs.Items, asset => Assert.Equal(AssetStatus.Assigned, asset.Status));
    }

    // The whole form commits together, so a clashing tag must not leave a
    // half-onboarded person behind.
    [SkippableFact]
    public async Task AClashingTagInTheWizardRollsBackTheWholeHire()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (Guid tenantId, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        await Service(owned).CreateAsync(Request());

        EmployeeResult hired = await Employees(owned).CreateAsync(new EmployeeRequest
        {
            FirstName = "Bola",
            LastName = "Okafor",
            Email = "bola@acme.com",
            Phone = "08012345678",
            JobTitle = "Engineer",
            DepartmentId = departmentId,
            EmploymentType = EmploymentType.FullTime,
            Assets = [Request()],
        });

        Assert.Equal(EmployeeOutcome.DuplicateAssetTag, hired.Outcome);

        await using MoteeDbContext context = fixture.CreateContext(tenantId);

        Assert.False(await context.Employees.AnyAsync(employee => employee.Email == "bola@acme.com"));
    }

    // Both rows pass the database check, which only sees what is committed.
    [SkippableFact]
    public async Task TwoRowsInOneSubmissionCannotShareATag()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        EmployeeResult hired = await Employees(owned).CreateAsync(new EmployeeRequest
        {
            FirstName = "Ada",
            LastName = "Okafor",
            Email = "ada@acme.com",
            Phone = "08012345678",
            JobTitle = "Engineer",
            DepartmentId = departmentId,
            EmploymentType = EmploymentType.FullTime,
            Assets = [Request(), Request(name: "Another laptop")],
        });

        Assert.Equal(EmployeeOutcome.DuplicateAssetTag, hired.Outcome);
    }

    // Deleting a person must not delete company property, and must not quietly leave
    // a laptop marked Assigned with nobody holding it. The app soft-deletes employees,
    // so this only bites on a hard delete — where being stopped is the point.
    [SkippableFact]
    public async Task SomeoneWhoHasHeldKitCannotBeErased()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (Guid tenantId, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        Guid assetId = (await Service(owned).CreateAsync(Request())).Asset!.Id;
        Guid employeeId = await HireAsync(owned, departmentId);

        await Service(owned).AssignAsync(assetId, new AssignAssetRequest { EmployeeId = employeeId });

        await using (MoteeDbContext context = fixture.CreateContext(tenantId))
        {
            context.Employees.Remove(
                await context.Employees.SingleAsync(employee => employee.Id == employeeId));

            await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        }

        // Returning the kit is no longer enough to allow erasure, and that is deliberate.
        //
        // Since asset_assignments arrived, the closed spell still names them: it is the
        // record of who held company property and when, which an audit asks about long
        // after the laptop came back. Erasing the person would erase that answer.
        //
        // The app soft-deletes employees, so this only bites on a hard delete. Genuine
        // erasure — a GDPR request — needs anonymisation that keeps the row and scrubs the
        // name, which payroll and the audit trail will need on exactly the same grounds.
        await Service(owned).ReturnAsync(assetId);

        await using (MoteeDbContext context = fixture.CreateContext(tenantId))
        {
            context.Employees.Remove(
                await context.Employees.SingleAsync(employee => employee.Id == employeeId));

            await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        }

        // The asset itself is unaffected either way: back on the shelf, nobody holding it.
        AssetDto? survivor = await Service(owned).GetAsync(assetId);

        Assert.NotNull(survivor);
        Assert.Equal(AssetStatus.Available, survivor.Status);
        Assert.Null(survivor.AssignedToEmployeeId);
    }

    // ── what I have been issued ─────────────────────────────────────────────
    //
    // Every other read here is behind the assets module permission, which most
    // employees do not hold. The self-service My Assets page was filtering the
    // whole HR register client-side — so it worked for whoever could already
    // read everybody's assets, and showed nothing to everybody else.

    [SkippableFact]
    public async Task MineListsOnlyWhatIsIssuedToMe()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        (Guid tenantId, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, departmentId);
        Guid benId = await HireAsync(provider, departmentId, "ben@acme.com");

        Guid mine = (await Service(provider).CreateAsync(Request())).Asset!.Id;
        Guid theirs = (await Service(provider)
            .CreateAsync(Request("AST-0143", "Dell XPS", "D01Y9999"))).Asset!.Id;

        Assert.True((await Service(provider)
            .AssignAsync(mine, new AssignAssetRequest { EmployeeId = adaId })).Succeeded);

        Assert.True((await Service(provider)
            .AssignAsync(theirs, new AssignAssetRequest { EmployeeId = benId })).Succeeded);

        await ActAsync(tenantId, provider, adaId);

        MyAssetDto only = Assert.Single(await Service(provider).MineAsync());

        Assert.Equal(mine, only.Id);
        Assert.Equal("MacBook Pro 14", only.Name);
        Assert.Equal("AST-0142", only.Tag);
        Assert.Equal("C02X1234", only.SerialNumber);
        Assert.Equal(AssetStatus.Assigned, only.Status);
    }

    [SkippableFact]
    public async Task AReturnedAssetLeavesMyList()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        (Guid tenantId, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, departmentId);
        Guid assetId = (await Service(provider).CreateAsync(Request())).Asset!.Id;

        Assert.True((await Service(provider)
            .AssignAsync(assetId, new AssignAssetRequest { EmployeeId = adaId })).Succeeded);

        await ActAsync(tenantId, provider, adaId);
        Assert.Single(await Service(provider).MineAsync());

        Assert.True((await Service(provider).ReturnAsync(assetId)).Succeeded);

        Assert.Empty(await Service(provider).MineAsync());
    }

    // The account owner has no employee record and never will — they run the
    // company's account rather than working there. Empty is the right answer
    // rather than everybody's assets.
    [SkippableFact]
    public async Task MineIsEmptyForAnAccountWithNoEmployeeRecord()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        (Guid tenantId, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, departmentId);
        Guid assetId = (await Service(provider).CreateAsync(Request())).Asset!.Id;

        Assert.True((await Service(provider)
            .AssignAsync(assetId, new AssignAssetRequest { EmployeeId = adaId })).Succeeded);

        await ActAsync(tenantId, provider, employeeId: null);

        Assert.Empty(await Service(provider).MineAsync());
    }

    // Signs the provider in as the account behind an employee, creating one if
    // this is the first time it has been asked for.
    private async Task ActAsync(Guid tenantId, ServiceProvider provider, Guid? employeeId)
    {
        Guid userId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext(tenantId))
        {
            seed.Users.Add(new Infrastructure.Identity.ApplicationUser
            {
                Id = userId,
                FirstName = "Signed",
                LastName = "In",
                Email = $"user-{userId:N}@acme.com",
                NormalizedEmail = $"USER-{userId:N}@ACME.COM",
                EmailConfirmed = true,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            // Ties this account to the company: ICurrentEmployee reads the membership.
            seed.TenantMemberships.Add(new Motee.Domain.Tenants.TenantMembership
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                TenantId = tenantId,
                EmployeeId = employeeId,
                Status = Motee.Domain.Tenants.MembershipStatus.Active,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            await seed.SaveChangesAsync();
        }

        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            userId.ToString();
    }
}
