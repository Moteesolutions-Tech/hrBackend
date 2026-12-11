using System.Net;
using Motee.Domain.Authorization;
using Motee.Domain.Common;
using Motee.Domain.Employees;
using Motee.Domain.Files;
using Motee.Domain.Onboarding;
using Motee.Domain.Organisation;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Identity;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Integration;

namespace Motee.Tests.Api;

// Whose files somebody may fetch.
//
// At the API layer for the same reason the guarantor reach tests are: the gap is in the
// controller. /files/{id} and /files/{id}/download carry [Authorize] and nothing else,
// and the service behind them filters by tenant alone — "another company's file id is
// simply not here". Within one company that leaves every file readable by every signed-in
// colleague who has an id, and the ids travel in payloads: a passport filed during
// onboarding, a payslip, a fit note attached to a sickness case.
//
// The rule is that a file is reachable when you uploaded it, when it is an avatar, or
// when it belongs to an employee you can already see. Anything filed against a project,
// a case or an approval is reached through that module's own download route, which checks
// that module's permission — not through here.
//
// Downloads are asserted only on the refusals. ApiFactory runs with no bucket, so the
// storage call a permitted download then makes would throw; the metadata endpoint covers
// the permitted side, and that the refusal lands before storage is touched is exactly
// what the 404 on the download route shows.
[Collection(PostgresCollection.Name)]
public class FileReachTests(PostgresFixture fixture)
{
    private Guid _tenantId;
    private Guid _bolaId;
    private Guid _adaId;
    private Guid _bolaUserId;
    private Guid _adaUserId;

    // Bola is the caller and holds no access level, so only the self-service floor puts
    // them anywhere near these endpoints — which is the case under test.
    private Guid _bolasPassport;
    private Guid _adasPassport;
    private Guid _bolasStrayUpload;
    private Guid _adasStrayUpload;
    private Guid _adasAvatar;
    private Guid _projectDocument;
    private Guid _adasFiledDocument;

    private async Task<ApiFactory> ArrangeAsync()
    {
        await fixture.ResetAsync();

        _tenantId = Guid.NewGuid();
        _bolaUserId = Guid.NewGuid();
        _adaUserId = Guid.NewGuid();
        _bolaId = Guid.NewGuid();
        _adaId = Guid.NewGuid();

        Guid departmentId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext())
        {
            seed.Tenants.Add(new Tenant
            {
                Id = _tenantId,
                Name = "Acme",
                Slug = $"acme-{_tenantId:N}",
                CountryCode = CountryCode.Nigeria,
            });

            await seed.SaveChangesAsync();
        }

        await using (MoteeDbContext scoped = fixture.CreateContext(_tenantId))
        {
            scoped.Departments.Add(new Department
            {
                Id = departmentId,
                TenantId = _tenantId,
                Name = "Engineering",
                Code = "ENG",
            });

            _bolasPassport = AddJoiner(scoped, _bolaId, departmentId, "Bola", _bolaUserId);
            _adasPassport = AddJoiner(scoped, _adaId, departmentId, "Ada", _adaUserId);

            // Uploaded and never attached to anything — the window between POST /files
            // and the call that files it against a record.
            _bolasStrayUpload = AddFile(scoped, FilePurpose.EmployeeDocument, _bolaUserId);
            _adasStrayUpload = AddFile(scoped, FilePurpose.EmployeeDocument, _adaUserId);

            _adasAvatar = AddFile(scoped, FilePurpose.EmployeeAvatar, _adaUserId);

            // How the Employee Documents panel files things: uploaded by whoever is at
            // the keyboard, owned by the employee it is about, and referenced by no
            // other table. The owner column is the only link there is.
            _adasFiledDocument = AddFile(
                scoped, FilePurpose.EmployeeDocument, Guid.NewGuid(), ownerId: _adaId);

            Employee ada = scoped.Employees.Local.First(employee => employee.Id == _adaId);
            ada.AvatarFileId = _adasAvatar;

            // Filed against a project, which has its own download route.
            _projectDocument = AddFile(scoped, FilePurpose.ProjectDocument, _adaUserId);

            AddAccount(scoped, _bolaUserId, _bolaId, "bola");
            AddAccount(scoped, _adaUserId, _adaId, "ada");

            await scoped.SaveChangesAsync();
        }

