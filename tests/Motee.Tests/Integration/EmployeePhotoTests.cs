using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Common;
using Motee.Application.Employees;
using Motee.Application.Organisation;
using Motee.Domain.Authorization;
using Motee.Domain.Common;
using Motee.Domain.Employees;
using Motee.Domain.Files;
using Motee.Domain.Organisation;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// HR setting an employee's profile photo.
//
// This is the half of C14 that nothing could do. Employee.AvatarFileId was written in
// exactly one place — EmployeeInvitationService, when a joiner finishes their own profile
// — and EmployeeRequest carries no avatar field, so there was no way for HR to change a
// photo afterwards. The frontend already uploaded the file and then refetched the
// directory expecting avatarUrl to move, which meant changing somebody's photo stored the
// bytes, cost the upload, and showed the old picture.
//
// The read half already worked: EmployeeService mints a signed link from the file id on
// every read, so once the id is written the directory, the lists and the navbar all
// follow. Nothing here had to touch that.
//
// The employee's own path is deliberately not here. Per the product decision it goes
// through a change request and applies on approval, which lives beside the other change
// requests in ChangeRequestServiceTests.
//
// Written before the service.
[Collection(PostgresCollection.Name)]
public class EmployeePhotoTests(PostgresFixture fixture)
{
    private readonly MovableClock _clock = new(
        new DateTimeOffset(2026, 11, 27, 9, 0, 0, TimeSpan.Zero));

    private Guid _tenantId;
    private Guid _hrUserId;
    private Guid _departmentId;
    private Guid _adaId;

    [SkippableFact]
    public async Task AnEmployeeHasNoPhotoUntilOneIsSet()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        EmployeeDto? ada = await Employees(provider).GetAsync(_adaId);

