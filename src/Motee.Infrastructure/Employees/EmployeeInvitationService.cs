using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Motee.Application.Auth;
using Motee.Application.Common;
using Motee.Application.Employees;
using Motee.Application.Tenancy;
using Motee.Application.Files;
using Motee.Application.Notifications;
using Motee.Domain.Auth;
using Motee.Domain.Authorization;
using Motee.Domain.Documents;
using Motee.Domain.Employees;
using Motee.Domain.Files;
using Motee.Domain.Identity;
using Motee.Domain.Onboarding;
using Motee.Infrastructure.Common;
using Motee.Infrastructure.Identity;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Employees;

internal sealed class EmployeeInvitationService(
    MoteeDbContext dbContext,
    IEmployeeService employees,
    Application.Onboarding.IOnboardingService onboarding,
    Application.Onboarding.IJoinerPackService pack,
    UserManager<ApplicationUser> userManager,
    ISessionIssuer sessionIssuer,
    IEmailDispatcher emailDispatcher,
    AppLinks links,
    IFileUploadService files,
    IOtpService otp,
    IRequestContext requestContext,
    ICurrentTenant currentTenant,
    Application.Compensation.ICompensationService compensation,
    TimeProvider timeProvider) : IEmployeeInvitationService
{
    private const int TokenBytes = 32;

    public async Task<InviteResult> InviteAsync(
        InviteRequest request,
        CancellationToken cancellationToken = default)
    {
        // Before the employee is created, so a level that cannot be granted costs
        // nothing. Checking after would leave a half-done invitation behind on a
        // mistake the owner could fix in one click.
        if (request.AccessLevelId is Guid level
            && !await AssignableAsync(level, cancellationToken))
        {
            return InviteResult.Failed(EmployeeOutcome.UnknownAccessLevel);
        }

        // Whether the address is on Motee already. Looked up once here and used for two
        // different things, which are worth keeping apart.
        //
        // Belonging to *this* company is a refusal, and it is taken before the employee
        // record is written. The owner is the case that reaches it — they hold no
        // employee record, so the duplicate-email check inside CreateAsync does not see
        // them, and inviting your own address would otherwise create a record and then
        // refuse at the far end. A saved record followed by a refusal is precisely the
        // failure this migration exists to remove.
        ApplicationUser? existing = await userManager.FindByEmailAsync(request.Email);

        if (existing is not null
            && currentTenant.TenantId is Guid here
            && await BelongsAsync(existing.Id, here, cancellationToken))
        {
            return InviteResult.Failed(EmployeeOutcome.DuplicateEmail);
        }

        // Everything below commits together or not at all.
        //
        // Six separate saves used to run here — the employee, their opening salary, the
        // pay history row, the filed documents and the join token — and a failure in any
        // of them left the earlier ones in the database. The symptom was a 500 on
        // sending a hire to onboarding, followed for ever after by "could not create
        // their employee record": the record was already there, created by the call that
        // failed, and nothing could get past it.
        //
        // Opened only when nobody above us has one. SendToOnboardingAsync wraps this
        // call and its own candidate update in a transaction of its own, and a second
        // Begin on the same connection is refused.
        bool ours = dbContext.Database.CurrentTransaction is null;

        IDbContextTransaction? transaction = ours
            ? await dbContext.Database.BeginTransactionAsync(cancellationToken)
            : null;

        try
        {
            InviteResult result = await WriteAsync(request, existing, cancellationToken);

            if (!result.Succeeded && transaction is not null)
            {
                // A refusal is not an exception, and the rows written before it are
                // still rows. CreateAsync refusing a duplicate email after the access
                // level check passed is the ordinary case.
                await transaction.RollbackAsync(cancellationToken);

                return result;
            }

            if (transaction is not null)
            {
                await transaction.CommitAsync(cancellationToken);
            }

            return result;
        }
        finally
        {
            if (transaction is not null)
            {
                await transaction.DisposeAsync();
            }
        }
    }

    private async Task<InviteResult> WriteAsync(
        InviteRequest request,
        ApplicationUser? existing,
        CancellationToken cancellationToken)
    {
        // The employee record exists immediately so the person appears in the
        // pipeline as Pending, whether or not they ever open the link.
        EmployeeResult created = await employees.CreateAsync(
            new EmployeeRequest
            {
                FirstName = request.FirstName,
                MiddleName = request.MiddleName,
                LastName = request.LastName,
                Email = request.Email,

                // Empty only when nobody knows it. A hired candidate gave a
                // number on their application and it used to be dropped here,
                // so HR asked them for it again in week one.
                Phone = request.Phone ?? string.Empty,

                JobTitle = request.JobTitle,
                DepartmentId = request.DepartmentId,
                EmploymentType = request.EmploymentType,
                ManagerId = request.ManagerId,
                StartDate = request.StartDate,
                WorkLocation = request.WorkLocation,
                Status = EmployeeStatus.Pending,
            },
            OnboardingMethod.Invite,
            cancellationToken);

        if (!created.Succeeded)
        {
            return InviteResult.Failed(created.Outcome);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        // The opening salary and the work address, where recruitment knew them.
        //
        // Written here rather than through EmployeeRequest because neither is a
        // thing the employee form asks for: they come from an accepted offer,
        // and adding them to the form's own request would offer HR a salary box
        // on a screen that has nothing to do with pay.
        if (request.StartingSalary is not null || request.WorkEmail is not null)
        {
            Employee? employee = await dbContext.Employees
                .FirstOrDefaultAsync(
                    found => found.Id == created.Employee!.Id, cancellationToken);

            if (employee is not null)
            {
                employee.StartingSalary = request.StartingSalary;
                employee.StartingSalaryCurrency = request.Currency;
                employee.WorkEmail = request.WorkEmail ?? employee.WorkEmail;

                await dbContext.SaveChangesAsync(cancellationToken);
            }
        }

        // And as the first entry in their pay history, which is what anything actually
        // reads. The column above stays written — it is on every existing row and this
        // is not the place to migrate it — but it has no period beside it and nothing
        // has ever read it back.
        if (request.StartingSalary is decimal opening)
        {
            await compensation.RecordStartingAsync(
                created.Employee!.Id,
                opening,
                request.Currency,
                request.SalaryPeriod,
                request.StartDate ?? DateOnly.FromDateTime(now.UtcDateTime),
                cancellationToken);
        }

        await FileDocumentsAsync(created.Employee!.Id, request.Documents, now, cancellationToken);

        // The other use: an account at another company is no reason to refuse, and
        // only changes what the email asks for. They join with the password they have.
        string token = await IssueTokenAsync(
            created.Employee!.Id,
            created.Employee.Email,
            InvitationPurpose.Onboarding,
            now,
            cancellationToken,
            request.AccessLevelId,
            existing is not null);

        return new InviteResult
        {
            Outcome = EmployeeOutcome.Succeeded,
            Employee = created.Employee,
            Token = token,
            ExpiresAt = InvitationPolicy.ExpiresAt(now),
        };
    }

    public async Task<IssueInviteResult> IssueAsync(
        Guid employeeId,
        CancellationToken cancellationToken = default)
    {
        Employee? employee = await dbContext.Employees
            .FirstOrDefaultAsync(candidate => candidate.Id == employeeId, cancellationToken);

        if (employee is null)
        {
            return IssueInviteResult.Failed(IssueInviteOutcome.EmployeeNotFound);
        }

        // Inviting a leaver back in is a mistake, not a convenience.
        if (employee.Status is EmployeeStatus.Offboarding
            or EmployeeStatus.Inactive
            or EmployeeStatus.Deleted)
        {
            return IssueInviteResult.Failed(IssueInviteOutcome.EmployeeNotJoinable);
        }

        // Belonging to this company already is the one case with nothing to accept.
        //
        // It used to be asked as "does an account exist anywhere", which was the same
        // question while a user row named its one company and is the wrong one now: an
        // address on Motee at another company has a membership to gain here, and
        // refusing it is what made onboarding somebody already on Motee impossible.
        ApplicationUser? existing = await userManager.FindByEmailAsync(employee.Email);

        if (existing is not null
            && await BelongsAsync(existing.Id, employee.TenantId, cancellationToken))
        {
            return IssueInviteResult.Failed(IssueInviteOutcome.AccountExists);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        // Carried over from the link being replaced. A resend is the same invitation
        // sent again — somebody invited to run HR who never opened their email is
        // still being invited to run HR, and dropping that on a resend would undo the
        // decision without anyone touching it.
        Guid? intendedLevel = await dbContext.EmployeeInvitations
            .Where(invitation => invitation.EmployeeId == employeeId
                && invitation.ConsumedAt == null
                && invitation.RevokedAt == null)
            .OrderByDescending(invitation => invitation.CreatedAt)
            .Select(invitation => invitation.AccessLevelId)
            .FirstOrDefaultAsync(cancellationToken);

        // Unless it has since been deactivated, in which case the resend goes without
        // it rather than failing: the person still needs to get in, and the level is
        // something an administrator can grant afterwards.
        if (intendedLevel is Guid level && !await AssignableAsync(level, cancellationToken))
        {
            intendedLevel = null;
        }

        string token = await IssueTokenAsync(
            employee.Id,
            employee.Email,
            PurposeFor(employee),
            now,
            cancellationToken,
            intendedLevel,
            existing is not null);

        return new IssueInviteResult
        {
            Outcome = IssueInviteOutcome.Succeeded,
            Token = token,
            ExpiresAt = InvitationPolicy.ExpiresAt(now),
        };
    }

    public async Task<IssueInviteResult> RevokeAsync(
        Guid employeeId,
        CancellationToken cancellationToken = default)
    {
        if (!await dbContext.Employees.AnyAsync(
                employee => employee.Id == employeeId, cancellationToken))
        {
            return IssueInviteResult.Failed(IssueInviteOutcome.EmployeeNotFound);
        }

        int revoked = await RevokeOutstandingAsync(
            employeeId, timeProvider.GetUtcNow(), cancellationToken);

        if (revoked == 0)
        {
            return IssueInviteResult.Failed(IssueInviteOutcome.NoInvitationOutstanding);
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        return new IssueInviteResult { Outcome = IssueInviteOutcome.Succeeded };
    }

    public async Task<IReadOnlyList<PendingInvitationDto>> PendingAsync(
        CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();

        // Expired invitations stay on the list. They are exactly the ones worth
        // chasing — dropping them makes someone who never joined disappear.
        return await dbContext.EmployeeInvitations
            .AsNoTracking()
            .Where(invitation => invitation.ConsumedAt == null && invitation.RevokedAt == null)
            .OrderByDescending(invitation => invitation.CreatedAt)
            .Select(invitation => new PendingInvitationDto
            {
                EmployeeId = invitation.EmployeeId,
                Name = dbContext.Employees
                    .Where(employee => employee.Id == invitation.EmployeeId)
                    .Select(employee => employee.FirstName + " " + employee.LastName)
                    .FirstOrDefault() ?? invitation.Email,
                Email = invitation.Email,
                JobTitle = dbContext.Employees
                    .Where(employee => employee.Id == invitation.EmployeeId)
                    .Select(employee => employee.JobTitle)
                    .FirstOrDefault(),
                SentAt = invitation.CreatedAt,
                ExpiresAt = invitation.ExpiresAt,
                Expired = invitation.ExpiresAt <= now,
                EmailSentAt = invitation.EmailSentAt,
                AccessLevelName = dbContext.AccessLevels
                    .Where(level => level.Id == invitation.AccessLevelId)
                    .Select(level => level.Name)
                    .FirstOrDefault(),
            })
            .ToListAsync(cancellationToken);
    }

    // Only the Send Invite route asks the person to complete a profile. Manual Entry
    // and Bulk Upload already captured everything, so those people are shown nothing
    // and asked only for a password.
    private static InvitationPurpose PurposeFor(Employee employee) =>
        employee.OnboardingMethod == OnboardingMethod.Invite
            ? InvitationPurpose.Onboarding
            : InvitationPurpose.Credentials;

    // Adds the invitation, commits it, then queues the email. Any earlier invitation is
    // revoked first: after three resends, only the newest link should open the door.
    // Active only. A draft is unfinished and a deactivated one has been withdrawn;
    // neither can be held, so neither is a thing to promise somebody on arrival.
    private Task<bool> AssignableAsync(Guid accessLevelId, CancellationToken cancellationToken) =>
        dbContext.AccessLevels.AnyAsync(
            level => level.Id == accessLevelId && level.Status == AccessLevelStatus.Active,
            cancellationToken);

    // The same question asked from where the joiner stands, which is nowhere.
    //
    // /join is anonymous, so no tenant resolves and the global filter on the overload
    // above matches nothing — it answered "no" for a level that was sitting there
    // Active, and every invited HR Admin was quietly demoted to Employee on the way in.
    //
    // The tenant is named rather than merely unfiltered. Dropping the filter without
    // replacing it would accept a level belonging to another company, which is the one
    // thing the filter was doing here.
    private Task<bool> AssignableAsync(
        Guid accessLevelId,
        Guid tenantId,
        CancellationToken cancellationToken) =>
        dbContext.AccessLevels
            .IgnoreQueryFilters()
            .AnyAsync(
                level => level.Id == accessLevelId
                    && level.TenantId == tenantId
                    && level.Status == AccessLevelStatus.Active,
                cancellationToken);

    // The level somebody holds when nobody chose one for them.
    //
    // Seeded per company as "Employee" and granting nothing beyond the self-service
    // floor, so it is the honest spelling of what they already had. Matched on the
    // template slug rather than the name, because the name is the tenant's to change.
    //
    // Filters ignored and the tenant named explicitly: the joiner is anonymous at this
    // point, so there is nothing for the global filter to resolve.
    private Task<Guid?> DefaultLevelAsync(Guid tenantId, CancellationToken cancellationToken) =>
        dbContext.AccessLevels
            .IgnoreQueryFilters()
            .Where(level => level.TenantId == tenantId
                && level.TemplateSlug == "employee"
                && level.Status == AccessLevelStatus.Active)
            .Select(level => (Guid?)level.Id)
            .FirstOrDefaultAsync(cancellationToken);

    // Whether an account already exists for an address, at any company. Not tenant
    // scoped on purpose — that is the question "may they be invited", asked by
    // BelongsAsync.
    private Task<bool> BelongsAsync(
        Guid userId,
        Guid tenantId,
        CancellationToken cancellationToken) =>
        dbContext.TenantMemberships.AnyAsync(
            membership => membership.UserId == userId && membership.TenantId == tenantId,
            cancellationToken);

    // The CV, the cover letter and the signed offer, filed against the new
    // employee by reference to files recruitment already holds.
    //
    // No bytes are copied. The upload is in stored_files once and both the
    // candidate record and the employee's drawer point at it, so a company
    // redacting or deleting it deals with one object rather than discovering a
    // second copy later. That is also why this cannot simply call the document
    // service's upload path, which exists to take new bytes.
    //
    // Failures here are deliberately not fatal. An employee with no CV attached
    // is a smaller problem than a hire that did not happen because a file
    // reference was stale, and the invitation is already written by this point.
    private async Task FileDocumentsAsync(
        Guid employeeId,
        IReadOnlyList<InviteDocument>? documents,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (documents is null || documents.Count == 0)
        {
            return;
        }

        // Their personal drawer, made on first use. Shaped like the one the
        // document service builds, because it is the same folder: a second
        // root-level Personal folder for the same employee would become a
        // second drawer and split their documents in two.
        DocumentFolder? drawer = await dbContext.DocumentFolders
            .FirstOrDefaultAsync(
                folder => folder.OwnerEmployeeId == employeeId
                    && folder.Type == FolderType.Personal
                    && folder.ParentId == null,
                cancellationToken);

        if (drawer is null)
        {
            drawer = new DocumentFolder
            {
                Id = Guid.NewGuid(),
                Name = "My documents",
                Type = FolderType.Personal,
                OwnerEmployeeId = employeeId,
                CreatedAt = now,
            };

            dbContext.DocumentFolders.Add(drawer);
        }

        foreach (InviteDocument document in documents)
        {
            Guid id = Guid.NewGuid();

            dbContext.HrDocuments.Add(new HrDocument
            {
                Id = id,
                Name = document.Name,

                // Not Contract, even for the offer letter. These are the papers
                // behind the hire rather than the agreement itself, and filing
                // them as contracts would put three documents in the tab that
                // is meant to hold one.
                Category = DocumentCategory.Other,

                FolderId = drawer.Id,
                Assignment = AssignmentScope.Specific,
                CreatedAt = now,
                UpdatedAt = now,
            });

            dbContext.DocumentVersions.Add(new DocumentVersion
            {
                Id = Guid.NewGuid(),
                DocumentId = id,
                Version = 1,
                StoredFileId = document.FileId,
                UploadedAt = now,
            });

            // Shared with them explicitly. The drawer is theirs, but these were
            // put there by the company rather than uploaded by them, and the
            // share is what the employee's own documents list reads.
            dbContext.DocumentShares.Add(new DocumentShare
            {
                Id = Guid.NewGuid(),
                DocumentId = id,
                EmployeeId = employeeId,
                Permission = DocumentPermission.ViewOnly,
                SharedAt = now,
            });
        }

        await dbContext.SaveChangesAsync(cancellationToken);
    }

    // The company an employee belongs to, for the invitation mail.
    //
    // Read from the employee's own tenant rather than from the current one, and with
    // the filters off: an invitation is issued inside a request that has a tenant, but
    // the employee row is the thing being invited and its tenant is the authority.
    private Task<string?> CompanyOfAsync(Guid employeeId, CancellationToken cancellationToken) =>
        dbContext.Employees
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(employee => employee.Id == employeeId)
            .SelectMany(employee => dbContext.Tenants
                .IgnoreQueryFilters()
                .Where(tenant => tenant.Id == employee.TenantId)
                .Select(tenant => tenant.Name))
            .FirstOrDefaultAsync(cancellationToken);

    private async Task<string> IssueTokenAsync(
        Guid employeeId,
        string email,
        InvitationPurpose purpose,
        DateTimeOffset now,
        CancellationToken cancellationToken,
        Guid? accessLevelId = null,
        bool accountExists = false)
    {
        await RevokeOutstandingAsync(employeeId, now, cancellationToken);

        string token = GenerateToken();

        EmployeeInvitation invitation = new()
        {
            Id = Guid.NewGuid(),
            EmployeeId = employeeId,
            TokenHash = Hash(token),
            Email = email,
            Purpose = purpose,
            CreatedAt = now,
            ExpiresAt = InvitationPolicy.ExpiresAt(now),
            InvitedByUserId = Guid.TryParse(requestContext.UserId, out Guid userId) ? userId : null,
            AccessLevelId = accessLevelId,
        };

        dbContext.EmployeeInvitations.Add(invitation);

        // Committed before the email is handed over, and that order matters twice.
        //
        // Delivery runs on a background worker that marks this row as sent: enqueued
        // first, it could look for the invitation before the transaction committed and
        // find nothing. And the link in the email only works once the row exists, so
        // sending first offers a token that would be rejected by whoever is quickest.
        //
        // It also decides what an unreachable queue costs. Saved first, a failed
        // enqueue leaves a real invitation showing as unsent, which is accurate and
        // which Resend fixes. The other way round it threw away the invitation while
        // the employee record it belongs to had already been written.
        await dbContext.SaveChangesAsync(cancellationToken);

        emailDispatcher.Send(
            email,
            new EmployeeInviteEmail
            {
                JoinUrl = links.Join(token),
                ExpiresAt = InvitationPolicy.ExpiresAt(now),
                Purpose = purpose,
                AccountExists = accountExists,
                CompanyName = await CompanyOfAsync(employeeId, cancellationToken),
            },
            new EmailAbout { Kind = EmailAbout.Invitation, Id = invitation.Id });

        return token;
    }

    private async Task<int> RevokeOutstandingAsync(
        Guid employeeId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        List<EmployeeInvitation> outstanding = await dbContext.EmployeeInvitations
            .Where(invitation => invitation.EmployeeId == employeeId
                && invitation.ConsumedAt == null
                && invitation.RevokedAt == null)
            .ToListAsync(cancellationToken);

        foreach (EmployeeInvitation invitation in outstanding)
        {
            invitation.RevokedAt = now;
        }

        return outstanding.Count;
    }

    public async Task<InvitationPreview?> PreviewAsync(
        string token,
        CancellationToken cancellationToken = default)
    {
        EmployeeInvitation? invitation = await FindAsync(token, cancellationToken);

        if (invitation is null)
        {
            return null;
        }

        InvitationOutcome outcome = InvitationPolicy.Evaluate(invitation, timeProvider.GetUtcNow());

        if (outcome != InvitationOutcome.Valid)
        {
            return new InvitationPreview { Outcome = outcome };
        }

        // Filters bypassed for the same reason as the lookup: no tenant is resolved.
        var details = await dbContext.Employees
            .IgnoreQueryFilters()
            .Where(employee => employee.Id == invitation.EmployeeId)
            .Select(employee => new
            {
                employee.FirstName,
                employee.MiddleName,
                employee.LastName,
                employee.Email,
                employee.JobTitle,
                employee.DepartmentId,
                employee.EmploymentType,
                employee.StartDate,
                Department = dbContext.Departments.IgnoreQueryFilters()
                    .Where(department => department.Id == employee.DepartmentId)
                    .Select(department => department.Name)
                    .FirstOrDefault(),
                CompanyName = dbContext.Tenants
                    .Where(tenant => tenant.Id == employee.TenantId)
                    .Select(tenant => tenant.Name)
                    .FirstOrDefault(),
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (details is null)
        {
            return null;
        }

        // Asked now rather than read off the invitation: a link lives a fortnight, and
        // an account created inside that window would leave a stored answer telling
        // somebody to choose a password they already have.
        bool accountExists = await userManager.FindByEmailAsync(details.Email) is not null;

        // A password page needs only enough to know whose account this is and who set
        // it up. Job title, department, employment type and start date are what HR
        // recorded, and there is nothing for this person to do with them.
        if (invitation.Purpose == InvitationPurpose.Credentials)
        {
            return new InvitationPreview
            {
                Outcome = InvitationOutcome.Valid,
                Purpose = InvitationPurpose.Credentials,
                Email = details.Email,
                CompanyName = details.CompanyName,
                AccountExists = accountExists,
            };
        }

        return new InvitationPreview
            {
                Purpose = InvitationPurpose.Onboarding,
                Outcome = InvitationOutcome.Valid,
                AccountExists = accountExists,
                FirstName = details.FirstName,
                MiddleName = details.MiddleName,
                LastName = details.LastName,
                Email = details.Email,
                JobTitle = details.JobTitle,
                DepartmentId = details.DepartmentId,
                Department = details.Department,
                EmploymentType = details.EmploymentType,
                StartDate = details.StartDate,
                CompanyName = details.CompanyName,
            };
    }

    // Whoever the link belongs to, or why it cannot be used. Everything a joiner does
    // before they have an account resolves through here: the token is the only credential
    // they hold, and the employee it names is what says which company the work belongs to.
    private async Task<(InvitationOutcome Outcome, Employee? Employee)> JoinerAsync(
        string token,
        CancellationToken cancellationToken)
    {
        EmployeeInvitation? invitation = await FindAsync(token, cancellationToken);

        if (invitation is null)
        {
            return (InvitationOutcome.Revoked, null);
        }

        InvitationOutcome outcome = InvitationPolicy.Evaluate(invitation, timeProvider.GetUtcNow());

        if (outcome != InvitationOutcome.Valid)
        {
            return (outcome, null);
        }

        Employee? employee = await dbContext.Employees
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(candidate => candidate.Id == invitation.EmployeeId, cancellationToken);

        return employee is null
            ? (InvitationOutcome.Revoked, null)
            : (InvitationOutcome.Valid, employee);
    }

    public async Task<JoinPhotoResult> UploadPhotoAsync(
        string token,
        JoinFileUpload upload,
        CancellationToken cancellationToken = default)
    {
        (InvitationOutcome outcome, Employee? employee) = await JoinerAsync(token, cancellationToken);

        if (employee is null)
        {
            return JoinPhotoResult.Failed(outcome);
        }

        // The token identifies the company. Without this the upload has no tenant and
        // the file cannot be stored at all.
        using IDisposable tenant = AmbientTenant.Use(employee.TenantId);

        FileUploadResult stored = await files.UploadAsync(
            new FileUpload
            {
                // Size and type are enforced by FilePolicy, which already limits
                // avatars to 2MB and images only.
                Purpose = FilePurpose.EmployeeAvatar,
                OwnerId = employee.Id,
                FileName = upload.FileName,
                ContentType = upload.ContentType,
                Content = upload.Content,
                SizeBytes = upload.SizeBytes,
            },
            cancellationToken);

        if (!stored.Succeeded)
        {
            return new JoinPhotoResult
            {
                Outcome = InvitationOutcome.Valid,
                Rejection = stored.Rejection,
            };
        }

        // Attached immediately: the wizard is several steps long, and a photo that
        // only lands on submit is lost if they close the tab.
        employee.AvatarFileId = stored.File!.Id;
        employee.UpdatedAt = timeProvider.GetUtcNow();

        await dbContext.SaveChangesAsync(cancellationToken);

        return new JoinPhotoResult
        {
            Outcome = InvitationOutcome.Valid,
            FileId = stored.File.Id,
        };
    }

    public async Task<JoinCodeResult> SendJoinCodeAsync(
        string token,
        CancellationToken cancellationToken = default)
    {
        (InvitationOutcome outcome, Employee? employee) = await JoinerAsync(token, cancellationToken);

        if (employee is null)
        {
            return new JoinCodeResult { Outcome = outcome };
        }

        // Platform-wide on purpose: the question is whether this address has an account
        // anywhere, because that is what decides between a code and a chosen password.
        ApplicationUser? existing = await userManager.FindByEmailAsync(employee.Email);

        if (existing is null)
        {
            // Not a failure. Nobody holds this address, so there is nothing to confirm
            // against and nothing to send — they pick a password instead.
            return new JoinCodeResult { Outcome = InvitationOutcome.Valid, AccountExists = false };
        }

        OtpIssueResult issued = await otp.IssueAsync(
            existing.Id, OtpPurpose.JoinCompany, cancellationToken);

        return new JoinCodeResult
        {
            Outcome = InvitationOutcome.Valid,
            AccountExists = true,
            Sent = issued.Sent,
            RetryAfter = issued.RetryAfter,
        };
    }

    public async Task<JoinDocumentResult> UploadDocumentAsync(
        string token,
        JoinerDocumentKind kind,
        JoinFileUpload upload,
        CancellationToken cancellationToken = default)
    {
        (InvitationOutcome outcome, Employee? employee) = await JoinerAsync(token, cancellationToken);

        if (employee is null)
        {
            return JoinDocumentResult.Failed(outcome);
        }

        using IDisposable tenant = AmbientTenant.Use(employee.TenantId);

        Guid? recordId = await dbContext.OnboardingRecords
            .IgnoreQueryFilters()
            .Where(record => record.EmployeeId == employee.Id
                && record.TenantId == employee.TenantId)
            .Select(record => (Guid?)record.Id)
            .FirstOrDefaultAsync(cancellationToken);

        if (recordId is null)
        {
            return JoinDocumentResult.Refused(Application.Onboarding.JoinerPackOutcome.NotFound);
        }

        // Asked before the file is stored rather than after. A slot this country does not
        // use, or a privacy notice nobody has accepted, should leave nothing behind in the
        // bucket for a request that was never going to be allowed.
        Application.Onboarding.JoinerPackOutcome admissible =
            await pack.CanAcceptAsync(recordId.Value, kind, cancellationToken);

        if (admissible != Application.Onboarding.JoinerPackOutcome.Succeeded)
        {
            return JoinDocumentResult.Refused(admissible);
        }

        FileUploadResult stored = await files.UploadAsync(
            new FileUpload
            {
                // FilePolicy decides size and type, the same as for a file an employee
                // uploads once they are in — 20MB, documents and images.
                Purpose = FilePurpose.EmployeeDocument,
                OwnerId = employee.Id,
                FileName = upload.FileName,
                ContentType = upload.ContentType,
                Content = upload.Content,
                SizeBytes = upload.SizeBytes,
            },
            cancellationToken);

        if (!stored.Succeeded)
        {
            return new JoinDocumentResult
            {
                Outcome = InvitationOutcome.Valid,
                Rejection = stored.Rejection,
            };
        }

        Application.Onboarding.JoinerPackResult attached = await pack.AttachDocumentAsync(
            recordId.Value,
            kind,
            stored.File!.Id,
            cancellationToken);

        return attached.Succeeded
            ? new JoinDocumentResult
            {
                Outcome = InvitationOutcome.Valid,
                FileId = stored.File.Id,
            }
            : JoinDocumentResult.Refused(attached.Outcome);
    }

    public async Task<AcceptInviteResult> AcceptAsync(
        string token,
        AcceptInviteRequest request,
        CancellationToken cancellationToken = default)
    {
        EmployeeInvitation? invitation = await FindAsync(token, cancellationToken);

        if (invitation is null)
        {
            return AcceptInviteResult.Failed(AcceptInviteOutcome.InvalidToken);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        switch (InvitationPolicy.Evaluate(invitation, now))
        {
            case InvitationOutcome.Expired:
                return AcceptInviteResult.Failed(AcceptInviteOutcome.Expired);
            case InvitationOutcome.Consumed:
                return AcceptInviteResult.Failed(AcceptInviteOutcome.AlreadyUsed);
            case InvitationOutcome.Revoked:
                return AcceptInviteResult.Failed(AcceptInviteOutcome.Revoked);
        }

        Employee? employee = await dbContext.Employees
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(candidate => candidate.Id == invitation.EmployeeId, cancellationToken);

        if (employee is null)
        {
            return AcceptInviteResult.Failed(AcceptInviteOutcome.InvalidToken);
        }

        ApplicationUser? existing = await userManager.FindByEmailAsync(employee.Email);

        // Already here, so there is nothing to accept. Checked against this company
        // rather than against the platform: an account at another one joins below.
        if (existing is not null
            && await BelongsAsync(existing.Id, employee.TenantId, cancellationToken))
        {
            return AcceptInviteResult.Failed(AcceptInviteOutcome.AccountExists);
        }

        ApplicationUser user;

        if (existing is not null)
        {
            // They are on Motee already, so a code is what they confirm with — never the
            // password they use at their other company.
            //
            // Asking for that password put it through a form this company rendered, for
            // an account this company has nothing to do with. It also taught people that
            // typing an existing Motee password into a new employer's page is normal,
            // which is the habit every credential-phishing page relies on.
            //
            // A code is no weaker. It proves control of the mailbox the invitation
            // reached, and that mailbox can already reset the password — so it stands
            // for exactly the authority it needs to and no more.
            if (string.IsNullOrWhiteSpace(request.Code))
            {
                return AcceptInviteResult.Failed(AcceptInviteOutcome.CodeRequired);
            }

            OtpAttemptOutcome verdict = await otp.VerifyAsync(
                existing.Id, OtpPurpose.JoinCompany, request.Code, cancellationToken);

            if (verdict != OtpAttemptOutcome.Verified)
            {
                return AcceptInviteResult.Failed(verdict switch
                {
                    OtpAttemptOutcome.Expired => AcceptInviteOutcome.CodeExpired,
                    OtpAttemptOutcome.LockedOut => AcceptInviteOutcome.TooManyAttempts,
                    _ => AcceptInviteOutcome.InvalidCode,
                });
            }

            // Their account is their own: the password, the name they registered with
            // and the stamp it is all measured from stay exactly as they were. This
            // company gains a membership and nothing else.
            user = existing;

            // The one exception, and only in the direction that unblocks them. Somebody
            // who registered and never verified would otherwise hold a membership they
            // cannot use at either company — and the proof is already in hand, because
            // the link reached their mailbox and they produced a code sent to it, which
            // is everything the verification flow asks for.
            user.EmailConfirmed = true;
        }
        else
        {
            user = new ApplicationUser
            {
                Id = Guid.NewGuid(),
                UserName = employee.Email,
                Email = employee.Email,

                // Receiving the emailed link is itself proof of mailbox control, so there
                // is no second code to enter.
                EmailConfirmed = true,

                FirstName = employee.FirstName,
                LastName = employee.LastName,
                CreatedAt = now,

                // Stamped so the company's expiry policy has something to measure
                // from. Without it the first password somebody sets never expires,
                // however long the policy says.
                PasswordChangedAt = now,
            };

            // Chosen here, and required here: nobody has an account to confirm against,
            // so this is the one branch where the password field is the point.
            if (string.IsNullOrWhiteSpace(request.Password))
            {
                return AcceptInviteResult.Failed(AcceptInviteOutcome.WeakPassword);
            }

            IdentityResult creation = await userManager.CreateAsync(user, request.Password);

            if (!creation.Succeeded)
            {
                return AcceptInviteResult.Failed(
                    creation.Errors.Any(error =>
                        error.Code.StartsWith("Password", StringComparison.Ordinal))
                        ? AcceptInviteOutcome.WeakPassword
                        : AcceptInviteOutcome.AccountExists);
            }
        }

        // Where the account belongs. Without this the account exists and belongs nowhere,
        // and the session minted at the end of this method would come back null — an
        // invitation that appears to be accepted and then cannot sign in.
        //
        // Carries the employee record, which is the per-company half of who they are: the
        // same address accepting an invitation at a second company gets a second
        // membership pointing at that company's employee record, and the two never meet.
        dbContext.TenantMemberships.Add(new TenantMembership
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            TenantId = employee.TenantId,
            EmployeeId = employee.Id,
            IsOwner = false,
            Status = MembershipStatus.Active,
            LastSelectedAt = now,
            CreatedAt = now,
        });

        // The level they were invited to hold, if they were invited to hold one.
        //
        // Nobody is given one by default: the self-service floor already reaches their
        // own record and their own submissions, which is everything a new joiner needs,
        // and guessing beyond that would be guessing at their job. This is not a guess —
        // somebody chose it when they sent the invitation.
        //
        // Re-checked rather than trusted. A link lives fourteen days, and a level can be
        // deactivated or deleted inside that window; the one stored here says what was
        // meant a fortnight ago, not what is grantable now.
        //
        // A level that can no longer be granted does not stop them joining, and neither
        // does an invitation that named none — but they no longer arrive holding nothing.
        //
        // Holding nothing was indistinguishable, from the outside, from a broken account:
        // the self-service floor lets them sign in and reach their own record, so the
        // product looks like it works until every HR page answers 403. It cost a day of
        // looking for a permissions bug that was an unassigned level. The Employee level
        // is seeded for exactly this and grants nothing beyond that floor, so this
        // changes what the Users screen can show rather than what anybody can do.
        Guid? level = invitation.AccessLevelId is Guid intended
                && await AssignableAsync(intended, employee.TenantId, cancellationToken)
            ? intended
            : await DefaultLevelAsync(employee.TenantId, cancellationToken);

        if (level is Guid granted)
        {
            dbContext.UserAccessLevels.Add(new UserAccessLevel
            {
                Id = Guid.NewGuid(),
                TenantId = employee.TenantId,
                UserId = user.Id,
                AccessLevelId = granted,
                AssignedAt = now,
            });
        }

        // The joiner is anonymous, so nothing has resolved a tenant. Without this the
        // profile write finds no employee and the bank, identity and medical rows are
        // stamped with an empty tenant — invisible to the company that owns them.
        // The save has to happen inside this scope, not after it: SaveChanges is what
        // stamps the tenant on the new bank, identity and medical rows, and by then
        // the joiner still has no tenant of their own.
        using (AmbientTenant.Use(employee.TenantId))
        {
            // A credentials link is only a password. HR already captured this record,
            // so anything else in the payload is not theirs to write — and unlike a
            // disabled input, this cannot be worked around.
            if (invitation.Purpose == InvitationPurpose.Onboarding)
            {
                // Only the self-owned half of the form. Everything the admin set at
                // invite time is untouched, whatever the payload says.
                await employees.StageSelfProfileAsync(employee.Id, request, cancellationToken);
            }

            // Onboarded is where a new hire lands. Someone imported from a spreadsheet
            // is already Active and has been for years — accepting an invitation gives
            // them an account, and must not walk their status backwards. The lifecycle
            // already knows which moves are real, so it decides rather than this line.
            if (EmployeeLifecycle.CanMove(employee.Status, EmployeeStatus.Onboarded))
            {
                employee.Status = EmployeeStatus.Onboarded;
            }

            employee.UpdatedAt = now;

            invitation.ConsumedAt = now;

            await dbContext.SaveChangesAsync(cancellationToken);

            // Completing the wizard is the submission. Making it a separate act the
            // joiner has to remember is how packs sit finished-but-unsent for a week
            // while HR chase somebody who thinks they are done.
            //
            // After the save, not before: the review resolves approvers and writes its
            // own rows, and it should run against a joiner who is already committed.
            // Its outcome is deliberately not checked — a chain that cannot start is a
            // configuration problem on the company's side, and refusing to let somebody
            // finish signing up over it would be punishing the wrong person.
            await onboarding.SubmitAsync(employee.Id, cancellationToken);
        }

        return new AcceptInviteResult
        {
            Outcome = AcceptInviteOutcome.Succeeded,
            Session = await sessionIssuer.IssueAsync(
                user.Id, employee.TenantId, null, cancellationToken),
        };
    }

    // The joiner is anonymous, so no tenant is resolved and the global filter would
    // match nothing. The token is the credential; it identifies the tenant, not the
    // other way round.
    public async Task<JoinerScope?> ScopeAsync(
        string token,
        CancellationToken cancellationToken = default)
    {
        EmployeeInvitation? invitation = await FindAsync(token, cancellationToken);

        if (invitation is null)
        {
            return null;
        }

        // Filters ignored for the same reason PreviewAsync ignores them: there is no
        // tenant on the request, and the token is what establishes which one applies.
        Guid? recordId = await dbContext.OnboardingRecords
            .IgnoreQueryFilters()
            .Where(record => record.EmployeeId == invitation.EmployeeId
                && record.TenantId == invitation.TenantId)
            .Select(record => (Guid?)record.Id)
            .FirstOrDefaultAsync(cancellationToken);

        return new JoinerScope
        {
            Outcome = InvitationPolicy.Evaluate(invitation, timeProvider.GetUtcNow()),
            TenantId = invitation.TenantId,
            EmployeeId = invitation.EmployeeId,
            OnboardingRecordId = recordId,
        };
    }

    private Task<EmployeeInvitation?> FindAsync(string token, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return Task.FromResult<EmployeeInvitation?>(null);
        }

        string hash = Hash(token);

        return dbContext.EmployeeInvitations
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(invitation => invitation.TokenHash == hash, cancellationToken);
    }


    private static string GenerateToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(TokenBytes))
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');

    private static string Hash(string raw) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();

}
