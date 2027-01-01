using Microsoft.EntityFrameworkCore;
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

        if (request.IsDefault)
        {
            await ClearDefaultAsync(template.DocumentType, null, cancellationToken);
        }

        dbContext.ApprovalTemplates.Add(template);

        WriteSteps(template.Id, request.Steps);

        await dbContext.SaveChangesAsync(cancellationToken);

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

        if (request.IsDefault && !template.IsDefault)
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

    // One default per document type, and the unique index enforces it — so the old one
    // has to be cleared in the same save, or the insert fails on a constraint the caller
    // cannot interpret.
    private async Task ClearDefaultAsync(
        string documentType,
        Guid? excludingId,
        CancellationToken cancellationToken)
    {
        List<ApprovalTemplate> existing = await dbContext.ApprovalTemplates
            .Where(template => template.DocumentType == documentType
                && template.IsDefault
                && template.Id != excludingId)
            .ToListAsync(cancellationToken);

        foreach (ApprovalTemplate template in existing)
        {
            template.IsDefault = false;
        }
    }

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