        Assert.NotNull(ada);
        Assert.Null(ada.AvatarFileId);
        Assert.Null(ada.AvatarUrl);
    }

    [SkippableFact]
    public async Task HrCanSetAnEmployeesPhoto()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid fileId = await PhotoAsync(_adaId);

        EmployeeResult set = await Employees(provider).SetAvatarAsync(_adaId, fileId);

        Assert.True(set.Succeeded, set.Outcome.ToString());
        Assert.Equal(fileId, set.Employee!.AvatarFileId);

        // The link follows on its own, because the read mints one from the id.
        Assert.Contains(fileId.ToString(), set.Employee.AvatarUrl);

        EmployeeDto? reread = await Employees(provider).GetAsync(_adaId);

        Assert.Equal(fileId, reread!.AvatarFileId);
        Assert.Contains(fileId.ToString(), reread.AvatarUrl);
    }

    // The bug the frontend reported, stated as a test: upload, assign, and the directory
    // shows it. Previously the first step happened and the other two did not.
    [SkippableFact]
    public async Task ThePhotoShowsUpOnTheDirectoryListing()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid fileId = await PhotoAsync(_adaId);

        await Employees(provider).SetAvatarAsync(_adaId, fileId);

        PagedResult<EmployeeListItemDto> page = await Employees(provider)
            .ListAsync(new EmployeeQuery { Scope = DataScope.Everything });

        EmployeeListItemDto ada = Assert.Single(page.Items, item => item.Id == _adaId);

        Assert.Equal(fileId, ada.AvatarFileId);
        Assert.Contains(fileId.ToString(), ada.AvatarUrl);
    }

    // A photo is rendered in an <img> by every screen that reads it, so the one thing the
    // id must be is an image somebody uploaded as one. A PDF assigned here would be a
    // broken picture on the directory and a signed link to a document beside it.
    [SkippableFact]
    public async Task AFileThatIsNotAPhotoIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid contract = await FileAsync(
            FilePurpose.EmployeeDocument, "contract.pdf", "application/pdf", _adaId);

        EmployeeResult set = await Employees(provider).SetAvatarAsync(_adaId, contract);

        Assert.False(set.Succeeded);
        Assert.Equal(EmployeeOutcome.NotAPhoto, set.Outcome);
        Assert.Null((await Employees(provider).GetAsync(_adaId))!.AvatarFileId);
    }

    [SkippableFact]
    public async Task AFileIdNobodyUploadedIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        EmployeeResult set = await Employees(provider).SetAvatarAsync(_adaId, Guid.NewGuid());

        Assert.False(set.Succeeded);
        Assert.Equal(EmployeeOutcome.PhotoFileNotFound, set.Outcome);
    }

    // Indistinguishable from a file that does not exist, deliberately: saying "that one
    // belongs to another company" confirms the id is real.
    [SkippableFact]
    public async Task AnotherCompanysPhotoCannotBeBorrowed()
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

        Guid theirs = await FileAsync(
            FilePurpose.EmployeeAvatar, "photo.png", "image/png", null, other.TenantId);

        EmployeeResult set = await Employees(provider).SetAvatarAsync(_adaId, theirs);

        Assert.False(set.Succeeded);
        Assert.Equal(EmployeeOutcome.PhotoFileNotFound, set.Outcome);
    }

    [SkippableFact]
    public async Task SettingAPhotoOnSomebodyWhoIsNotThereIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        EmployeeResult set = await Employees(provider)
            .SetAvatarAsync(Guid.NewGuid(), await PhotoAsync(_adaId));

        Assert.False(set.Succeeded);
        Assert.Equal(EmployeeOutcome.NotFound, set.Outcome);
    }

    [SkippableFact]
    public async Task ReplacingThePhotoPointsAtTheNewFile()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid first = await PhotoAsync(_adaId);
        Guid second = await PhotoAsync(_adaId);

        await Employees(provider).SetAvatarAsync(_adaId, first);

        EmployeeResult replaced = await Employees(provider).SetAvatarAsync(_adaId, second);

        Assert.True(replaced.Succeeded, replaced.Outcome.ToString());
        Assert.Equal(second, replaced.Employee!.AvatarFileId);
    }

    [SkippableFact]
    public async Task HrCanTakeAPhotoDown()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await Employees(provider).SetAvatarAsync(_adaId, await PhotoAsync(_adaId));

        EmployeeResult removed = await Employees(provider).RemoveAvatarAsync(_adaId);

        Assert.True(removed.Succeeded, removed.Outcome.ToString());
        Assert.Null(removed.Employee!.AvatarFileId);
        Assert.Null(removed.Employee.AvatarUrl);
        Assert.Null((await Employees(provider).GetAsync(_adaId))!.AvatarFileId);
    }

    // Idempotent, for the same reason the logo's remove is: the state it asks for is the
    // state it finds, and a second click is not worth a red banner.
    [SkippableFact]
    public async Task RemovingAPhotoThatIsNotThereIsNotAnError()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        EmployeeResult removed = await Employees(provider).RemoveAvatarAsync(_adaId);

        Assert.True(removed.Succeeded, removed.Outcome.ToString());
        Assert.Null(removed.Employee!.AvatarFileId);
    }

    // ── helpers ────────────────────────────────────────────────────────────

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
            CountryCode = "NG",
        });

        Assert.True(registration.Succeeded, string.Join("; ", registration.Errors));

        _tenantId = registration.TenantId;
        _hrUserId = registration.UserId;

        ServiceProvider provider = fixture.BuildProvider(
            services => services.AddSingleton<TimeProvider>(_clock));

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            _hrUserId.ToString();

        _departmentId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" }))
            .Department!.Id;

        _adaId = (await Resolve<IEmployeeService>(provider).CreateAsync(new EmployeeRequest
        {
            FirstName = "Ada",
            LastName = "Adeyemi",
            Email = "ada@acme.com",
            Phone = "08012345678",
            JobTitle = "Engineer",
            DepartmentId = _departmentId,
            EmploymentType = EmploymentType.FullTime,
            Status = EmployeeStatus.Active,
            StartDate = new DateOnly(2021, 1, 10),
        })).Employee!.Id;

        return provider;
    }

    // ── the trail ───────────────────────────────────────────────────────────
    //
    // The entry is written by the save-changes interceptor, which sees the column move
    // on its own. What it used to call it was "Update Employee" with a column name
    // beside it, which is accurate and unreadable; the frontend asked for the act to be
    // named, and this is the name.

    [SkippableFact]
    public async Task SettingAPhotoIsRecordedAsSettingAPhoto()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await Employees(provider).SetAvatarAsync(_adaId, await PhotoAsync(_adaId));

        Assert.Contains("Profile photo changed", await TrailAsync());
    }

    [SkippableFact]
    public async Task RemovingAPhotoIsRecordedAsRemovingOne()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await Employees(provider).SetAvatarAsync(_adaId, await PhotoAsync(_adaId));
        await Employees(provider).RemoveAvatarAsync(_adaId);

        Assert.Contains("Profile photo removed", await TrailAsync());
    }

    // A form save that moves the photo along with something else is an update to the
    // record. Naming it after the photo would describe the smaller half of what happened.
    [SkippableFact]
    public async Task AFormSaveThatAlsoMovesThePhotoIsStillAnUpdate()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid fileId = await PhotoAsync(_adaId);

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            Employee ada = seed.Employees.Single(employee => employee.Id == _adaId);

            ada.AvatarFileId = fileId;
            ada.JobTitle = "Principal Engineer";

            await seed.SaveChangesAsync();
        }

        Assert.DoesNotContain("Profile photo changed", await TrailAsync());
    }

    private async Task<IReadOnlyList<string>> TrailAsync()
    {
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        return await read.AuditEntries
            .AsNoTracking()
            .Where(entry => entry.EntityId == _adaId)
            .Select(entry => entry.Description)
            .ToListAsync();
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static IEmployeeService Employees(ServiceProvider provider) =>
        Resolve<IEmployeeService>(provider);

    private Task<Guid> PhotoAsync(Guid employeeId) =>
        FileAsync(FilePurpose.EmployeeAvatar, "photo.png", "image/png", employeeId);

    // Seeded rather than uploaded: FileUploadTests covers the policy that produced it, and
    // what is under test here is what happens to the id afterwards.
    private async Task<Guid> FileAsync(
        FilePurpose purpose,
        string name,
        string contentType,
        Guid? ownerId,
        Guid? tenantId = null)
    {
        Guid owner = tenantId ?? _tenantId;

        await using MoteeDbContext seed = fixture.CreateContext(owner);

        Guid fileId = Guid.NewGuid();

        seed.StoredFiles.Add(new StoredFile
        {
            Id = fileId,
            TenantId = owner,
            Purpose = purpose,
            OwnerId = ownerId,
            FileName = name,
            ContentType = contentType,
            SizeBytes = 4096,
            StorageKey = $"people/{owner}/{fileId}.png",
            UploadedAt = _clock.GetUtcNow(),
        });

        await seed.SaveChangesAsync();

        return fileId;
    }
}
