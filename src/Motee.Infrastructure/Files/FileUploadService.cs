using Microsoft.EntityFrameworkCore;
using Motee.Application.Auth;
using Motee.Application.Authorization;
using Motee.Application.Common;
using Motee.Application.Exports;
using Motee.Application.Files;
using Motee.Application.Tenancy;
using Motee.Domain.Authorization;
using Motee.Domain.Documents;
using Motee.Domain.Files;
using Motee.Infrastructure.Authorization;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Files;

internal sealed class FileUploadService(
    MoteeDbContext dbContext,
    IFileStorage storage,
    IRequestContext requestContext,
    ICurrentTenant currentTenant,
    EmployeeReach reach,
    IUserPermissions userPermissions,
    IDataScopeResolver scopeResolver,
    TimeProvider timeProvider) : IFileUploadService
{
    // Enough to identify every format the policy checks.
    private const int SignatureBytes = 16;

    // The module governing the records these files hang off.
    private const string EmployeesModule = "organization.employees";

    // And the one governing candidates, who are not employees and never will be until
    // somebody is hired.
    private const string RecruitmentModule = "talent.recruitment";

    public async Task<FileUploadResult> UploadAsync(
        FileUpload upload,
        CancellationToken cancellationToken = default)
    {
        FileRejection rejection = FilePolicy.Check(upload.Purpose, upload.ContentType, upload.SizeBytes);

        if (rejection != FileRejection.None)
        {
            return FileUploadResult.Failed(rejection);
        }

        // Read the head before anything is written, so bytes that contradict the
        // declared type never reach storage.
        (byte[] head, Stream content) = await PeekAsync(upload.Content, cancellationToken);

        if (!FilePolicy.MatchesSignature(upload.ContentType, head))
        {
            return FileUploadResult.Failed(FileRejection.ContentDoesNotMatchType);
        }

        Guid id = Guid.NewGuid();

        // The key needs the tenant before the row is saved, so it is read here rather
        // than waiting for the context to stamp it.
        if (currentTenant.TenantId is not Guid tenantId)
        {
            return FileUploadResult.Failed(FileRejection.NoTenant);
        }

        // The stored name is generated. A filename like ../../etc/passwd, or one
        // ending .html that a browser would render, cannot influence the path.
        string extension = SafeExtension(upload.FileName);
        string key = $"{tenantId:N}/{Folder(upload.Purpose)}/{id:N}{extension}";

        await storage.SaveAsync(key, content, upload.ContentType, cancellationToken);

        StoredFile file = new()
        {
            Id = id,
            Purpose = upload.Purpose,
            OwnerId = upload.OwnerId,
            FileName = Path.GetFileName(upload.FileName),
            ContentType = upload.ContentType,
            SizeBytes = upload.SizeBytes,
            StorageKey = key,
            UploadedByUserId = Guid.TryParse(requestContext.UserId, out Guid userId) ? userId : null,
            UploadedAt = timeProvider.GetUtcNow(),
        };

        dbContext.StoredFiles.Add(file);
        await dbContext.SaveChangesAsync(cancellationToken);

        return FileUploadResult.Ok(ToDto(file));
    }

    public async Task<StoredFileDto?> GetAsync(
        Guid id,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        StoredFile? file = await dbContext.StoredFiles
            .AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);

        return file is null || !await ReadableAsync(file, viewer, cancellationToken)
            ? null
            : ToDto(file);
    }

    // Whether this caller may read this file. Null rather than a refusal at the edges,
    // so a file they cannot see is indistinguishable from one that is not there —
    // telling somebody a colleague's passport exists is itself a disclosure.
    private async Task<bool> ReadableAsync(
        StoredFile file,
        Viewer viewer,
        CancellationToken cancellationToken)
    {
        // A caller that has already narrowed by its own rules — the projects module
        // resolved the document through the caller's projects, the ER module through
        // its cases. Checking again here would mean this class knowing every module's
        // rule, which is the duplication EmployeeReach exists to avoid.
        if (viewer.ReachesEveryone)
        {
            return true;
        }

        // The uploader, which is what keeps the two-step upload working: one call stores
        // the file and the next files it against a record, and in between nothing
        // references it at all.
        if (file.UploadedByUserId is Guid uploader
            && Guid.TryParse(requestContext.UserId, out Guid caller)
            && uploader == caller)
        {
            return true;
        }

        // A face in a staff list. Every directory row renders one, so refusing these
        // would break the lists while protecting nothing. The purpose is chosen by
        // whoever uploaded the file, which only ever widens their own reach.
        if (file.Purpose == FilePurpose.EmployeeAvatar)
        {
            return true;
        }

        // A file from the hiring process, which has no employee behind it at all: a
        // candidate is not staff. Every read here resolved through EmployeeBehindAsync,
        // so a CV came back as "not found" to the whole hiring team, and an applicant
        // uploads theirs from the careers link with no account for the uploader rule to
        // fall back on. Nobody could open it.
        if (await PartOfHiringAsync(file, cancellationToken))
        {
            return await HoldsAsync(RecruitmentModule, cancellationToken);
        }

        // A document the company handed them, which is the filing cabinet's own reach:
        // global, shared by name, or assigned to their department. None of that is
        // visible to the employee-behind rule below - a staff handbook has no employee
        // behind it at all, and a document shared with a colleague is filed against
        // somebody else - so every share listed on /documents/mine and then 404ed on
        // download.
        if (await SharedDocumentAsync(file, viewer, cancellationToken))
        {
            return true;
        }

        // Anything else has to belong to an employee this caller can already see.
        // Nothing at the other end — an approval attachment, a project document, a file
        // uploaded by somebody else and never filed — is refused here and reached
        // through the module that owns it, which checks that module's permission.
        if (await EmployeeBehindAsync(file, cancellationToken) is not Guid employee)
        {
            return false;
        }

        // Their own record, which needs no level: the same floor that lets somebody read
        // their own profile.
        if (viewer.EmployeeId == employee)
        {
            return true;
        }

        return await reach.ReachesAsync(
            Viewer.Of(await EmployeesReachAsync(viewer, cancellationToken), viewer.EmployeeId),
            employee,
            cancellationToken);
    }

    // Whether this file belongs to the hiring process.
    //
    // Two purposes answer for themselves. Both are declared by the anonymous routes that
    // store them and exist for nothing else: CandidateDocument is what the careers form
    // accepts — a CV, a cover letter, a file answering a form question — and
    // OfferSignature is what the token-only signing link stores. Reading the purpose is
    // no weaker than reading a reference, because the purpose decides what FilePolicy
    // allowed through the door in the first place.
    //
    // The rest have to be asked for by reference. An offer letter a colleague attaches
    // carries an ordinary document purpose, and the countersigned copy is generated
    // rather than uploaded, so only the column pointing at them says what they are.
    private async Task<bool> PartOfHiringAsync(
        StoredFile file,
        CancellationToken cancellationToken) =>
        file.Purpose is FilePurpose.CandidateDocument or FilePurpose.OfferSignature
        || await dbContext.CandidateOffers
            .AsNoTracking()
            .AnyAsync(offer => offer.AttachmentFileId == file.Id, cancellationToken)
        || await dbContext.OfferSignatures
            .AsNoTracking()
            .AnyAsync(
                signature => signature.SignatureFileId == file.Id
                    || signature.SignedFileId == file.Id,
                cancellationToken);

    // Whether this caller holds a module at all, with no scope to narrow by.
    //
    // Candidates are why this is separate from EmployeesReachAsync. A scope cuts a list
    // of employees, and a candidate is not one — no department, no manager, no branch —
    // so Team and Department have nothing to mean here. The record's own routes say the
    // same: GET /candidates carries the module and no scope floor, so a file follows the
    // record rather than inventing a second rule for the attachment, which is how the
    // list and the read came to disagree once already.
    //
    // Gated on the module rather than allowed outright because a CV is somebody's
    // personal data, and their not working here is no reason to show it to everybody who
    // does. talent.recruitment is not in SelfServicePolicy, so holding it is always a
    // deliberate access level.
    private async Task<bool> HoldsAsync(string module, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(requestContext.UserId, out Guid userId))
        {
            return false;
        }

        ResolvedPermissions held = await userPermissions.ForAsync(userId, cancellationToken);

        return held.IsOwner
            || AccessDecision.Resolve(held.Permissions, module, PermissionAction.View).Kind
                != DataScopeKind.None;
    }

    // What the employees module grants this caller.
    //
    // Resolved here rather than taken from the viewer, because these endpoints carry no
    // [RequiresPermission] — files are logos and attachments as well as personal
    // documents, so there is no single module to put on them. With nothing to resolve it,
    // GrantedScope() is DataScope.Nothing, and reading the viewer's scope would refuse
    // every HR admin fetching a document they are plainly entitled to.
    //
    // The module asked for is the one that governs the records these files hang off: an
    // onboarding document, a change request, a certification. Somebody who may read an
    // employee may read what is filed against them.
    private async Task<DataScope> EmployeesReachAsync(
        Viewer viewer,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(requestContext.UserId, out Guid userId))
        {
            return DataScope.Nothing;
        }

        ResolvedPermissions held = await userPermissions.ForAsync(userId, cancellationToken);

        // The owner bypasses the check rather than holding a level, exactly as the
        // permission handler has it.
        DataScope granted = held.IsOwner
            ? DataScope.Everything
            : AccessDecision.Resolve(held.Permissions, EmployeesModule, PermissionAction.View);

        // Self-relative scopes mean nothing to a query, so they are named first.
        return await scopeResolver.ResolveAsync(granted, viewer.EmployeeId, cancellationToken);
    }

    // Whose record this file hangs off, through whichever table references it. Asked in
    // order and short-circuiting, so the common case — a document filed during
    // onboarding — costs one query and the rest are never run.
    // Whether this file is the bytes of a document whose audience includes the caller.
    //
    // Mirrors DocumentService.MineAsync deliberately rather than calling into it: that
    // method projects a page of DTOs, and this one needs a yes or no about one file.
    // The two answer the same question and must not drift — a document that lists for
    // somebody has to open for them.
    private async Task<bool> SharedDocumentAsync(
        StoredFile file,
        Viewer viewer,
        CancellationToken cancellationToken)
    {
        if (viewer.EmployeeId is not Guid employeeId)
        {
            return false;
        }

        // Every version's bytes, not only the current one: an acknowledgement is against
        // the version somebody read, so an older file stays openable to its audience.
        List<Guid> documentIds = await dbContext.DocumentVersions
            .AsNoTracking()
            .Where(version => version.StoredFileId == file.Id)
            .Select(version => version.DocumentId)
            .ToListAsync(cancellationToken);

        if (documentIds.Count == 0)
        {
            return false;
        }

        // Trashed and archived are out. A document withdrawn from circulation stops
        // listing, and it has to stop opening with it.
        List<HrDocument> documents = await dbContext.HrDocuments
            .AsNoTracking()
            .Where(document => documentIds.Contains(document.Id)
                && document.TrashedAt == null
                && !document.IsArchived)
            .ToListAsync(cancellationToken);

        if (documents.Count == 0)
        {
            return false;
        }

        if (documents.Exists(document => document.Assignment == AssignmentScope.Global))
        {
            return true;
        }

        if (await dbContext.DocumentShares.AnyAsync(
                share => documentIds.Contains(share.DocumentId)
                    && share.EmployeeId == employeeId,
                cancellationToken))
        {
            return true;
        }

        // AssignedDepartmentIds is jsonb behind a value converter, so Contains over it is
        // opaque to the translator — matched in memory, as MineAsync does for the same
        // reason. The rows are already narrowed to this one file.
        Guid? departmentId = await dbContext.Employees
            .AsNoTracking()
            .Where(employee => employee.Id == employeeId)
            .Select(employee => employee.DepartmentId)
            .FirstOrDefaultAsync(cancellationToken);

        return departmentId is Guid department
            && documents.Exists(document =>
                document.Assignment == AssignmentScope.Department
                && document.AssignedDepartmentIds.Contains(department));
    }

    private async Task<Guid?> EmployeeBehindAsync(
        StoredFile file,
        CancellationToken cancellationToken) =>
        OwnedByEmployee(file)
        ?? await FiledOnJoiningAsync(file.Id, cancellationToken)
        ?? await AttachedToAChangeRequestAsync(file.Id, cancellationToken)
        ?? await EvidenceForACertificationAsync(file.Id, cancellationToken)
        ?? await SomebodysPhotoAsync(file.Id, cancellationToken);

    // The owner column, for the purposes where it names a person.
    //
    // Asked first, and not optional: a document filed through the Employee Documents
    // panel is referenced by no other table. That panel uploads with the employee as
    // owner and lists them back by owner, so for those files this is the only link to
    // anybody — and reading only the referencing tables made every one of them
    // unreachable except by whoever uploaded it, the employee included.
    //
    // Trusted exactly as far as ListAsync already trusts it. A caller chooses the owner
    // on upload, so the worst they can do is widen who sees a file they are putting
    // there themselves; it cannot narrow or expose anybody else's.
    private static Guid? OwnedByEmployee(StoredFile file) =>
        file.Purpose is FilePurpose.EmployeeDocument or FilePurpose.EmployeeAvatar
            ? file.OwnerId
            : null;

    private Task<Guid?> FiledOnJoiningAsync(Guid fileId, CancellationToken cancellationToken) =>
        dbContext.JoinerDocuments
            .AsNoTracking()
            .Where(document => document.FileId == fileId)
            .Join(
                dbContext.OnboardingRecords.AsNoTracking(),
                document => document.OnboardingRecordId,
                record => record.Id,
                (_, record) => (Guid?)record.EmployeeId)
            .FirstOrDefaultAsync(cancellationToken);

    private Task<Guid?> AttachedToAChangeRequestAsync(
        Guid fileId,
        CancellationToken cancellationToken) =>
        dbContext.EmployeeChangeRequests
            .AsNoTracking()
            .Where(request => request.FileId == fileId)
            .Select(request => (Guid?)request.EmployeeId)
            .FirstOrDefaultAsync(cancellationToken);

    private Task<Guid?> EvidenceForACertificationAsync(
        Guid fileId,
        CancellationToken cancellationToken) =>
        dbContext.Certifications
            .AsNoTracking()
            .Where(record => record.StoredFileId == fileId)
            .Select(record => (Guid?)record.EmployeeId)
            .FirstOrDefaultAsync(cancellationToken);

    private Task<Guid?> SomebodysPhotoAsync(Guid fileId, CancellationToken cancellationToken) =>
        dbContext.Employees
            .AsNoTracking()
            .Where(employee => employee.AvatarFileId == fileId)
            .Select(employee => (Guid?)employee.Id)
            .FirstOrDefaultAsync(cancellationToken);

    public async Task<IReadOnlyList<StoredFileDto>> ListAsync(
        FilePurpose purpose,
        Guid? ownerId,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        IQueryable<StoredFile> candidates = dbContext.StoredFiles
            .AsNoTracking()
            .Where(file => file.Purpose == purpose
                && (ownerId == null || file.OwnerId == ownerId));

        IQueryable<StoredFile> allowed = await Narrow(
            candidates, purpose, viewer, cancellationToken);

        return await allowed
            .OrderByDescending(file => file.UploadedAt)
            .Select(file => new StoredFileDto
            {
                Id = file.Id,
                Purpose = file.Purpose,
                OwnerId = file.OwnerId,
                FileName = file.FileName,
                ContentType = file.ContentType,
                SizeBytes = file.SizeBytes,
                UploadedAt = file.UploadedAt,
                UploadedByUserId = file.UploadedByUserId,
            })
            .ToListAsync(cancellationToken);
    }

    // The same rule ReadableAsync applies to one file, written as a query so a
    // list does not cost one round trip per row.
    //
    // Deliberately a mirror of that method and nothing cleverer. Where the two
    // could disagree they are two rules, and whichever is looser is the one
    // that decides what leaks — so each branch here names the branch of
    // ReadableAsync it answers to.
    private async Task<IQueryable<StoredFile>> Narrow(
        IQueryable<StoredFile> files,
        FilePurpose purpose,
        Viewer viewer,
        CancellationToken cancellationToken)
    {
        // A caller that has already narrowed by its own module's rules.
        if (viewer.ReachesEveryone)
        {
            return files;
        }

        Guid? caller = Guid.TryParse(requestContext.UserId, out Guid userId)
            ? userId
            : null;

        // A face in a staff list. Refusing these would break every directory
        // row while protecting nothing.
        if (purpose == FilePurpose.EmployeeAvatar)
        {
            return files;
        }

        // The hiring branch of ReadableAsync. Asked by purpose alone, which is all a
        // list has: the two reference columns name one file each, and a list cannot ask
        // about files it has not selected yet. That makes this narrower than the read
        // rather than looser — an attached offer letter is listed by its own purpose and
        // opened by id — which is the direction the two are allowed to differ in.
        if (purpose is FilePurpose.CandidateDocument or FilePurpose.OfferSignature
            && await HoldsAsync(RecruitmentModule, cancellationToken))
        {
            return files;
        }

        // Only the purposes where the owner column names a person can be
        // narrowed by it. Everything else — a logo, an approval attachment, a
        // file uploaded and never filed — has nobody behind it, so
        // ReadableAsync allows it to the uploader alone and sends the rest
        // through the module that owns the record.
        if (purpose != FilePurpose.EmployeeDocument)
        {
            return files.Where(file =>
                caller != null && file.UploadedByUserId == caller);
        }

        IQueryable<Guid> reachable = reach.IdsOf(
            Viewer.Of(await EmployeesReachAsync(viewer, cancellationToken), viewer.EmployeeId));

        Guid? self = viewer.EmployeeId;

        return files.Where(file =>
            (caller != null && file.UploadedByUserId == caller)
            || (file.OwnerId != null
                && (file.OwnerId == self || reachable.Contains(file.OwnerId.Value))));
    }


    public async Task<FileContent?> OpenAsync(
        Guid id,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        // Tenant-filtered, so another company's file id is simply not here. Which is
        // necessary and was never sufficient — see ReadableAsync for the colleague.
        StoredFile? file = await dbContext.StoredFiles
            .AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);

        if (file is null || !await ReadableAsync(file, viewer, cancellationToken))
        {
            return null;
        }

        Stream? content = await storage.OpenReadAsync(file.StorageKey, cancellationToken);

        return content is null
            ? null
            : new FileContent
            {
                Content = content,
                FileName = file.FileName,
                ContentType = file.ContentType,
            };
    }

    public async Task<bool> DeleteAsync(
        Guid id,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        StoredFile? file = await dbContext.StoredFiles
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);

        if (file is null)
        {
            return false;
        }

        // Stricter than the reads, because this one does not come back.
        //
        // Not ReadableAsync: that lets an employee read what is filed against
        // them, and the same rule here would let somebody delete their own
        // disciplinary letter. Whoever uploaded it may take it back — the
        // two-step upload leaves a file referenced by nothing in between — and
        // a caller who reaches everybody may remove one. Anybody else goes
        // through the module that owns the record.
        bool uploader = file.UploadedByUserId is Guid author
            && Guid.TryParse(requestContext.UserId, out Guid caller)
            && author == caller;

        if (!viewer.ReachesEveryone && !uploader)
        {
            return false;
        }

        // The row goes first. An orphaned object costs storage; a row pointing at a
        // deleted object is a broken download.
        dbContext.StoredFiles.Remove(file);
        await dbContext.SaveChangesAsync(cancellationToken);

        await storage.DeleteAsync(file.StorageKey, cancellationToken);

        return true;
    }

    // The first bytes, and a stream still positioned at zero for the upload.
    //
    // A seekable source is read and rewound rather than copied. It used to be copied
    // unconditionally, which held the whole file in memory to look at sixteen bytes of
    // it — a 20MB document, the largest the policy allows, meant 20MB of heap for every
    // upload in flight. A request body is seekable, so the common path now allocates
    // the head and nothing else.
    //
    // The copy remains for a source that cannot seek, because two things need the start
    // of the stream: the signature check here, and the SDK, which rewinds to sign and
    // again on any retry.
    private static async Task<(byte[] Head, Stream Content)> PeekAsync(
        Stream content,
        CancellationToken cancellationToken)
    {
        if (content.CanSeek)
        {
            byte[] head = await ReadHeadAsync(content, cancellationToken);
            content.Position = 0;

            return (head, content);
        }

        MemoryStream buffered = new();
        await content.CopyToAsync(buffered, cancellationToken);
        buffered.Position = 0;

        byte[] bufferedHead = await ReadHeadAsync(buffered, cancellationToken);
        buffered.Position = 0;

        return (bufferedHead, buffered);
    }

    // ReadAtLeastAsync rather than ReadAsync: a single read is allowed to return fewer
    // bytes than asked for, and a short read here would be a signature that does not
    // match a file which is perfectly valid. throwOnEndOfStream is off because a file
    // smaller than the signature is a rejection to report, not an exception.
    private static async Task<byte[]> ReadHeadAsync(
        Stream content,
        CancellationToken cancellationToken)
    {
        byte[] head = new byte[SignatureBytes];

        int read = await content.ReadAtLeastAsync(
            head, SignatureBytes, throwOnEndOfStream: false, cancellationToken);

        return read == SignatureBytes ? head : head[..read];
    }

    private static string Folder(FilePurpose purpose) => purpose switch
    {
        FilePurpose.CompanyLogo => "logos",
        FilePurpose.EmployeeAvatar => "avatars",
        FilePurpose.EmployeeDocument => "documents",
        FilePurpose.Export => "exports",
        _ => "other",
    };

    // Only a short alphanumeric extension survives, so nothing in the caller's name
    // reaches the key.
    private static string SafeExtension(string fileName)
    {
        string extension = Path.GetExtension(fileName);

        return extension.Length is > 1 and <= 10 && extension[1..].All(char.IsLetterOrDigit)
            ? extension.ToLowerInvariant()
            : string.Empty;
    }

    private static StoredFileDto ToDto(StoredFile file) => new()
    {
        Id = file.Id,
        Purpose = file.Purpose,
        OwnerId = file.OwnerId,
        FileName = file.FileName,
        ContentType = file.ContentType,
        SizeBytes = file.SizeBytes,
        UploadedAt = file.UploadedAt,
        UploadedByUserId = file.UploadedByUserId,
    };
}
