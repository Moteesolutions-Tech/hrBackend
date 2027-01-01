using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Common;
using Motee.Application.Documents;
using Motee.Application.Employees;
using Motee.Application.Organisation;
using Motee.Domain.Authorization;
using Motee.Domain.Documents;
using Motee.Domain.Employees;
using Motee.Domain.Files;
using Motee.Domain.Notifications;
using Motee.Domain.Organisation;
using Motee.Infrastructure.Identity;
using Motee.Infrastructure.Persistence;

namespace Motee.Tests.Integration;

// The company's filing, over the top of stored_files.
//
// Written before the service was, so the expectations come from what a document
// system has to do rather than from what the code happens to do. Three rules carry
// most of the weight:
//
//   - A version is never overwritten, because "what did the policy say in March" is
//     the question this exists to answer.
//   - An acknowledgement is against a version, so reuploading asks again rather than
//     inheriting an agreement to something nobody has read.
//   - Trashing is recoverable and archiving is not the same thing.
[Collection(PostgresCollection.Name)]
public class DocumentServiceTests(PostgresFixture fixture)
{
    private Guid _tenantId;
    private Guid _employeeId;
    private Guid _colleagueId;
    private Guid _departmentId;
    private Guid _otherDepartmentId;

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

        IDepartmentService departments = Resolve<IDepartmentService>(provider);

        _departmentId = (await departments
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" }))
            .Department!.Id;

        _otherDepartmentId = (await departments
            .CreateAsync(new DepartmentRequest { Name = "Sales", Code = "SAL" }))
            .Department!.Id;

        _employeeId = await HireAsync(provider, _departmentId, "Bola", "bola@acme.com");
        _colleagueId = await HireAsync(provider, _otherDepartmentId, "Cara", "cara@acme.com");

        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            (await GiveAccountAsync(_employeeId, "bola")).ToString();

        return provider;
    }

    private async Task<Guid> GiveAccountAsync(Guid employeeId, string handle)
    {
        Guid userId = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.Users.Add(new Motee.Infrastructure.Identity.ApplicationUser
        {
            Id = userId,
            FirstName = handle,
            LastName = "Okafor",
            Email = $"{handle}-login@acme.com",
            NormalizedEmail = $"{handle.ToUpperInvariant()}-LOGIN@ACME.COM",
            EmailConfirmed = true,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        // Ties this account to the company: ICurrentEmployee reads the membership.
        seed.TenantMemberships.Add(new Motee.Domain.Tenants.TenantMembership
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            TenantId = _tenantId,
            EmployeeId = employeeId,
            Status = Motee.Domain.Tenants.MembershipStatus.Active,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();

        return userId;
    }

    private static async Task<Guid> HireAsync(
        ServiceProvider provider,
        Guid departmentId,
        string first,
        string email) =>
        (await Resolve<IEmployeeService>(provider).CreateAsync(new EmployeeRequest
        {
            FirstName = first,
            LastName = "Okafor",
            Email = email,
            Phone = "08012345678",
            JobTitle = "Engineer",
            DepartmentId = departmentId,
            EmploymentType = EmploymentType.FullTime,
            Status = EmployeeStatus.Active,
        })).Employee!.Id;

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    // Documents reference an already-uploaded file. Seeded directly rather than
    // through the upload endpoint, which has its own tests and would put S3 in the
    // middle of these.
    private async Task<Guid> FileAsync(string name = "handbook.pdf", long size = 1024)
    {
        Guid id = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.StoredFiles.Add(new StoredFile
        {
            Id = id,
            TenantId = _tenantId,
            Purpose = FilePurpose.CompanyDocument,
            FileName = name,
            ContentType = "application/pdf",
            SizeBytes = size,
            StorageKey = $"documents/{id}",
            UploadedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();

        return id;
    }

    // Find or create. Several tests file more than one document, and creating the
    // folder each time trips the duplicate-name rule the service is right to have.
    private static async Task<Guid> AnyFolderAsync(ServiceProvider provider)
    {
        IDocumentService documents = Resolve<IDocumentService>(provider);

        IReadOnlyList<FolderDto> existing = await documents.FoldersAsync();

        return existing.FirstOrDefault(folder => folder.Name == "Policies")?.Id
            ?? (await documents.CreateFolderAsync(new FolderRequest { Name = "Policies" }))
                .Folder!.Id;
    }

    private async Task<CreateDocumentRequest> DocumentAsync(
        ServiceProvider provider,
        string name = "Staff Handbook",
        bool requiresAcknowledgement = false,
        AssignmentScope assignment = AssignmentScope.Specific) => new()
    {
        Name = name,
        Category = DocumentCategory.Handbook,
        FolderId = await AnyFolderAsync(provider),
        StoredFileId = await FileAsync(),
        Description = "What everybody needs to know.",
        Assignment = assignment,
        RequiresAcknowledgement = requiresAcknowledgement,
    };

    // ── folders ─────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task AFolderCanBeCreatedAndRenamed()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IDocumentService documents = Resolve<IDocumentService>(provider);

        FolderResult created = await documents.CreateFolderAsync(
            new FolderRequest { Name = "Policies" });

        Assert.True(created.Succeeded, created.Outcome.ToString());
        Assert.Equal(FolderType.Custom, created.Folder!.Type);
        Assert.True(created.Folder.CanDelete);

        Assert.Equal(
            "Company Policies",
            (await documents.RenameFolderAsync(created.Folder.Id, "Company Policies"))
                .Folder!.Name);
    }

    // Two folders with one name under the same parent is a filing system nobody can
    // navigate.
    [SkippableFact]
    public async Task TwoFoldersCannotShareANameUnderTheSameParent()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IDocumentService documents = Resolve<IDocumentService>(provider);

        await documents.CreateFolderAsync(new FolderRequest { Name = "Policies" });

        Assert.Equal(
            DocumentOutcome.DuplicateFolderName,
            (await documents.CreateFolderAsync(new FolderRequest { Name = "Policies" })).Outcome);
    }

    // The same name under a different parent is ordinary filing.
    [SkippableFact]
    public async Task TheSameNameIsFineInADifferentParent()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IDocumentService documents = Resolve<IDocumentService>(provider);

        Guid parent = (await documents.CreateFolderAsync(
            new FolderRequest { Name = "Engineering" })).Folder!.Id;

        await documents.CreateFolderAsync(new FolderRequest { Name = "Policies" });

        Assert.True((await documents.CreateFolderAsync(
            new FolderRequest { Name = "Policies", ParentId = parent })).Succeeded);
    }

    // Deleting a folder of documents by accident is not recoverable the way
    // trashing one document is.
    [SkippableFact]
    public async Task AFolderWithDocumentsInItCannotBeDeleted()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IDocumentService documents = Resolve<IDocumentService>(provider);

        // Its own folder, not the shared one AnyFolderAsync reaches for. Registration
        // seeds Policies as a System folder, and a System folder is refused as
        // undeletable before emptiness is ever considered — which is the right order and
        // the wrong refusal to be asserting here.
        Guid folderId = (await documents.CreateFolderAsync(
            new FolderRequest { Name = "Q4 board papers" })).Folder!.Id;

        CreateDocumentRequest request = await DocumentAsync(provider) with
        {
            FolderId = folderId,
        };

        Assert.True((await documents.CreateAsync(request)).Succeeded);

        Assert.Equal(
            DocumentOutcome.FolderNotEmpty,
            await documents.DeleteFolderAsync(folderId));
    }

    // ── documents and versions ──────────────────────────────────────────────

    [SkippableFact]
    public async Task ANewDocumentStartsAtVersionOne()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        DocumentResult created = await Resolve<IDocumentService>(provider)
            .CreateAsync(await DocumentAsync(provider));

        Assert.True(created.Succeeded, created.Outcome.ToString());

        DocumentVersionDto version = Assert.Single(created.Document!.Versions);

        Assert.Equal(1, version.Version);
        Assert.Equal(1024, version.SizeBytes);
        Assert.False(created.Document.IsArchived);
        Assert.False(created.Document.IsTrashed);
    }

