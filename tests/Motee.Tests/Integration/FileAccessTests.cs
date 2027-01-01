using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Employees;
using Motee.Application.Files;
using Motee.Application.Organisation;
using Motee.Domain.Authorization;
using Motee.Domain.Documents;
using Motee.Domain.Employees;
using Motee.Domain.Files;
using Motee.Domain.Organisation;
using Motee.Infrastructure.Persistence;

namespace Motee.Tests.Integration;

// Who may list a company's files, and who may delete one.
//
// GetAsync and OpenAsync were narrowed when the by-id reads were closed; the
// list and the delete were left behind, and the interface's own comment —
// "the reads take a viewer, and it is not optional" — was true of three
// methods out of four. Any signed-in user could ask for every employeeDocument
// in the company and get back every file's name, owner and id, then delete any
// of them by that id.
//
// The rule here is the same one ReadableAsync applies to a single file, which
// is the point: a list that narrows differently from the read behind it is two
// rules, and the looser one is the one that leaks.
//
// Written before the fix.
[Collection(PostgresCollection.Name)]
public class FileAccessTests(PostgresFixture fixture)
{
    private Guid _tenantId;
    private Guid _hrUserId;
    private Guid _caraId;
    private Guid _bolaId;
    private Guid _deleId;

    // ── listing ─────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task HrSeesEveryEmployeeDocument()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await DocumentAsync(provider, _bolaId);
        await DocumentAsync(provider, _deleId);