        return new ApiFactory(fixture.ConnectionString!)
        {
            ActingAs = _bolaUserId,
            ActingTenant = _tenantId,

            // What a real token carries. Self scope reaches nobody without it, so
            // leaving it off would 404 every case and pass the leak tests for the
            // wrong reason.
            ActingEmployee = _bolaId,
        };
    }

    [SkippableFact]
    public async Task TheyCanReadADocumentTheyFiledThemselves()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        using ApiFactory api = await ArrangeAsync();

        HttpResponseMessage response = await api.CreateClient()
            .GetAsync($"/api/v1/files/{_bolasPassport:D}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // The leak this exists for. Bola is an ordinary member of staff with no permission
    // over Ada, and a passport is the most sensitive thing the pack collects.
    [SkippableFact]
    public async Task TheyCannotReadAColleaguesPassport()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        using ApiFactory api = await ArrangeAsync();

        HttpClient client = api.CreateClient();

        Assert.Equal(
            HttpStatusCode.NotFound,
            (await client.GetAsync($"/api/v1/files/{_adasPassport:D}")).StatusCode);

        // And the bytes, which is the request that matters. A 404 here also shows the
        // refusal lands before storage is reached.
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await client.GetAsync($"/api/v1/files/{_adasPassport:D}/download")).StatusCode);
    }

    // The upload-then-attach window: a file is stored by one call and filed by the next,
    // so between them nothing references it and only the uploader can see it.
    [SkippableFact]
    public async Task TheyCanReadSomethingTheyJustUploaded()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        using ApiFactory api = await ArrangeAsync();

        HttpResponseMessage response = await api.CreateClient()
            .GetAsync($"/api/v1/files/{_bolasStrayUpload:D}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [SkippableFact]
    public async Task TheyCannotReadSomethingSomebodyElseUploaded()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        using ApiFactory api = await ArrangeAsync();

        HttpResponseMessage response = await api.CreateClient()
            .GetAsync($"/api/v1/files/{_adasStrayUpload:D}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // A face in a staff list is not a private document, and every directory row already
    // renders one. Refusing these would break the lists while protecting nothing.
    [SkippableFact]
    public async Task AColleaguesPhotoIsStillReadable()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        using ApiFactory api = await ArrangeAsync();

        HttpResponseMessage response = await api.CreateClient()
            .GetAsync($"/api/v1/files/{_adasAvatar:D}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // The other half of the rule, and the half the Onboarding Documents panel depends on.
    //
    // HR did not upload Ada's passport — the joiner did — so the uploader rule cannot
    // carry this, and these endpoints have no [RequiresPermission] for a scope to come
    // from. The reach is resolved from what the employees module grants the caller, and
    // if that resolution is wrong this is the only test that notices.
    [SkippableFact]
    public async Task SomebodyWhoMayReadTheEmployeeMayReadWhatIsFiledAgainstThem()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        using ApiFactory api = await ArrangeAsync();

        Guid hrUserId = Guid.NewGuid();

        await GrantEmployeesViewAsync(hrUserId);

        api.ActingAs = hrUserId;

        // No employee record of their own, which is the ordinary case for an admin
        // account and would make a self-service-only rule refuse them.
        api.ActingEmployee = null;

        HttpResponseMessage response = await api.CreateClient()
            .GetAsync($"/api/v1/files/{_adasPassport:D}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // The regression this nearly shipped with.
    //
    // A document filed against an employee through the Employee Documents panel is
    // referenced by no table at all: the panel uploads it with the employee as owner and
    // lists it back by owner, so stored_files.owner_id is the only link that exists.
    // Reading only the referencing tables made every one of those files unreachable by
    // anybody except whoever uploaded it — including the employee whose document it is.
    [SkippableFact]
    public async Task ADocumentFiledAgainstThemIsReadableByThemselves()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        using ApiFactory api = await ArrangeAsync();

        api.ActingAs = _adaUserId;
        api.ActingEmployee = _adaId;

        HttpResponseMessage response = await api.CreateClient()
            .GetAsync($"/api/v1/files/{_adasFiledDocument:D}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [SkippableFact]
    public async Task ADocumentFiledAgainstThemIsReadableByWhoeverMayReadThem()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        using ApiFactory api = await ArrangeAsync();

        Guid hrUserId = Guid.NewGuid();

        await GrantEmployeesViewAsync(hrUserId);

        api.ActingAs = hrUserId;
        api.ActingEmployee = null;

        HttpResponseMessage response = await api.CreateClient()
            .GetAsync($"/api/v1/files/{_adasFiledDocument:D}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // And still not by a colleague with no reach over them, which is the point of all
    // of this.
    [SkippableFact]
    public async Task ADocumentFiledAgainstSomebodyElseStaysOutOfReach()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        using ApiFactory api = await ArrangeAsync();

        HttpResponseMessage response = await api.CreateClient()
            .GetAsync($"/api/v1/files/{_adasFiledDocument:D}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // Reached through GET /projects/{id}/documents/{documentId}/download, which checks
    // the project's own permission. The generic route must not be a way around it.
    [SkippableFact]
    public async Task AnotherModulesFileIsNotReachableHere()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        using ApiFactory api = await ArrangeAsync();

        HttpResponseMessage response = await api.CreateClient()
            .GetAsync($"/api/v1/files/{_projectDocument:D}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // An account that may read every employee in the company, and nothing else.
    private async Task GrantEmployeesViewAsync(Guid userId)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        Guid levelId = Guid.NewGuid();

        seed.AccessLevels.Add(new AccessLevel
        {
            Id = levelId,
            TenantId = _tenantId,
            Name = "People Team",
            Kind = AccessLevelKind.Custom,
            Status = AccessLevelStatus.Active,
            Scope = new DataScope { Kind = DataScopeKind.All },
            Permissions =
            [
                new ModulePermission
                {
                    Module = "organization.employees",
                    Access = true,
                    Actions = [PermissionAction.View],
                },
            ],
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

        seed.Users.Add(new ApplicationUser
        {
            Id = userId,
            FirstName = "Ngozi",
            LastName = "Hr",
            Email = "ngozi@acme.com",
            UserName = "ngozi@acme.com",
            NormalizedEmail = "NGOZI@ACME.COM",
            CreatedAt = DateTimeOffset.UtcNow,
        });

        seed.TenantMemberships.Add(new TenantMembership
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            TenantId = _tenantId,
            Status = MembershipStatus.Active,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        seed.UserAccessLevels.Add(new UserAccessLevel
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            UserId = userId,
            AccessLevelId = levelId,
            AssignedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();
    }

    // An employee, their onboarding record, and a passport filed on it.
    private Guid AddJoiner(
        MoteeDbContext seed,
        Guid employeeId,
        Guid departmentId,
        string first,
        Guid uploaderId)
    {
        seed.Employees.Add(new Employee
        {
            Id = employeeId,
            TenantId = _tenantId,
            FirstName = first,
            LastName = "Okafor",
            Email = $"{first.ToLowerInvariant()}@acme.com",
            DepartmentId = departmentId,
            Status = EmployeeStatus.Active,
        });

        Guid recordId = Guid.NewGuid();

        seed.OnboardingRecords.Add(new OnboardingRecord
        {
            Id = recordId,
            TenantId = _tenantId,
            EmployeeId = employeeId,
            Stage = OnboardingStage.Completed,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

        Guid fileId = AddFile(seed, FilePurpose.EmployeeDocument, uploaderId);

        seed.JoinerDocuments.Add(new JoinerDocument
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            OnboardingRecordId = recordId,
            Kind = JoinerDocumentKind.Passport,
            FileId = fileId,
            UploadedAt = DateTimeOffset.UtcNow,
        });

        return fileId;
    }

    private Guid AddFile(
        MoteeDbContext seed,
        FilePurpose purpose,
        Guid uploadedBy,
        Guid? ownerId = null)
    {
        Guid id = Guid.NewGuid();

        seed.StoredFiles.Add(new StoredFile
        {
            Id = id,
            TenantId = _tenantId,
            Purpose = purpose,
            OwnerId = ownerId,
            FileName = $"{purpose}-{id:N}.pdf",
            ContentType = "application/pdf",
            SizeBytes = 1024,
            StorageKey = $"{_tenantId:N}/documents/{id:N}.pdf",
            UploadedByUserId = uploadedBy,
            UploadedAt = DateTimeOffset.UtcNow,
        });

        return id;
    }

    private void AddAccount(MoteeDbContext seed, Guid userId, Guid employeeId, string first)
    {
        seed.Users.Add(new ApplicationUser
        {
            Id = userId,
            FirstName = first,
            LastName = "Okafor",
            Email = $"{first}@acme.com",
            UserName = $"{first}@acme.com",
            NormalizedEmail = $"{first.ToUpperInvariant()}@ACME.COM",
            CreatedAt = DateTimeOffset.UtcNow,
        });

        seed.TenantMemberships.Add(new TenantMembership
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            TenantId = _tenantId,
            EmployeeId = employeeId,
            Status = MembershipStatus.Active,
            CreatedAt = DateTimeOffset.UtcNow,
        });
    }
}