    // "What did the policy say in March" is the question this exists to answer, so
    // a reupload adds rather than replaces.
    [SkippableFact]
    public async Task AReuploadAddsAVersionAndKeepsTheOldOne()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IDocumentService documents = Resolve<IDocumentService>(provider);

        Guid id = (await documents.CreateAsync(await DocumentAsync(provider))).Document!.Id;

        DocumentDto after = (await documents.AddVersionAsync(id, new AddVersionRequest
        {
            StoredFileId = await FileAsync("handbook-v2.pdf", size: 2048),
            Notes = "Added the remote working section.",
        })).Document!;

        Assert.Equal(2, after.Versions.Count);

        // Newest first, so the current one is simply the first.
        Assert.Equal(2, after.Versions[0].Version);
        Assert.Equal(2048, after.Versions[0].SizeBytes);
        Assert.Equal(1, after.Versions[1].Version);
    }

    [SkippableFact]
    public async Task ADocumentCitingAFileThatDoesNotExistIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        CreateDocumentRequest request = await DocumentAsync(provider);

        Assert.Equal(
            DocumentOutcome.FileNotFound,
            (await Resolve<IDocumentService>(provider)
                .CreateAsync(request with { StoredFileId = Guid.NewGuid() })).Outcome);
    }

    // Archived is deliberate and trashed is a mistake somebody may want back. Both
    // are out of the way, and neither shows by default.
    [SkippableFact]
    public async Task ArchivedAndTrashedAreHiddenUnlessAskedFor()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IDocumentService documents = Resolve<IDocumentService>(provider);

        Guid archived = (await documents.CreateAsync(
            await DocumentAsync(provider, "Old Handbook"))).Document!.Id;
        Guid trashed = (await documents.CreateAsync(
            await DocumentAsync(provider, "Wrong Upload"))).Document!.Id;
        await documents.CreateAsync(await DocumentAsync(provider, "Current Handbook"));

        await documents.ArchiveAsync(archived);
        await documents.TrashAsync(trashed);

        Assert.Equal(
            "Current Handbook",
            Assert.Single((await documents.ListAsync(new DocumentQuery())).Items).Name);

        Assert.Equal(
            2,
            (await documents.ListAsync(new DocumentQuery { IncludeArchived = true })).Items.Count);
    }

    // Recoverable, which is the whole reason trashing exists.
    [SkippableFact]
    public async Task ATrashedDocumentCanBeRestored()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IDocumentService documents = Resolve<IDocumentService>(provider);

        Guid id = (await documents.CreateAsync(await DocumentAsync(provider))).Document!.Id;

        Assert.True((await documents.TrashAsync(id)).Document!.IsTrashed);
        Assert.False((await documents.RestoreAsync(id)).Document!.IsTrashed);
    }

    // HR can destroy a document for good, and only out of the bin — the same two-step
    // an employee gets on their own uploads. One click should not be irrecoverable.
    [SkippableFact]
    public async Task HrDeletesADocumentForGoodOnlyOutOfTheBin()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IDocumentService documents = Resolve<IDocumentService>(provider);

        Guid id = (await documents.CreateAsync(await DocumentAsync(provider))).Document!.Id;

        Assert.Equal(
            DocumentOutcome.NotTrashed,
            (await documents.DeleteAsync(id)).Outcome);

        await documents.TrashAsync(id);

        Assert.True((await documents.DeleteAsync(id)).Succeeded);

        Assert.Equal(DocumentOutcome.NotFound, (await documents.DeleteAsync(id)).Outcome);
        Assert.Null(await documents.GetAsync(id, Viewer.Everything));
    }

    // Who issued it, which is the question a right-to-work check asks and the row could
    // not previously answer. Free text: the issuer of a passport is a government, of a
    // certificate an awarding body, and no fixed list covers both.
    [SkippableFact]
    public async Task ADocumentRecordsWhoIssuedIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IDocumentService documents = Resolve<IDocumentService>(provider);

        CreateDocumentRequest request = await DocumentAsync(provider);

        DocumentDto filed = (await documents.CreateAsync(
            request with { Category = DocumentCategory.Identity, Issuer = "NIMC" })).Document!;

        Assert.Equal("NIMC", filed.Issuer);

        DocumentDto corrected = (await documents.UpdateAsync(filed.Id, new UpdateDocumentRequest
        {
            Name = filed.Name,
            Category = DocumentCategory.Identity,
            FolderId = filed.FolderId,
            Issuer = "Nigeria Immigration Service",
        })).Document!;

        Assert.Equal("Nigeria Immigration Service", corrected.Issuer);
    }

    // Derived, so it becomes true at midnight without anybody touching the row.
    [SkippableFact]
    public async Task ADocumentPastItsExpiryReadsAsExpired()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        CreateDocumentRequest request = await DocumentAsync(provider);

        DocumentDto expired = (await Resolve<IDocumentService>(provider).CreateAsync(
            request with { ExpiryDate = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1) }))
            .Document!;

        Assert.True(expired.IsExpired);
    }

    // ── sharing and reach ───────────────────────────────────────────────────

    [SkippableFact]
    public async Task ADocumentSharedWithSomebodyAppearsInTheirList()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IDocumentService documents = Resolve<IDocumentService>(provider);

        Guid id = (await documents.CreateAsync(await DocumentAsync(provider))).Document!.Id;

        await documents.ShareAsync(id, new ShareDocumentRequest
        {
            EmployeeId = _employeeId,
            Permission = DocumentPermission.Download,
        });

        DocumentDto mine = Assert.Single(await documents.MineAsync());

        Assert.Equal(id, mine.Id);
        Assert.Equal(DocumentPermission.Download, Assert.Single(mine.Shares).Permission);
    }

    // Shared with nobody and assigned to nobody means it reaches nobody — an upload
    // is not a publication.
    [SkippableFact]
    public async Task ADocumentSharedWithNobodyReachesNobody()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IDocumentService documents = Resolve<IDocumentService>(provider);

        await documents.CreateAsync(await DocumentAsync(provider));

        Assert.Empty(await documents.MineAsync());
    }

    [SkippableFact]
    public async Task AGlobalDocumentReachesEverybody()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IDocumentService documents = Resolve<IDocumentService>(provider);

        await documents.CreateAsync(
            await DocumentAsync(provider, assignment: AssignmentScope.Global));

        Assert.Single(await documents.MineAsync());
    }

    // By department, and only the right one.
    [SkippableFact]
    public async Task ADepartmentDocumentReachesThatDepartmentOnly()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IDocumentService documents = Resolve<IDocumentService>(provider);

        CreateDocumentRequest request = await DocumentAsync(
            provider, assignment: AssignmentScope.Department);

        await documents.CreateAsync(request with
        {
            AssignedDepartmentIds = [_otherDepartmentId],
        });

        // Bola is in Engineering; the document went to Sales.
        Assert.Empty(await documents.MineAsync());
    }

    [SkippableFact]
    public async Task SharingWithTheSamePersonTwiceIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IDocumentService documents = Resolve<IDocumentService>(provider);

        Guid id = (await documents.CreateAsync(await DocumentAsync(provider))).Document!.Id;

        ShareDocumentRequest share = new() { EmployeeId = _colleagueId };

        Assert.True((await documents.ShareAsync(id, share)).Succeeded);
        Assert.Equal(
            DocumentOutcome.AlreadyShared, (await documents.ShareAsync(id, share)).Outcome);
    }

    // ── acknowledgement ─────────────────────────────────────────────────────

    [SkippableFact]
    public async Task SomebodyCanAcknowledgeADocumentThatAsksForIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IDocumentService documents = Resolve<IDocumentService>(provider);

        Guid id = (await documents.CreateAsync(await DocumentAsync(
            provider, requiresAcknowledgement: true, assignment: AssignmentScope.Global)))
            .Document!.Id;

        Assert.False(Assert.Single(await documents.MineAsync()).AcknowledgedByMe);

        Assert.True((await documents.AcknowledgeAsync(id)).Succeeded);
        Assert.True(Assert.Single(await documents.MineAsync()).AcknowledgedByMe);
    }

    // Saying so twice would move the date and make a late acknowledgement look
    // prompt.
    [SkippableFact]
    public async Task NobodyAcknowledgesTheSameVersionTwice()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IDocumentService documents = Resolve<IDocumentService>(provider);

        Guid id = (await documents.CreateAsync(await DocumentAsync(
            provider, requiresAcknowledgement: true, assignment: AssignmentScope.Global)))
            .Document!.Id;

        await documents.AcknowledgeAsync(id);

        Assert.Equal(
            DocumentOutcome.AlreadyAcknowledged,
            (await documents.AcknowledgeAsync(id)).Outcome);
    }

    // The rule that matters most here. An acknowledgement surviving a reupload
    // would let a company claim their staff agreed to a policy none of them has
    // seen.
    [SkippableFact]
    public async Task ANewVersionAsksEverybodyAgain()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IDocumentService documents = Resolve<IDocumentService>(provider);

        Guid id = (await documents.CreateAsync(await DocumentAsync(
            provider, requiresAcknowledgement: true, assignment: AssignmentScope.Global)))
            .Document!.Id;

        await documents.AcknowledgeAsync(id);

        await documents.AddVersionAsync(
            id, new AddVersionRequest { StoredFileId = await FileAsync("v2.pdf") });

        Assert.False(Assert.Single(await documents.MineAsync()).AcknowledgedByMe);
        Assert.True((await documents.AcknowledgeAsync(id)).Succeeded);
    }

    [SkippableFact]
    public async Task AcknowledgingSomethingThatAsksForNoneIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IDocumentService documents = Resolve<IDocumentService>(provider);

        Guid id = (await documents.CreateAsync(await DocumentAsync(
            provider, assignment: AssignmentScope.Global))).Document!.Id;

        Assert.Equal(
            DocumentOutcome.AcknowledgementNotRequired,
            (await documents.AcknowledgeAsync(id)).Outcome);
    }

    // "Fourteen outstanding" is a number; a list is something somebody can chase.
    [SkippableFact]
    public async Task TheReportNamesWhoHasNotAcknowledgedYet()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IDocumentService documents = Resolve<IDocumentService>(provider);

        Guid id = (await documents.CreateAsync(await DocumentAsync(
            provider, requiresAcknowledgement: true, assignment: AssignmentScope.Global)))
            .Document!.Id;

        await documents.AcknowledgeAsync(id);

        AcknowledgementReportDto report =
            (await documents.AcknowledgementsAsync(id, Viewer.Everything))!;

        Assert.Equal(2, report.TotalAssigned);
        Assert.Equal("Bola Okafor", Assert.Single(report.Acknowledged).EmployeeName);
        Assert.Equal("Cara Okafor", Assert.Single(report.Outstanding));
    }

    // ── reminders ───────────────────────────────────────────────────────────
    //
    // NotificationKind.AcknowledgementOutstanding existed from the day the bell was
    // built and nothing ever raised it: the report named who was outstanding and
    // chasing them was left to whoever read the screen, while the web app's Send
    // Reminder button showed a toast and sent nothing at all.

    // Who holds an unread notice about a given version.
    private async Task<List<Guid>> ChasedAsync(Guid versionId, bool unreadOnly = true)
    {
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        return await read.Notifications
            .IgnoreQueryFilters()
            .Where(notice => notice.Kind == NotificationKind.AcknowledgementOutstanding
                && notice.SubjectId == versionId
                && (!unreadOnly || notice.ReadAt == null))
            .Select(notice => notice.UserId)
            .ToListAsync();
    }

    private async Task<Guid> CurrentVersionAsync(Guid documentId)
    {
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        return await read.DocumentVersions
            .Where(version => version.DocumentId == documentId)
            .OrderByDescending(version => version.Version)
            .Select(version => version.Id)
            .FirstAsync();
    }

    private static void ActAs(ServiceProvider provider, Guid userId) =>
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            userId.ToString();

    [SkippableFact]
    public async Task AReminderRingsWhoeverHasNotAgreedYet()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid cara = await GiveAccountAsync(_colleagueId, "cara");

        IDocumentService documents = Resolve<IDocumentService>(provider);

        Guid id = (await documents.CreateAsync(await DocumentAsync(
            provider, requiresAcknowledgement: true, assignment: AssignmentScope.Global)))
            .Document!.Id;

        // Bola agrees; Cara does not.
        await documents.AcknowledgeAsync(id);

        DocumentReminderResult reminded = await documents.RemindAsync(id, Viewer.Everything);

        Assert.True(reminded.Succeeded, reminded.Outcome.ToString());
        Assert.Equal(1, reminded.Outstanding);
        Assert.Equal(1, reminded.Reminded);

        // Cara, and only Cara. Ringing somebody who has already agreed is how a panel
        // stops being read.
        Assert.Equal(cara, Assert.Single(await ChasedAsync(await CurrentVersionAsync(id))));
    }

    [SkippableFact]
    public async Task AgreeingTakesTheBellAway()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid cara = await GiveAccountAsync(_colleagueId, "cara");

        IDocumentService documents = Resolve<IDocumentService>(provider);

        Guid id = (await documents.CreateAsync(await DocumentAsync(
            provider, requiresAcknowledgement: true, assignment: AssignmentScope.Global)))
            .Document!.Id;

        await documents.RemindAsync(id, Viewer.Everything);

        Guid versionId = await CurrentVersionAsync(id);

        Assert.Contains(cara, await ChasedAsync(versionId));

        ActAs(provider, cara);

        Assert.True((await Resolve<IDocumentService>(provider).AcknowledgeAsync(id)).Succeeded);

        // Deleted, not merely read. "This needs your acknowledgement" is false the moment
        // they acknowledge.
        Assert.DoesNotContain(cara, await ChasedAsync(versionId, unreadOnly: false));
    }

    [SkippableFact]
    public async Task ASecondReminderRingsAgainRatherThanBeingSwallowed()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid cara = await GiveAccountAsync(_colleagueId, "cara");

        IDocumentService documents = Resolve<IDocumentService>(provider);

        Guid id = (await documents.CreateAsync(await DocumentAsync(
            provider, requiresAcknowledgement: true, assignment: AssignmentScope.Global)))
            .Document!.Id;

        // Bola agrees, so Cara is the only one left to chase.
        await documents.AcknowledgeAsync(id);

        await documents.RemindAsync(id, Viewer.Everything);

        Guid versionId = await CurrentVersionAsync(id);

        // Cara reads it and does nothing about it, which is exactly the person a second
        // reminder is for.
        await using (MoteeDbContext read = fixture.CreateContext(_tenantId))
        {
            await read.Notifications
                .IgnoreQueryFilters()
                .Where(notice => notice.SubjectId == versionId && notice.UserId == cara)
                .ExecuteUpdateAsync(notice => notice
                    .SetProperty(row => row.ReadAt, DateTimeOffset.UtcNow));
        }

        Assert.Empty(await ChasedAsync(versionId));

        DocumentReminderResult again = await documents.RemindAsync(id, Viewer.Everything);

        // Raising alone would do nothing: RaiseAsync is idempotent on the subject, so the
        // one person who most needs chasing would be the one person a reminder missed.
        Assert.Equal(1, again.Reminded);
        Assert.Equal(cara, Assert.Single(await ChasedAsync(versionId)));
    }

    [SkippableFact]
    public async Task ANewVersionIsANewAskEvenOfSomebodyWhoAgreedToTheLastOne()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid bola = Guid.Parse(
            provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId!);

        IDocumentService documents = Resolve<IDocumentService>(provider);

        Guid id = (await documents.CreateAsync(await DocumentAsync(
            provider, requiresAcknowledgement: true, assignment: AssignmentScope.Global)))
            .Document!.Id;

        await documents.AcknowledgeAsync(id);

        Guid first = await CurrentVersionAsync(id);

        await documents.AddVersionAsync(
            id, new AddVersionRequest { StoredFileId = await FileAsync("v2.pdf") });

        Guid second = await CurrentVersionAsync(id);

        Assert.NotEqual(first, second);

        await documents.RemindAsync(id, Viewer.Everything);

        // Keyed to the version, which is why this can ring at all: agreeing to version 1
        // is not agreeing to version 2, and a notice keyed to the document would have been
        // swallowed as a duplicate of the one nobody needed any more.
        Assert.Contains(bola, await ChasedAsync(second));
    }

    [SkippableFact]
    public async Task SomebodyWithNoLoginIsOutstandingButCannotBeRung()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IDocumentService documents = Resolve<IDocumentService>(provider);

        Guid id = (await documents.CreateAsync(await DocumentAsync(
            provider, requiresAcknowledgement: true, assignment: AssignmentScope.Global)))
            .Document!.Id;

        await documents.AcknowledgeAsync(id);

        // Cara has no account in this arrangement.
        DocumentReminderResult reminded = await documents.RemindAsync(id, Viewer.Everything);

        Assert.True(reminded.Succeeded);
        Assert.Equal(1, reminded.Outstanding);

        // Says what happened rather than claiming somebody was told who cannot be.
        Assert.Equal(0, reminded.Reminded);
    }

    [SkippableFact]
    public async Task EverybodyHavingAgreedIsNothingToDoRatherThanAFailure()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IDocumentService documents = Resolve<IDocumentService>(provider);

        Guid id = (await documents.CreateAsync(await DocumentAsync(
            provider, requiresAcknowledgement: true, assignment: AssignmentScope.Specific)))
            .Document!.Id;

        // Shared with nobody, so nobody is assigned and nobody is outstanding.
        DocumentReminderResult reminded = await documents.RemindAsync(id, Viewer.Everything);

        Assert.True(reminded.Succeeded);
        Assert.Equal(0, reminded.Outstanding);
        Assert.Equal(0, reminded.Reminded);
    }

    [SkippableFact]
    public async Task ADocumentThatAsksForNoAgreementHasNobodyToChase()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IDocumentService documents = Resolve<IDocumentService>(provider);

        Guid id = (await documents.CreateAsync(await DocumentAsync(
            provider, assignment: AssignmentScope.Global))).Document!.Id;

        Assert.Equal(
            DocumentOutcome.AcknowledgementNotRequired,
            (await documents.RemindAsync(id, Viewer.Everything)).Outcome);
    }

    [SkippableFact]
    public async Task ADocumentSomebodyCannotReadIsNotOneTheyCanChaseAbout()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IDocumentService documents = Resolve<IDocumentService>(provider);

        // Shared with named people rather than the whole company. A global document is
        // readable by everybody by design — the staff handbook is not a secret — so the
        // gate that bites is on a document somebody is not party to.
        Guid id = (await documents.CreateAsync(await DocumentAsync(
            provider, requiresAcknowledgement: true, assignment: AssignmentScope.Specific)))
            .Document!.Id;

        // Same rule as the report, for the same reason: deciding who to chase means
        // knowing who has not agreed, which names people.
        Assert.Equal(
            DocumentOutcome.NotFound,
            (await documents.RemindAsync(id, Viewer.Nobody)).Outcome);

        Assert.Equal(
            DocumentOutcome.NotFound,
            (await documents.RemindAsync(Guid.NewGuid(), Viewer.Everything)).Outcome);
    }

    // ── self-service uploads ────────────────────────────────────────────────
    //
    // The rule running through all of this: /documents/mine carries two different
    // things — what HR shared or assigned, and what the employee uploaded — and only
    // the second is theirs to move, bin or re-file. Without that, somebody could bin
    // the staff handbook off their own file or move their contract where HR cannot
    // find it.

    private async Task<Guid> UploadMineAsync(
        ServiceProvider provider,
        string name = "First aid certificate",
        Guid? folderId = null)
    {
        DocumentResult uploaded = await Resolve<IDocumentService>(provider).UploadMineAsync(
            new SelfUploadRequest
            {
                Name = name,
                FileId = await FileAsync($"{name}.pdf"),
                FolderId = folderId,
            });

        Assert.True(uploaded.Succeeded, uploaded.Outcome.ToString());

        return uploaded.Document!.Id;
    }

    [SkippableFact]
    public async Task AnUploadLandsAwaitingReviewAndNotInTheLibrary()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await UploadMineAsync(provider);

        // Theirs, and visible to them straight away.
        DocumentDto mine = Assert.Single(
            await Resolve<IDocumentService>(provider).MineAsync(),
            document => document.Id == id);

        Assert.Equal(DocumentReviewStatus.AwaitingReview, mine.ReviewStatus);
        Assert.Equal(_employeeId, mine.UploadedByEmployeeId);
        Assert.True(mine.IsMine);

        // And deliberately not in the company's filing. This is the whole point of the
        // queue: without it an employee could put anything on the record by uploading
        // it, and HR would find it already there.
        PagedResult<DocumentDto> library =
            await Resolve<IDocumentService>(provider).ListAsync(new DocumentQuery());

        Assert.DoesNotContain(library.Items, document => document.Id == id);

        // It is in the review queue instead.
        PagedResult<DocumentDto> queue =
            await Resolve<IDocumentService>(provider).ReviewsAsync(new PagedQuery());

        Assert.Equal(id, Assert.Single(queue.Items).Id);
    }

    [SkippableFact]
    public async Task AcceptingAnUploadFilesItOntoTheRecord()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await UploadMineAsync(provider);

        DocumentResult accepted = await Resolve<IDocumentService>(provider)
            .AcceptUploadAsync(id, "Checked against the original.");

        Assert.True(accepted.Succeeded, accepted.Outcome.ToString());
        Assert.Equal(DocumentReviewStatus.Accepted, accepted.Document!.ReviewStatus);

        // On their record, which is what accepting means - and still in their drawer,
        // so it is not on the company's register. A passport is filed, not published.
        Assert.Contains(
            await Resolve<IDocumentService>(provider).MineAsync(),
            document => document.Id == id
                && document.ReviewStatus == DocumentReviewStatus.Accepted);

        Assert.DoesNotContain(
            (await Resolve<IDocumentService>(provider).ListAsync(new DocumentQuery())).Items,
            document => document.Id == id);

        // Out of the queue, and on the decided pile.
        Assert.Empty((await Resolve<IDocumentService>(provider)
            .ReviewsAsync(new PagedQuery())).Items);

        Assert.Equal(
            id,
            Assert.Single((await Resolve<IDocumentService>(provider).ReviewsAsync(
                new PagedQuery(), DocumentReviewStatus.Accepted)).Items).Id);
    }

    // The register is the company's filing, and nobody's drawer is part of it.
    //
    // GET /documents is read with DirectReports scope and narrowed by nothing else, so
    // every accepted personal upload in the company was on a list any line manager
    // could open. Found by somebody testing the screens and seeing a colleague's
    // passport in Company Documents.
    [SkippableFact]
    public async Task TheCompanyRegisterNeverShowsSomebodysOwnPapers()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid passport = await UploadMineAsync(provider, name: "Passport");

        Assert.True((await Resolve<IDocumentService>(provider)
            .AcceptUploadAsync(passport, "Checked against the original.")).Succeeded);

        // A document HR filed in a company folder, for contrast: the register is not
        // empty, it just has nothing personal in it.
        Guid handbook = (await Resolve<IDocumentService>(provider)
            .CreateAsync(await DocumentAsync(provider))).Document!.Id;

        PagedResult<DocumentDto> register =
            await Resolve<IDocumentService>(provider).ListAsync(new DocumentQuery());

        Assert.Contains(register.Items, document => document.Id == handbook);
        Assert.DoesNotContain(register.Items, document => document.Id == passport);

        // The count agrees with the list - a filter that pages but does not count would
        // leave the register saying "1 of 2".
        Assert.Equal(register.Items.Count, register.TotalItems);
    }

    [SkippableFact]
    public async Task ARejectedUploadStaysVisibleToWhoeverSentIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await UploadMineAsync(provider);

        DocumentResult rejected = await Resolve<IDocumentService>(provider)
            .RejectUploadAsync(id, "The scan is unreadable — please send a clearer one.");

        Assert.True(rejected.Succeeded, rejected.Outcome.ToString());

        DocumentDto mine = Assert.Single(
            await Resolve<IDocumentService>(provider).MineAsync(),
            document => document.Id == id);

        // Still theirs to see, with the reason. Hiding it would leave them unable to
        // tell a refusal from an upload that never arrived.
        Assert.Equal(DocumentReviewStatus.Rejected, mine.ReviewStatus);
        Assert.Equal(
            "The scan is unreadable — please send a clearer one.", mine.ReviewNote);

        // Not in the library, and not back in the queue.
        Assert.DoesNotContain(
            (await Resolve<IDocumentService>(provider).ListAsync(new DocumentQuery())).Items,
            document => document.Id == id);

        Assert.Empty((await Resolve<IDocumentService>(provider)
            .ReviewsAsync(new PagedQuery())).Items);
    }

    [SkippableFact]
    public async Task RejectingWithoutAReasonIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await UploadMineAsync(provider);

        Assert.Equal(
            DocumentOutcome.ReasonRequired,
            (await Resolve<IDocumentService>(provider).RejectUploadAsync(id, "  ")).Outcome);
    }

    [SkippableFact]
    public async Task DecidingTwiceIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await UploadMineAsync(provider);

        Assert.True((await Resolve<IDocumentService>(provider).AcceptUploadAsync(id)).Succeeded);

        Assert.Equal(
            DocumentOutcome.AlreadyReviewed,
            (await Resolve<IDocumentService>(provider).AcceptUploadAsync(id)).Outcome);
    }

    // HR filing a document is not a request for permission, so there is nothing to
    // review — and a decision on one would record a sign-off nobody asked for.
    [SkippableFact]
    public async Task ADocumentHrFiledCannotBeReviewed()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        DocumentResult filed = await Resolve<IDocumentService>(provider).CreateAsync(
            new CreateDocumentRequest
            {
                Name = "Staff handbook",
                Category = DocumentCategory.Policy,
                FolderId = await AnyFolderAsync(provider),
                StoredFileId = await FileAsync(),
            });

        Assert.True(filed.Succeeded, filed.Outcome.ToString());
        Assert.Null(filed.Document!.ReviewStatus);

        Assert.Equal(
            DocumentOutcome.NotAwaitingReview,
            (await Resolve<IDocumentService>(provider)
                .AcceptUploadAsync(filed.Document.Id)).Outcome);
    }

    // ── ownership ───────────────────────────────────────────────────────────

    // The rule that matters most. An employee may bin their own upload and nothing
    // else — a document HR assigned is theirs to read, not to remove from their file.
    [SkippableFact]
    public async Task AnEmployeeCannotBinADocumentHrAssignedToThem()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        DocumentResult handbook = await Resolve<IDocumentService>(provider).CreateAsync(
            new CreateDocumentRequest
            {
                Name = "Staff handbook",
                Category = DocumentCategory.Policy,
                FolderId = await AnyFolderAsync(provider),
                StoredFileId = await FileAsync(),
                Assignment = AssignmentScope.Global,
            });

        Assert.True(handbook.Succeeded, handbook.Outcome.ToString());

        // It reaches them — that is the point of a global assignment.
        DocumentDto seen = Assert.Single(
            await Resolve<IDocumentService>(provider).MineAsync(),
            document => document.Id == handbook.Document!.Id);

        // And the response says plainly that it is not theirs to touch.
        Assert.False(seen.IsMine);

        Assert.Equal(
            DocumentOutcome.NotYours,
            (await Resolve<IDocumentService>(provider)
                .TrashMineAsync(handbook.Document!.Id)).Outcome);
    }

    [SkippableFact]
    public async Task AnEmployeeCanBinAndRestoreTheirOwnUpload()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await UploadMineAsync(provider);

        DocumentResult binned = await Resolve<IDocumentService>(provider).TrashMineAsync(id);

        Assert.True(binned.Succeeded, binned.Outcome.ToString());
        Assert.True(binned.Document!.IsTrashed);

        DocumentResult restored = await Resolve<IDocumentService>(provider)
            .RestoreMineAsync(id);

        Assert.True(restored.Succeeded, restored.Outcome.ToString());
        Assert.False(restored.Document!.IsTrashed);
    }

    // The bin needs a screen of its own. /documents/mine lists what the employee can
    // see, and a binned document is deliberately not among them — so until this read
    // existed, binning something hid it with no way back and RestoreMineAsync could not
    // be reached at all.
    [SkippableFact]
    public async Task ABinnedUploadLeavesTheDrawerAndAppearsInTheBin()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await UploadMineAsync(provider);

        Assert.Contains(
            id,
            (await Resolve<IDocumentService>(provider).MineAsync()).Select(d => d.Id));

        Assert.Empty(await Resolve<IDocumentService>(provider).MyTrashAsync());

        Assert.True((await Resolve<IDocumentService>(provider).TrashMineAsync(id)).Succeeded);

        Assert.DoesNotContain(
            id,
            (await Resolve<IDocumentService>(provider).MineAsync()).Select(d => d.Id));

        DocumentDto binned = Assert.Single(
            await Resolve<IDocumentService>(provider).MyTrashAsync());

        Assert.Equal(id, binned.Id);
        Assert.True(binned.IsTrashed);
    }

    // HR's filing is not theirs to bin, so it can never be in their bin either.
    [SkippableFact]
    public async Task TheBinHoldsOnlyTheirOwnUploads()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await UploadMineAsync(provider);

        // Act as Cara, who uploaded nothing.
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            (await GiveAccountAsync(_colleagueId, "cara")).ToString();

        Assert.Empty(await Resolve<IDocumentService>(provider).MyTrashAsync());
    }

    [SkippableFact]
    public async Task AnEmployeeCanEmptyTheirOwnBin()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await UploadMineAsync(provider);

        Assert.True((await Resolve<IDocumentService>(provider).TrashMineAsync(id)).Succeeded);

        DocumentResult deleted = await Resolve<IDocumentService>(provider).DeleteMineAsync(id);

        Assert.True(deleted.Succeeded, deleted.Outcome.ToString());
        Assert.Equal(id, deleted.Document!.Id);

        Assert.Empty(await Resolve<IDocumentService>(provider).MyTrashAsync());

        // Gone rather than hidden: a second delete finds nothing.
        Assert.Equal(
            DocumentOutcome.NotFound,
            (await Resolve<IDocumentService>(provider).DeleteMineAsync(id)).Outcome);
    }

    // The bin is the step before, deliberately: one click must not destroy a document
    // irrecoverably.
    [SkippableFact]
    public async Task AnUploadStillInTheDrawerCannotBeDeletedForGood()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await UploadMineAsync(provider);

        Assert.Equal(
            DocumentOutcome.NotTrashed,
            (await Resolve<IDocumentService>(provider).DeleteMineAsync(id)).Outcome);

        // Still there, so the refusal cost nothing.
        Assert.Contains(
            id,
            (await Resolve<IDocumentService>(provider).MineAsync()).Select(d => d.Id));
    }

    [SkippableFact]
    public async Task AnEmployeeCannotDeleteAColleaguesUpload()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await UploadMineAsync(provider);

        Assert.True((await Resolve<IDocumentService>(provider).TrashMineAsync(id)).Succeeded);

        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            (await GiveAccountAsync(_colleagueId, "cara")).ToString();

        // Not found rather than forbidden, matching the rest of self-service: telling
        // them an id exists but is none of their business is itself a fact.
        Assert.Equal(
            DocumentOutcome.NotYours,
            (await Resolve<IDocumentService>(provider).DeleteMineAsync(id)).Outcome);
    }

    [SkippableFact]
    public async Task AnEmployeeCannotTouchAColleaguesUpload()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await UploadMineAsync(provider);

        // Act as Cara, who uploaded nothing.
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            (await GiveAccountAsync(_colleagueId, "cara")).ToString();

        Assert.Equal(
            DocumentOutcome.NotYours,
            (await Resolve<IDocumentService>(provider).TrashMineAsync(id)).Outcome);

        Assert.Equal(
            DocumentOutcome.NotYours,
            (await Resolve<IDocumentService>(provider).MoveMineAsync(id, null)).Outcome);
    }

    // ── their own drawers ───────────────────────────────────────────────────

    [SkippableFact]
    public async Task AnEmployeeKeepsTheirOwnFolders()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        FolderResult made = await Resolve<IDocumentService>(provider).SaveMyFolderAsync(
            null, new MyFolderRequest { Name = "Certificates", Colour = "emerald" });

        Assert.True(made.Succeeded, made.Outcome.ToString());
        Assert.Equal("Certificates", made.Folder!.Name);
        Assert.Equal("emerald", made.Folder.Colour);
        Assert.Equal(FolderType.Personal, made.Folder.Type);

        // Their list shows theirs and nobody else's: the company's folders are a
        // separate tree, reached through the documents they have been given.
        //
        // Two of them — their drawer, created the moment anything needed one, and the
        // folder they just made inside it. The drawer is on the list because it holds
        // documents and the screen has to be able to show them.
        IReadOnlyList<FolderDto> mine =
            await Resolve<IDocumentService>(provider).MyFoldersAsync();

        Assert.Equal(2, mine.Count);

        FolderDto drawer = Assert.Single(mine, folder => folder.ParentId == null);
        FolderDto made2 = Assert.Single(mine, folder => folder.Id == made.Folder.Id);

        Assert.Equal("My documents", drawer.Name);

        // Inside the drawer, not beside it — one root per person, so "no folder
        // chosen" has exactly one meaning.
        Assert.Equal(drawer.Id, made2.ParentId);
    }

    [SkippableFact]
    public async Task AColleaguesFolderIsNotMineToRenameOrDelete()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid folderId = (await Resolve<IDocumentService>(provider).SaveMyFolderAsync(
            null, new MyFolderRequest { Name = "Certificates" })).Folder!.Id;

        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            (await GiveAccountAsync(_colleagueId, "cara")).ToString();

        // Cara has no drawer yet, so no folders at all — and certainly not Bola's.
        Assert.Empty(await Resolve<IDocumentService>(provider).MyFoldersAsync());

        Assert.Equal(
            DocumentOutcome.NotYours,
            (await Resolve<IDocumentService>(provider).SaveMyFolderAsync(
                folderId, new MyFolderRequest { Name = "Mine now" })).Outcome);

        Assert.Equal(
            DocumentOutcome.NotYours,
            await Resolve<IDocumentService>(provider).DeleteMyFolderAsync(folderId));
    }

    // Emptied first, like a company folder. Deleting a drawer of documents by accident
    // is not recoverable the way binning one document is.
    [SkippableFact]
    public async Task ADrawerWithAnythingInItCannotBeDeleted()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid folderId = (await Resolve<IDocumentService>(provider).SaveMyFolderAsync(
            null, new MyFolderRequest { Name = "Certificates" })).Folder!.Id;

        Guid id = await UploadMineAsync(provider, folderId: folderId);

        Assert.Equal(
            DocumentOutcome.FolderNotEmpty,
            await Resolve<IDocumentService>(provider).DeleteMyFolderAsync(folderId));

        // Moved out, and then it goes.
        Assert.True((await Resolve<IDocumentService>(provider)
            .MoveMineAsync(id, null)).Succeeded);

        Assert.Equal(
            DocumentOutcome.Succeeded,
            await Resolve<IDocumentService>(provider).DeleteMyFolderAsync(folderId));
    }

    [SkippableFact]
    public async Task AnUploadWithNoFolderGoesToTheirDefaultDrawer()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await UploadMineAsync(provider);

        // Created on demand. FolderType.Personal existed for exactly this and nothing
        // could reach it before.
        FolderDto drawer = Assert.Single(
            await Resolve<IDocumentService>(provider).MyFoldersAsync());

        Assert.Equal("My documents", drawer.Name);
        Assert.Equal(1, drawer.DocumentCount);
    }

    // Everybody's drawer is called "My documents" and every drawer is the root of its
    // own tree. The unique index on root names counted the company alone, so the first
    // person to upload anything got a drawer and the second was refused by the database
    // with a duplicate key - a 500 on an ordinary upload, for everyone but one person
    // per company. Not caught before because every drawer test had one person in it.
    [SkippableFact]
    public async Task EveryoneGetsTheirOwnDrawerNotJustTheFirstPerson()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await UploadMineAsync(provider);

        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            (await GiveAccountAsync(_colleagueId, "cara")).ToString();

        await UploadMineAsync(provider, name: "Driving licence");

        FolderDto hers = Assert.Single(
            await Resolve<IDocumentService>(provider).MyFoldersAsync());

        Assert.Equal("My documents", hers.Name);
        Assert.Equal(1, hers.DocumentCount);

        // Hers, not a second look at his: two drawers of the same name, one each.
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        List<DocumentFolder> drawers = await read.DocumentFolders
            .AsNoTracking()
            .Where(folder => folder.ParentId == null && folder.OwnerEmployeeId != null)
            .ToListAsync();

        Assert.Equal(2, drawers.Count);
        Assert.All(drawers, folder => Assert.Equal("My documents", folder.Name));
        Assert.Contains(drawers, folder => folder.OwnerEmployeeId == _employeeId);
        Assert.Contains(drawers, folder => folder.OwnerEmployeeId == _colleagueId);
    }

    // The company's side of the same rule, which the fix must not loosen: one root of a
    // given name per company, however many drawers sit beside it.
    [SkippableFact]
    public async Task TheCompanyStillHasOneRootOfAGivenName()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            DocumentOutcome.DuplicateFolderName,
            (await Resolve<IDocumentService>(provider).CreateFolderAsync(
                new FolderRequest { Name = "Company Documents" })).Outcome);

        // And a company folder may be called what somebody's drawer is called, because
        // nobody ever sees both lists at once.
        await UploadMineAsync(provider);

        Assert.True((await Resolve<IDocumentService>(provider).CreateFolderAsync(
            new FolderRequest { Name = "My documents" })).Succeeded);
    }

    [SkippableFact]
    public async Task TwoDrawersCannotShareAName()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.True((await Resolve<IDocumentService>(provider).SaveMyFolderAsync(
            null, new MyFolderRequest { Name = "Certificates" })).Succeeded);

        Assert.Equal(
            DocumentOutcome.DuplicateFolderName,
            (await Resolve<IDocumentService>(provider).SaveMyFolderAsync(
                null, new MyFolderRequest { Name = "Certificates" })).Outcome);
    }

    // The owner permanently has no employee record — they run the company's account
    // rather than working there, so they have no drawer of their own.
    [SkippableFact]
    public async Task AnAccountWithNoEmployeeRecordHasNoDrawer()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid ownerUserId;

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            // The account that belongs here and answers to no employee record: the
            // owner. Asked of the membership, which is where both halves of that
            // sentence live now.
            ownerUserId = await seed.TenantMemberships
                .Where(membership => membership.TenantId == _tenantId
                    && membership.EmployeeId == null)
                .Select(membership => membership.UserId)
                .FirstAsync();
        }

        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            ownerUserId.ToString();

        Assert.Empty(await Resolve<IDocumentService>(provider).MyFoldersAsync());

        Assert.Equal(
            DocumentOutcome.NoEmployeeRecord,
            (await Resolve<IDocumentService>(provider).SaveMyFolderAsync(
                null, new MyFolderRequest { Name = "Mine" })).Outcome);
    }

    // ── one person's file, read by somebody else ────────────────────────────
    //
    // The same four routes as MineAsync, asked about a named person instead of the
    // caller. HR opening a profile could not answer "what is on this person's file"
    // without being that person: the library filter has no employee id to give it,
    // because a document has no employee column — who it reaches is a matter of global
    // assignment, a share row, a department, or who uploaded it, and only the service
    // resolving all four can say.

    [SkippableFact]
    public async Task OnePersonsFileHoldsWhateverReachesThem()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IDocumentService documents = Resolve<IDocumentService>(provider);

        Guid global = (await documents.CreateAsync(
            await DocumentAsync(provider, assignment: AssignmentScope.Global))).Document!.Id;

        Guid shared = (await documents.CreateAsync(await DocumentAsync(provider))).Document!.Id;

        await documents.ShareAsync(shared, new ShareDocumentRequest
        {
            EmployeeId = _employeeId,
            Permission = DocumentPermission.Download,
        });

        Guid uploaded = await UploadMineAsync(provider);

        IReadOnlyList<DocumentDto> theirs =
            (await documents.ForEmployeeAsync(Viewer.Everything, _employeeId))!;

        Guid[] expected = [.. new[] { global, shared, uploaded }.Order()];
        Guid[] onFile = [.. theirs.Select(document => document.Id).Order()];

        Assert.Equal(expected, onFile);
    }

    // The same answer either way round, because it is the same resolution — if these
    // two could diverge, HR and the employee would be looking at different files.
    [SkippableFact]
    public async Task ItIsTheSameListThePersonSeesThemselves()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IDocumentService documents = Resolve<IDocumentService>(provider);

        await documents.CreateAsync(
            await DocumentAsync(provider, assignment: AssignmentScope.Global));

        await UploadMineAsync(provider);

        Guid[] mine = [.. (await documents.MineAsync()).Select(document => document.Id)];

        Guid[] asked =
        [
            .. (await documents.ForEmployeeAsync(Viewer.Everything, _employeeId))!
                .Select(document => document.Id),
        ];

        Assert.Equal(mine, asked);
    }

    // A document assigned to Sales is on Cara's file and not on Bola's. The department
    // route is the one that cannot be asked in SQL, so it is the one most likely to be
    // quietly dropped.
    [SkippableFact]
    public async Task TheDepartmentRouteIsResolvedForTheNamedPersonsDepartment()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IDocumentService documents = Resolve<IDocumentService>(provider);

        await documents.CreateAsync(
            (await DocumentAsync(provider, assignment: AssignmentScope.Department)) with
            {
                AssignedDepartmentIds = [_otherDepartmentId],
            });

        Assert.Empty((await documents.ForEmployeeAsync(Viewer.Everything, _employeeId))!);
        Assert.Single((await documents.ForEmployeeAsync(Viewer.Everything, _colleagueId))!);
    }

    // Narrowed by reach like every other by-id read, and null rather than empty so the
    // endpoint can answer not found: "reachable, nothing on file" and "none of your
    // business" must not read the same.
    [SkippableFact]
    public async Task AColleaguesFileIsOutOfReach()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IDocumentService documents = Resolve<IDocumentService>(provider);

        Assert.Null(await documents.ForEmployeeAsync(
            Viewer.Themselves(_employeeId), _colleagueId));

        Assert.NotNull(await documents.ForEmployeeAsync(
            Viewer.Themselves(_employeeId), _employeeId));
    }
}