        Assert.Equal(
            2,
            (await Files(provider).ListAsync(
                FilePurpose.EmployeeDocument, null, Viewer.Everything)).Count);
    }

    // The fault as reported: any signed-in account could ask for
    // purpose=employeeDocument with no owner and get the whole company's
    // documents back, each with its name, owner and id.
    //
    // How far a caller reaches is resolved from their own account's grant on
    // organization.employees — not from the viewer's scope, because these
    // endpoints carry no [RequiresPermission] to put a scope on. So an account
    // holding nothing reaches nobody, which is this test, and a Team-scoped
    // manager reaches their team through the same EmployeesReachAsync that
    // ReadableAsync has always used for the single read.
    [SkippableFact]
    public async Task AnAccountHoldingNothingSeesNoDocumentsAtAll()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await DocumentAsync(provider, _bolaId);
        await DocumentAsync(provider, _deleId);

        // HR uploaded both. Somebody else is the one now asking, and the
        // uploader exemption must not answer for them.
        As(provider, Guid.NewGuid());

        Assert.Empty(await Files(provider).ListAsync(
            FilePurpose.EmployeeDocument, null, Managing(_caraId)));
    }

    // Naming the owner must not widen anything. An id is a guess away, and the
    // whole fault was that asking for one was never checked.
    [SkippableFact]
    public async Task AManagerCannotListAColleaguesDocumentsByNamingThem()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await DocumentAsync(provider, _deleId);

        As(provider, Guid.NewGuid());

        Assert.Empty(await Files(provider).ListAsync(
            FilePurpose.EmployeeDocument, _deleId, Managing(_caraId)));
    }

    [SkippableFact]
    public async Task AnEmployeeSeesOnlyTheirOwnDocuments()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid mine = await DocumentAsync(provider, _bolaId);

        await DocumentAsync(provider, _deleId);

        As(provider, Guid.NewGuid());

        IReadOnlyList<StoredFileDto> listed = await Files(provider).ListAsync(
            FilePurpose.EmployeeDocument, null, Themself(_bolaId));

        Assert.Equal(mine, Assert.Single(listed).Id);
    }

    // The staff-list face. Every directory row renders one, so narrowing these
    // would break the lists while protecting nothing — and ReadableAsync
    // already says so for the single read.
    [SkippableFact]
    public async Task AvatarsStayVisibleToEverybody()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await DocumentAsync(provider, _deleId, FilePurpose.EmployeeAvatar);

        Assert.Single(await Files(provider).ListAsync(
            FilePurpose.EmployeeAvatar, null, Themself(_bolaId)));
    }

    // A purpose whose owner is not a person — a logo, an approval attachment —
    // has no employee behind it, so ReadableAsync refuses it to everybody but
    // the uploader and sends the rest through the module that owns it. The list
    // has to answer the same way.
    [SkippableFact]
    public async Task FilesWithNobodyBehindThemAreListedOnlyByWhoeverUploadedThem()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await LogoAsync(provider);

        // Somebody else signed in: nothing.
        As(provider, Guid.NewGuid());

        Assert.Empty(await Files(provider).ListAsync(
            FilePurpose.CompanyLogo, null, Themself(_bolaId)));

        // Whoever put it there still sees it, which is what keeps the two-step
        // upload working.
        As(provider, Stranger);

        Assert.Single(await Files(provider).ListAsync(
            FilePurpose.CompanyLogo, null, Themself(_bolaId)));

        Assert.Single(await Files(provider).ListAsync(
            FilePurpose.CompanyLogo, null, Viewer.Everything));
    }

    // ── deleting ────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task AColleagueCannotDeleteSomebodysFile()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await DocumentAsync(provider, _deleId);

        As(provider, _bolaId);

        Assert.False(await Files(provider).DeleteAsync(id, Themself(_bolaId)));

        // Refused, and still there — the fault was that it went.
        Assert.True(await ExistsAsync(id));
    }

    // Not even the person it is filed against. Removing a document from
    // somebody's record is HR's decision, and an employee who could delete
    // their own disciplinary letter is a record nobody can rely on.
    [SkippableFact]
    public async Task TheEmployeeAFileIsAboutCannotDeleteIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await DocumentAsync(provider, _bolaId);

        As(provider, _bolaId);

        Assert.False(await Files(provider).DeleteAsync(id, Themself(_bolaId)));
        Assert.True(await ExistsAsync(id));
    }

    // The two-step upload: one call stores the file, the next files it against
    // a record. Somebody who abandons the form in between has to be able to
    // take back what they just put there.
    [SkippableFact]
    public async Task WhoeverUploadedAFileCanTakeItBack()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await DocumentAsync(provider, _bolaId);

        // DocumentAsync uploads as the HR user.
        Assert.True(await Files(provider).DeleteAsync(id, Themself(_bolaId)));
        Assert.False(await ExistsAsync(id));
    }

    [SkippableFact]
    public async Task HrCanDeleteAFile()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await DocumentAsync(provider, _deleId);

        As(provider, Guid.NewGuid());

        Assert.True(await Files(provider).DeleteAsync(id, Viewer.Everything));
        Assert.False(await ExistsAsync(id));
    }

    [SkippableFact]
    public async Task DeletingAFileThatIsNotThereIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Assert.False(await Files(provider).DeleteAsync(Guid.NewGuid(), Viewer.Everything));
    }

    // ── opening a document the company handed them ───────────────────────────
    //
    // The share was recorded, the document listed on /documents/mine, and the download
    // 404ed: ReadableAsync only ever asked which employee a file hung off, and a
    // document shared with a colleague hangs off somebody else.

    [SkippableFact]
    public async Task SomebodyADocumentIsSharedWithCanOpenIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid fileId = await SharedDocumentAsync(provider, AssignmentScope.Specific, _bolaId);

        // Bola is not the uploader, reaches nobody, and the document is filed against
        // nobody at all. The share is the only thing that can let this through.
        As(provider, Guid.NewGuid());

        Assert.NotNull(await Files(provider).OpenAsync(fileId, Themself(_bolaId)));
    }

    [SkippableFact]
    public async Task ButNotSomebodyItWasNotSharedWith()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid fileId = await SharedDocumentAsync(provider, AssignmentScope.Specific, _bolaId);

        As(provider, Guid.NewGuid());

        Assert.Null(await Files(provider).OpenAsync(fileId, Themself(_deleId)));
    }

    // The staff handbook, which has no employee behind it and is for everybody.
    [SkippableFact]
    public async Task AndEverybodyCanOpenAGlobalDocument()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid fileId = await SharedDocumentAsync(provider, AssignmentScope.Global);

        As(provider, Guid.NewGuid());

        Assert.NotNull(await Files(provider).OpenAsync(fileId, Themself(_deleId)));
    }

    // Withdrawn from circulation stops listing, so it has to stop opening too.
    [SkippableFact]
    public async Task AnArchivedDocumentStopsOpening()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid fileId = await SharedDocumentAsync(provider, AssignmentScope.Global);

        await using (MoteeDbContext write = fixture.CreateContext(_tenantId))
        {
            HrDocument document = await write.HrDocuments.FirstAsync();
            document.IsArchived = true;

            await write.SaveChangesAsync();
        }

        As(provider, Guid.NewGuid());

        Assert.Null(await Files(provider).OpenAsync(fileId, Themself(_deleId)));
    }

    // ── helpers ─────────────────────────────────────────────────────────────

    // A document in the library, its bytes in stored_files, and a share if one is named.
    // Seeded rather than raised through DocumentService, because what is under test is
    // the file read and not the filing.
    private async Task<Guid> SharedDocumentAsync(
        ServiceProvider provider,
        AssignmentScope assignment,
        Guid? shareWith = null)
    {
        As(provider, Stranger);

        FileUploadResult upload = await Files(provider).UploadAsync(new FileUpload
        {
            Purpose = FilePurpose.CompanyDocument,
            FileName = "handbook.pdf",
            ContentType = "application/pdf",
            Content = new MemoryStream(Pdf),
            SizeBytes = Pdf.Length,
        });

        Assert.True(upload.Succeeded, upload.Rejection.ToString());

        Guid fileId = upload.File!.Id;
        Guid documentId = Guid.NewGuid();
        DateTimeOffset now = DateTimeOffset.UtcNow;

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        Guid folderId = await seed.DocumentFolders
            .Select(folder => folder.Id)
            .FirstOrDefaultAsync();

        if (folderId == Guid.Empty)
        {
            folderId = Guid.NewGuid();

            seed.DocumentFolders.Add(new DocumentFolder
            {
                Id = folderId,
                TenantId = _tenantId,
                Name = $"Policies {documentId:N}",
                Type = FolderType.Custom,
                CreatedAt = now,
            });
        }

        seed.HrDocuments.Add(new HrDocument
        {
            Id = documentId,
            TenantId = _tenantId,
            Name = "Staff handbook",
            Category = DocumentCategory.Policy,
            FolderId = folderId,
            Assignment = assignment,
            CreatedAt = now,
            UpdatedAt = now,
        });

        seed.DocumentVersions.Add(new DocumentVersion
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            DocumentId = documentId,
            Version = 1,
            StoredFileId = fileId,
            SizeBytes = Pdf.Length,
            UploadedAt = now,
        });

        if (shareWith is Guid employeeId)
        {
            seed.DocumentShares.Add(new DocumentShare
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                DocumentId = documentId,
                EmployeeId = employeeId,
                Permission = DocumentPermission.Download,
                SharedAt = now,
            });
        }

        await seed.SaveChangesAsync();

        return fileId;
    }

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
        _hrUserId = registration.UserId;

        ServiceProvider provider = fixture.BuildProvider();

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            _hrUserId.ToString();

        Guid departmentId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" }))
            .Department!.Id;

        _caraId = await HireAsync(provider, "Cara", departmentId);
        _bolaId = await HireAsync(provider, "Bola", departmentId, managerId: _caraId);
        _deleId = await HireAsync(provider, "Dele", departmentId);

        return provider;
    }

    private static async Task<Guid> HireAsync(
        ServiceProvider provider, string first, Guid departmentId, Guid? managerId = null) =>
        (await Resolve<IEmployeeService>(provider).CreateAsync(new EmployeeRequest
        {
            FirstName = first,
            LastName = "Okafor",
            Email = $"{first.ToLowerInvariant()}@acme.com",
            Phone = "08012345678",
            JobTitle = "Engineer",
            DepartmentId = departmentId,
            ManagerId = managerId,
            EmploymentType = EmploymentType.FullTime,
            Status = EmployeeStatus.Active,
            StartDate = new DateOnly(2022, 1, 10),
        })).Employee!.Id;

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static IFileUploadService Files(ServiceProvider provider) =>
        Resolve<IFileUploadService>(provider);

    // Who the request is coming from, which is what the uploader check reads.
    private static void As(ServiceProvider provider, Guid userId) =>
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            userId.ToString();

    private static Viewer Managing(Guid employeeId) =>
        Viewer.Of(new DataScope { Kind = DataScopeKind.DirectReports }, employeeId);

    private static Viewer Themself(Guid employeeId) =>
        Viewer.Of(new DataScope { Kind = DataScopeKind.Self }, employeeId);

    private static readonly byte[] Pdf = [0x25, 0x50, 0x44, 0x46, 0x2D, 0x31, 0x2E, 0x34];

    private static readonly byte[] Png =
        [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x01, 0x02];

    private static async Task<Guid> DocumentAsync(
        ServiceProvider provider,
        Guid ownerId,
        FilePurpose purpose = FilePurpose.EmployeeDocument)
    {
        bool image = purpose == FilePurpose.EmployeeAvatar;

        FileUploadResult result = await Files(provider).UploadAsync(new FileUpload
        {
            Purpose = purpose,
            OwnerId = ownerId,
            FileName = image ? "face.png" : "letter.pdf",
            ContentType = image ? "image/png" : "application/pdf",
            Content = new MemoryStream(image ? Png : Pdf),
            SizeBytes = image ? Png.Length : Pdf.Length,
        });

        Assert.True(result.Succeeded, result.Rejection.ToString());

        return result.File!.Id;
    }

    // Uploaded by somebody other than the employees in these tests, so the
    // uploader exemption has a caller to belong to that is nobody's own file.
    private static readonly Guid Stranger = Guid.NewGuid();

    private static async Task<Guid> LogoAsync(ServiceProvider provider)
    {
        As(provider, Stranger);

        FileUploadResult result = await Files(provider).UploadAsync(new FileUpload
        {
            Purpose = FilePurpose.CompanyLogo,
            FileName = "logo.png",
            ContentType = "image/png",
            Content = new MemoryStream(Png),
            SizeBytes = Png.Length,
        });

        Assert.True(result.Succeeded, result.Rejection.ToString());

        return result.File!.Id;
    }

    private async Task<bool> ExistsAsync(Guid fileId)
    {
        await using MoteeDbContext context = fixture.CreateContext(_tenantId);

        return await context.StoredFiles.AnyAsync(file => file.Id == fileId);
    }
}
