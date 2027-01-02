using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Motee.Application.Approvals;
using Motee.Application.Common;
using Motee.Domain.Approvals;
using Motee.Domain.Authorization;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Approvals;

internal sealed class ApprovalTemplateService(
    MoteeDbContext dbContext,
    IRequestContext requestContext,
    TimeProvider timeProvider) : IApprovalTemplateService
{
    public async Task<IReadOnlyList<ApprovalTemplateDto>> ListAsync(
        string? documentType = null,
        CancellationToken cancellationToken = default)
    {
        IQueryable<ApprovalTemplate> matching = dbContext.ApprovalTemplates.AsNoTracking();

        if (!string.IsNullOrWhiteSpace(documentType))
        {
            matching = matching.Where(template => template.DocumentType == documentType);
        }

        // The row version comes back beside the entity rather than off the change
        // tracker: these reads are AsNoTracking, so there is no entry to read a shadow
        // property from.
        var templates = await matching
            .OrderBy(template => template.DocumentType)
            .ThenBy(template => template.Name)
            .Select(template => new
            {
                Template = template,
                RowVersion = EF.Property<uint>(template, "xmin"),
            })
            .ToListAsync(cancellationToken);

        List<ApprovalTemplateDto> results = [];

        foreach (var row in templates)
        {
            results.Add(await ProjectAsync(row.Template, row.RowVersion, cancellationToken));
        }

        return results;
    }

    public async Task<ApprovalTemplateDto?> GetAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        var found = await dbContext.ApprovalTemplates
            .AsNoTracking()
            .Where(candidate => candidate.Id == id)
            .Select(candidate => new
            {
                Template = candidate,
                RowVersion = EF.Property<uint>(candidate, "xmin"),
            })
            .FirstOrDefaultAsync(cancellationToken);

        return found is null
            ? null
            : await ProjectAsync(found.Template, found.RowVersion, cancellationToken);
    }

    public async Task<ApprovalTemplateResult> CreateAsync(
        ApprovalTemplateRequest request,
        CancellationToken cancellationToken = default)
    {
        // A chain with no steps approves nothing and waits for nobody. Refusing here is
        // better than letting a module start it and get an instance that is complete the
        // instant it exists.
        if (request.Steps.Count == 0)
        {
            return ApprovalTemplateResult.Failed(ApprovalTemplateOutcome.NoSteps);
        }

        if (!FallbacksAnswerable(request.Steps)
            || !await RolesExistAsync(request.Steps, cancellationToken))
        {
            return ApprovalTemplateResult.Failed(ApprovalTemplateOutcome.RoleMissing);
        }

        if (await NameTakenAsync(request.DocumentType, request.Name, null, cancellationToken))
        {
            return ApprovalTemplateResult.Failed(ApprovalTemplateOutcome.DuplicateName);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        ApprovalTemplate template = new()
        {
            Id = Guid.NewGuid(),
            DocumentType = request.DocumentType.Trim(),
            Name = request.Name.Trim(),
            Description = Trimmed(request.Description),
            IsDefault = request.IsDefault,
            IsSystem = false,
            IsActive = request.IsActive,
            Attachments = request.Attachments,
            Signatures = request.Signatures,
            CreatedAt = now,
            UpdatedAt = now,
            UpdatedByUserId = CurrentUser(),
        };

        // Clearing the old default and inserting the new one commit together, for the
        // reason set out above ClearDefaultAsync: the clear is now its own statement, and
        // without a transaction a failure on the insert would leave the document type
        // with no default at all.
        await using IDbContextTransaction? transaction =
            dbContext.Database.CurrentTransaction is null
                ? await dbContext.Database.BeginTransactionAsync(cancellationToken)
                : null;

        if (request.IsDefault)
        {
            await ClearDefaultAsync(template.DocumentType, null, cancellationToken);
        }

        dbContext.ApprovalTemplates.Add(template);

        WriteSteps(template.Id, request.Steps);

        await dbContext.SaveChangesAsync(cancellationToken);

        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }

        return ApprovalTemplateResult.Ok((await GetAsync(template.Id, cancellationToken))!);
    }

    public async Task<ApprovalTemplateResult> UpdateAsync(
        Guid id,
        ApprovalTemplateRequest request,
        CancellationToken cancellationToken = default)
    {
        ApprovalTemplate? template = await dbContext.ApprovalTemplates
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);

        if (template is null)
        {
            return ApprovalTemplateResult.Failed(ApprovalTemplateOutcome.NotFound);
        }

        // Shipped templates are read-only. A company that edited one would leave every
        // older instance referring to a chain that no longer matches what it says —
        // copying it and changing the copy keeps both truthful.
        if (template.IsSystem)
        {
            return ApprovalTemplateResult.Failed(ApprovalTemplateOutcome.SystemTemplate);
        }

        if (RowVersions.Stale(request.RowVersion, RowVersions.Of(dbContext, template)))
        {
            return ApprovalTemplateResult.Failed(ApprovalTemplateOutcome.StaleVersion);
        }

        if (request.Steps.Count == 0)
        {
            return ApprovalTemplateResult.Failed(ApprovalTemplateOutcome.NoSteps);
        }

        if (!FallbacksAnswerable(request.Steps)
            || !await RolesExistAsync(request.Steps, cancellationToken))
        {
            return ApprovalTemplateResult.Failed(ApprovalTemplateOutcome.RoleMissing);
        }

        if (await NameTakenAsync(request.DocumentType, request.Name, id, cancellationToken))
        {
            return ApprovalTemplateResult.Failed(ApprovalTemplateOutcome.DuplicateName);
        }

        // Opened only when nobody above us has one, matching EmployeeInvitationService:
        // a second Begin on the same connection is refused.
        // await using, so a throw anywhere below rolls it back rather than leaving the
        // old default cleared and no new one set. A null disposes harmlessly.
        await using IDbContextTransaction? transaction =
            dbContext.Database.CurrentTransaction is null
                ? await dbContext.Database.BeginTransactionAsync(cancellationToken)
                : null;

        // Cleared whenever this template ends up as the default, not only when it was
        // not one before.
        //
        // The old test was `request.IsDefault && !template.IsDefault`, which reads
        // sensibly and is wrong, because the uniqueness is per document type and the
        // document type can change in the same update. A template that was already the
        // default for "leave" and is moved to "expense" passed that test as false —
        // nothing was cleared, and it landed on a type that had its own default, which
        // is the duplicate key this endpoint was returning a 500 for.
        //
        // Clearing unconditionally is safe: ClearDefaultAsync excludes this template, so
        // where it is already the default for the same type it matches nothing.
        if (request.IsDefault)
        {
            await ClearDefaultAsync(request.DocumentType.Trim(), id, cancellationToken);
        }

        template.DocumentType = request.DocumentType.Trim();
        template.Name = request.Name.Trim();
        template.Description = Trimmed(request.Description);
        template.IsDefault = request.IsDefault;
        template.IsActive = request.IsActive;
        template.Attachments = request.Attachments;
        template.Signatures = request.Signatures;
        template.UpdatedAt = timeProvider.GetUtcNow();
        template.UpdatedByUserId = CurrentUser();

        // Steps are replaced wholesale rather than diffed. Instances snapshot their own
        // copies at submission, so nothing in flight is reading these rows — which is
        // what makes replacing them safe, and is the reason for the snapshot.
        dbContext.ApprovalTemplateSteps.RemoveRange(
            dbContext.ApprovalTemplateSteps.Where(step => step.TemplateId == id));

        WriteSteps(id, request.Steps);

        await dbContext.SaveChangesAsync(cancellationToken);

        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }

        return ApprovalTemplateResult.Ok((await GetAsync(id, cancellationToken))!);
    }

    public async Task<ApprovalTemplateOutcome> DeleteAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        ApprovalTemplate? template = await dbContext.ApprovalTemplates
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);

        if (template is null)
        {
            return ApprovalTemplateOutcome.NotFound;
        }

        if (template.IsSystem)
        {
            return ApprovalTemplateOutcome.SystemTemplate;
        }

        // Any instance at all, not only live ones. A completed approval is the record of
        // decisions people made, and it points at the template it ran from — deleting
        // that leaves the history referring to nothing.
        bool used = await dbContext.ApprovalInstances
            .AnyAsync(instance => instance.TemplateId == id, cancellationToken);

        if (used)
        {
            return ApprovalTemplateOutcome.InUse;
        }

        dbContext.ApprovalTemplateSteps.RemoveRange(
            dbContext.ApprovalTemplateSteps.Where(step => step.TemplateId == id));

        dbContext.ApprovalTemplates.Remove(template);

        await dbContext.SaveChangesAsync(cancellationToken);

        return ApprovalTemplateOutcome.Succeeded;
    }

    // Sequences are rewritten contiguously from zero rather than taken from the client.
    // Gaps and duplicates make "the next step" ambiguous, and the unique index would
    // reject the duplicate anyway — with an error nobody could act on.
    public async Task<IReadOnlyList<ApprovalRoleDto>> RolesAsync(
        CancellationToken cancellationToken = default)
    {
        // The same definition of "holder" the resolver and the queue use: an active level
        // held by somebody who has not left. A bare count of the assignment table counted
        // leavers, so the picker could show two people behind a level the chain would
        // treat as empty — and the number is there precisely to warn about empty ones.
        IQueryable<UserAccessLevel> eligible = Common.AccessLevelHolders.Eligible(dbContext);

        return await dbContext.AccessLevels
            .AsNoTracking()
            .Where(level => level.Status == AccessLevelStatus.Active)
            .OrderBy(level => level.Name)
            .Select(level => new ApprovalRoleDto
            {
                Id = level.Id,
                Name = level.Name,
                Holders = eligible.Count(assignment => assignment.AccessLevelId == level.Id),
            })
            .ToListAsync(cancellationToken);
    }

    // Every Role step has to name a level that exists in this tenant. The tenant filter
    // does that second half on its own: an id from another company simply is not found,
    // which is the same answer as an id that is nonsense.
    // Whether a fallback is answerable. A step that says "reassign to a role" and names
    // none, or says "escalate" and gives no rungs, is a control somebody set that would
    // do nothing — refused at save rather than left to present, months later, as an
    // approval that mysteriously sat in the queue of somebody on holiday.
    private static bool FallbacksAnswerable(IReadOnlyList<ApprovalTemplateStepRequest> steps) =>
        steps.All(step => step.OnUnavailable switch
        {
            UnavailableAction.ReassignToRole => step.FallbackRoleId is not null,
            UnavailableAction.EscalateHierarchy => step.Escalation.Count > 0,
            _ => true,
        });

    private async Task<bool> RolesExistAsync(
        IReadOnlyList<ApprovalTemplateStepRequest> steps,
        CancellationToken cancellationToken)
    {
        List<Guid> named =
        [
            .. steps
                .Where(step => step.Approver == ApproverResolver.Role)
                .Select(step => step.RoleId ?? Guid.Empty),

            // The fallback level is held to the same rule as the step's own: a chain
            // falling to a level that does not exist here falls to nobody.
            .. steps
                .Where(step => step.OnUnavailable == UnavailableAction.ReassignToRole)
                .Select(step => step.FallbackRoleId ?? Guid.Empty),
        ];

        if (named.Count == 0)
        {
            return true;
        }

        if (named.Contains(Guid.Empty))
        {
            return false;
        }

        int found = await dbContext.AccessLevels
            .CountAsync(level => named.Contains(level.Id), cancellationToken);

        return found == named.Distinct().Count();
    }

    private void WriteSteps(Guid templateId, IReadOnlyList<ApprovalTemplateStepRequest> steps)
    {
        for (int index = 0; index < steps.Count; index++)
        {
            dbContext.ApprovalTemplateSteps.Add(new ApprovalTemplateStep
            {
                Id = Guid.NewGuid(),
                TemplateId = templateId,
                Sequence = index,
                Label = steps[index].Label.Trim(),
                Approver = steps[index].Approver,

                // Kept only where it means something. A role id left on a step later
                // switched to "line manager" would sit there looking authoritative and
                // be read by nothing.
                RoleId = steps[index].Approver == ApproverResolver.Role
                    ? steps[index].RoleId
                    : null,
                Required = steps[index].Required,
                RequiresSignature = steps[index].RequiresSignature,
                Fallback = FallbackOf(steps[index]),
            });
        }
    }

    // Kept only where each part means something, for the same reason RoleId is: a role id
    // left on a step switched to "skip", or an escalation order on a step that reassigns
    // to one named level, would sit there looking authoritative and be read by nothing.
    //
    // The order is de-duplicated with its first occurrence kept. A rung listed twice is
    // tried once — the second attempt asks the same question of the same person — and
    // dropping it here means the chain that is stored is the chain that runs.
    private static StepFallback FallbackOf(ApprovalTemplateStepRequest step) => new()
    {
        Action = step.OnUnavailable,
        RoleId = step.OnUnavailable == UnavailableAction.ReassignToRole
            ? step.FallbackRoleId
            : null,
        Escalation = step.OnUnavailable == UnavailableAction.EscalateHierarchy
            ? [.. step.Escalation.Distinct()]
            : [],
    };

    // Takes the default off whoever holds it for this document type.
    //
    // Run as its own statement rather than through the change tracker.
    //
    // The index behind this is a partial unique one — (tenant_id, document_type) WHERE
    // is_default — and Postgres enforces a unique index per statement, with no way to
    // defer it to the end of the transaction. So there is exactly one safe order: the
    // old default has to be cleared before the new one is set. Marking both and letting
    // SaveChanges write them leaves that order to EF's batching, which sorts on index
    // *key* columns and has no reason to know that is_default decides whether a row is
    // in this index at all. Clearing in a statement of its own does not depend on
    // guessing how EF orders the batch.
    //
    // Both callers wrap this and their own save in a transaction, so a failure between
    // the two cannot leave a document type with no default at all.
    private async Task ClearDefaultAsync(
        string documentType,
        Guid? excludingId,
        CancellationToken cancellationToken) =>
        await dbContext.ApprovalTemplates
            .Where(template => template.DocumentType == documentType
                && template.IsDefault
                && (excludingId == null || template.Id != excludingId.Value))
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(template => template.IsDefault, false),
                cancellationToken);

    private async Task<bool> NameTakenAsync(
        string documentType,
        string name,
        Guid? excludingId,
        CancellationToken cancellationToken)
    {
        string pattern = EscapeLike(name.Trim());

        return await dbContext.ApprovalTemplates
            .Where(template => template.DocumentType == documentType.Trim()
                && template.Id != excludingId)
            .AnyAsync(
                template => EF.Functions.ILike(template.Name, pattern, @"\"),
                cancellationToken);
    }

    private async Task<ApprovalTemplateDto> ProjectAsync(
        ApprovalTemplate template,
        uint rowVersion,
        CancellationToken cancellationToken)
    {
        List<ApprovalTemplateStepDto> steps = await dbContext.ApprovalTemplateSteps
            .AsNoTracking()
            .Where(step => step.TemplateId == template.Id)
            .OrderBy(step => step.Sequence)
            .Select(step => new ApprovalTemplateStepDto
            {
                Id = step.Id,
                Sequence = step.Sequence,
                Label = step.Label,
                Approver = step.Approver,
                RoleId = step.RoleId,
                RoleName = dbContext.AccessLevels
                    .Where(level => level.Id == step.RoleId)
                    .Select(level => level.Name)
                    .FirstOrDefault(),
                Required = step.Required,
                RequiresSignature = step.RequiresSignature,
                OnUnavailable = step.Fallback.Action,
                FallbackRoleId = step.Fallback.RoleId,
                FallbackRoleName = dbContext.AccessLevels
                    .Where(level => level.Id == step.Fallback.RoleId)
                    .Select(level => level.Name)
                    .FirstOrDefault(),
                Escalation = step.Fallback.Escalation,
            })
            .ToListAsync(cancellationToken);

        // Live runs only. The screen uses this to warn before an edit, and a template
        // used once last year is not a reason to warn anybody.
        int running = await dbContext.ApprovalInstances
            .CountAsync(
                instance => instance.TemplateId == template.Id
                    && instance.Status == ApprovalStatus.InProgress,
                cancellationToken);

        return new ApprovalTemplateDto
        {
            Id = template.Id,
            DocumentType = template.DocumentType,
            Name = template.Name,
            Description = template.Description,
            IsDefault = template.IsDefault,
            IsSystem = template.IsSystem,
            IsActive = template.IsActive,
            Attachments = template.Attachments,
            Signatures = template.Signatures,
            Steps = steps,
            RunningInstances = running,
            UpdatedAt = template.UpdatedAt,
            RowVersion = RowVersions.Format(rowVersion),
        };
    }

    private Guid? CurrentUser() =>
        Guid.TryParse(requestContext.UserId, out Guid userId) ? userId : null;

    private static string? Trimmed(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string EscapeLike(string value) => value
        .Replace(@"\", @"\\", StringComparison.Ordinal)
        .Replace("%", @"\%", StringComparison.Ordinal)
        .Replace("_", @"\_", StringComparison.Ordinal);
}
