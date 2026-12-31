using Microsoft.EntityFrameworkCore;
using Motee.Application.Organisation;
using Motee.Domain.Organisation;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Organisation;

internal sealed class CostCentreService(MoteeDbContext dbContext, TimeProvider timeProvider)
    : ICostCentreService
{
    public async Task<IReadOnlyList<CostCentreDto>> ListAsync(
        CancellationToken cancellationToken = default) =>
        await Project(dbContext.CostCentres.AsNoTracking().OrderBy(centre => centre.Code))
            .ToListAsync(cancellationToken);

    public Task<CostCentreDto?> GetAsync(Guid id, CancellationToken cancellationToken = default) =>
        Project(dbContext.CostCentres.AsNoTracking().Where(centre => centre.Id == id))
            .FirstOrDefaultAsync(cancellationToken);

    public async Task<CostCentreResult> CreateAsync(
        CostCentreRequest request,
        CancellationToken cancellationToken = default)
    {
        string code = Code(request.Code);

        if (await CodeTakenAsync(code, null, cancellationToken))
        {
            return CostCentreResult.Failed(CostCentreOutcome.DuplicateCode);
        }

        if (!await DepartmentExistsAsync(request.DepartmentId, cancellationToken))
        {
            return CostCentreResult.Failed(CostCentreOutcome.DepartmentNotFound);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        CostCentre centre = new()
        {
            Id = Guid.NewGuid(),
            Code = code,
            Name = request.Name.Trim(),
            BusinessUnit = Trimmed(request.BusinessUnit),
            DepartmentId = request.DepartmentId,
            IsActive = request.IsActive,
            CreatedAt = now,
            UpdatedAt = now,
        };

        // TenantId is stamped by the context from the current tenant.
        dbContext.CostCentres.Add(centre);
        await dbContext.SaveChangesAsync(cancellationToken);

        return CostCentreResult.Ok((await GetAsync(centre.Id, cancellationToken))!);
    }

    public async Task<CostCentreResult> UpdateAsync(
        Guid id,
        CostCentreRequest request,
        CancellationToken cancellationToken = default)
    {
        CostCentre? centre = await dbContext.CostCentres
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);

        if (centre is null)
        {
            return CostCentreResult.Failed(CostCentreOutcome.NotFound);
        }

        string code = Code(request.Code);

        if (await CodeTakenAsync(code, id, cancellationToken))
        {
            return CostCentreResult.Failed(CostCentreOutcome.DuplicateCode);
        }

        if (!await DepartmentExistsAsync(request.DepartmentId, cancellationToken))
        {
            return CostCentreResult.Failed(CostCentreOutcome.DepartmentNotFound);
        }

        // The code is editable even once spend is booked against it, and that is a
        // deliberate risk the tenant owns: finance systems do renumber. Records hold the
        // code as text, so an edit moves their history with it rather than orphaning it,
        // which is the behaviour a rename should have.
        centre.Code = code;
        centre.Name = request.Name.Trim();
        centre.BusinessUnit = Trimmed(request.BusinessUnit);
        centre.DepartmentId = request.DepartmentId;
        centre.IsActive = request.IsActive;
        centre.UpdatedAt = timeProvider.GetUtcNow();

        await dbContext.SaveChangesAsync(cancellationToken);

        return CostCentreResult.Ok((await GetAsync(id, cancellationToken))!);
    }

    public async Task<CostCentreOutcome> DeleteAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        CostCentre? centre = await dbContext.CostCentres
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);

        if (centre is null)
        {
            return CostCentreOutcome.NotFound;
        }

        if (await UsageOfAsync(centre.Code, cancellationToken) > 0)
        {
            return CostCentreOutcome.InUse;
        }

        dbContext.CostCentres.Remove(centre);
        await dbContext.SaveChangesAsync(cancellationToken);

        return CostCentreOutcome.Succeeded;
    }

    // Checked in code as well as by ix_cost_centres_tenant_code so the caller gets a
    // named outcome rather than a DbUpdateException.
    private Task<bool> CodeTakenAsync(
        string code,
        Guid? excludingId,
        CancellationToken cancellationToken) =>
        dbContext.CostCentres
            .Where(centre => centre.Id != excludingId)

            // Ordinal rather than ILIKE: the code is uppercased on write, so two rows
            // differing only in case cannot exist to be compared.
            .AnyAsync(centre => centre.Code == code, cancellationToken);

    private async Task<bool> DepartmentExistsAsync(
        Guid? departmentId,
        CancellationToken cancellationToken) =>
        departmentId is not Guid id
        || await dbContext.Departments.AnyAsync(
            department => department.Id == id, cancellationToken);

    // The three places a code is booked. Counted by code rather than by id because that
    // is what those records hold — the columns predate this list by a long way.
    private async Task<int> UsageOfAsync(string code, CancellationToken cancellationToken) =>
        await dbContext.WorkforceRequests.CountAsync(
            request => request.CostCentreCode == code, cancellationToken)
        + await dbContext.Projects.CountAsync(
            project => project.CostCentreCode == code, cancellationToken)
        + await dbContext.Vacancies.CountAsync(
            vacancy => vacancy.CostCentreCode == code, cancellationToken);

    private IQueryable<CostCentreDto> Project(IQueryable<CostCentre> query) =>
        query.Select(centre => new CostCentreDto
        {
            Id = centre.Id,
            Code = centre.Code,
            Name = centre.Name,
            BusinessUnit = centre.BusinessUnit,
            DepartmentId = centre.DepartmentId,
            DepartmentName = dbContext.Departments
                .Where(department => department.Id == centre.DepartmentId)
                .Select(department => department.Name)
                .FirstOrDefault(),
            IsActive = centre.IsActive,
            UsageCount = dbContext.WorkforceRequests
                    .Count(request => request.CostCentreCode == centre.Code)
                + dbContext.Projects.Count(project => project.CostCentreCode == centre.Code)
                + dbContext.Vacancies.Count(vacancy => vacancy.CostCentreCode == centre.Code),
            CreatedAt = centre.CreatedAt,
            UpdatedAt = centre.UpdatedAt,
        });

    private static string Code(string code) => code.Trim().ToUpperInvariant();

    private static string? Trimmed(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
