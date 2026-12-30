using Microsoft.EntityFrameworkCore;
using Motee.Application.Common;
using Motee.Application.Headcount;
using Motee.Application.Tenancy;
using Motee.Domain.Headcount;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Headcount;

// Storage for what-ifs, and deliberately nothing more.
//
// Every adjustment is checked against a department this company actually has.
// Without that a scenario could name a department that does not exist — or one
// belonging to somebody else — and the screen would render a row with a blank
// name against numbers nobody can account for.
internal sealed class HeadcountScenarioService(
    MoteeDbContext dbContext,
    ICurrentTenant currentTenant,
    IRequestContext requestContext,
    TimeProvider timeProvider) : IHeadcountScenarioService
{
    public async Task<IReadOnlyList<ScenarioDto>> ListAsync(
        CancellationToken cancellationToken = default)
    {
        List<HeadcountScenario> scenarios = await dbContext.HeadcountScenarios
            .AsNoTracking()
            .OrderByDescending(scenario => scenario.CreatedAt)
            .ThenByDescending(scenario => scenario.Id)
            .ToListAsync(cancellationToken);

        return await DescribeAsync(scenarios, cancellationToken);
    }

    public async Task<ScenarioResult> SaveAsync(
        ScenarioRequest request,
        CancellationToken cancellationToken = default)
    {
        List<ScenarioAdjustment> adjustments = Adjustments(request);

        if (await CheckAsync(request, adjustments, cancellationToken) is ScenarioRefusal refused)
        {
            return ScenarioResult.Refused(refused);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        HeadcountScenario scenario = new()
        {
            Id = Guid.NewGuid(),
            TenantId = currentTenant.TenantId ?? Guid.Empty,
            Name = request.Name.Trim(),
            Description = Blank(request.Description),
            BasePeriod = request.BasePeriod,
            Adjustments = adjustments,
            CreatedByUserId = UserId(),
            CreatedAt = now,
            UpdatedAt = now,
        };

        dbContext.HeadcountScenarios.Add(scenario);

        await dbContext.SaveChangesAsync(cancellationToken);

        return ScenarioResult.Ok(await DescribeOneAsync(scenario, cancellationToken));
    }

    public async Task<ScenarioResult> UpdateAsync(
        Guid id,
        ScenarioRequest request,
        CancellationToken cancellationToken = default)
    {
        HeadcountScenario? scenario = await dbContext.HeadcountScenarios
            .FirstOrDefaultAsync(row => row.Id == id, cancellationToken);

        if (scenario is null)
        {
            return ScenarioResult.NotFound();
        }

        List<ScenarioAdjustment> adjustments = Adjustments(request);

        if (await CheckAsync(request, adjustments, cancellationToken) is ScenarioRefusal refused)
        {
            return ScenarioResult.Refused(refused);
        }

        scenario.Name = request.Name.Trim();
        scenario.Description = Blank(request.Description);
        scenario.BasePeriod = request.BasePeriod;

        // Replaced whole. A department left out of the new list is one no
        // longer adjusted, and merging instead would make removing an
        // adjustment impossible to express.
        scenario.Adjustments = adjustments;

        // CreatedAt and CreatedByUserId are left alone: revising an assumption
        // does not make the reviser its author.
        scenario.UpdatedAt = timeProvider.GetUtcNow();

        await dbContext.SaveChangesAsync(cancellationToken);

        return ScenarioResult.Ok(await DescribeOneAsync(scenario, cancellationToken));
    }

    public async Task<ScenarioOutcome> DeleteAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        HeadcountScenario? scenario = await dbContext.HeadcountScenarios
            .FirstOrDefaultAsync(row => row.Id == id, cancellationToken);

        if (scenario is null)
        {
            return ScenarioOutcome.NotFound;
        }

        dbContext.HeadcountScenarios.Remove(scenario);

        await dbContext.SaveChangesAsync(cancellationToken);

        return ScenarioOutcome.Succeeded;
    }

    // ── checking ────────────────────────────────────────────────────────────

    private async Task<ScenarioRefusal?> CheckAsync(
        ScenarioRequest request,
        List<ScenarioAdjustment> adjustments,
        CancellationToken cancellationToken)
    {
        ScenarioRefusal refusal = HeadcountScenarios.Check(
            request.Name, request.BasePeriod, adjustments);

        if (refusal != ScenarioRefusal.None)
        {
            return refusal;
        }

        if (adjustments.Count == 0)
        {
            return null;
        }

        List<Guid> wanted = [.. adjustments.Select(adjustment => adjustment.DepartmentId)];

        // Through the tenant filter, so another company's department is
        // unknown here in exactly the same way as one that does not exist.
        int found = await dbContext.Departments
            .AsNoTracking()
            .CountAsync(department => wanted.Contains(department.Id), cancellationToken);

        return found == wanted.Count ? null : ScenarioRefusal.UnknownDepartment;
    }

    // ── describing ──────────────────────────────────────────────────────────

    private async Task<ScenarioDto> DescribeOneAsync(
        HeadcountScenario scenario, CancellationToken cancellationToken) =>
        (await DescribeAsync([scenario], cancellationToken))[0];

    private async Task<IReadOnlyList<ScenarioDto>> DescribeAsync(
        List<HeadcountScenario> scenarios,
        CancellationToken cancellationToken)
    {
        if (scenarios.Count == 0)
        {
            return [];
        }

        List<Guid> departmentIds = [.. scenarios
            .SelectMany(scenario => scenario.Adjustments)
            .Select(adjustment => adjustment.DepartmentId)
            .Distinct()];

        Dictionary<Guid, string> departments = await dbContext.Departments
            .AsNoTracking()
            .Where(department => departmentIds.Contains(department.Id))
            .ToDictionaryAsync(
                department => department.Id,
                department => department.Name,
                cancellationToken);

        Dictionary<Guid, string> authors = await AuthorsAsync(scenarios, cancellationToken);

        return
        [
            .. scenarios.Select(scenario => new ScenarioDto
            {
                Id = scenario.Id,
                Name = scenario.Name,
                Description = scenario.Description,
                BasePeriod = scenario.BasePeriod,
                Adjustments =
                [
                    .. scenario.Adjustments.Select(adjustment => new ScenarioAdjustmentDto
                    {
                        DepartmentId = adjustment.DepartmentId,

                        // Empty rather than absent where the department has
                        // been deleted since: the numbers are still a fact
                        // about the scenario, and dropping the row would make
                        // a saved scenario quietly lose an assumption.
                        DepartmentName = departments.GetValueOrDefault(
                            adjustment.DepartmentId, string.Empty),

                        HeadcountChange = adjustment.HeadcountChange,
                        AttritionRate = adjustment.AttritionRate,
                        CostPerHire = adjustment.CostPerHire,
                    }),
                ],
                CreatedBy = scenario.CreatedByUserId is Guid author
                    ? authors.GetValueOrDefault(author)
                    : null,
                CreatedAt = scenario.CreatedAt,
                UpdatedAt = scenario.UpdatedAt,
            }),
        ];
    }

    // Users are not tenant-scoped — login has to find an account before there
    // is a tenant to scope to — so this needs its own tenant clause.
    private async Task<Dictionary<Guid, string>> AuthorsAsync(
        List<HeadcountScenario> scenarios,
        CancellationToken cancellationToken)
    {
        List<Guid> ids = [.. scenarios
            .Select(scenario => scenario.CreatedByUserId)
            .OfType<Guid>()
            .Distinct()];

        if (ids.Count == 0)
        {
            return [];
        }

        Guid tenantId = scenarios[0].TenantId;

        IQueryable<Guid> here = dbContext.TenantMemberships
            .AsNoTracking()
            .Where(membership => membership.TenantId == tenantId)
            .Select(membership => membership.UserId);

        return await dbContext.Users
            .AsNoTracking()
            .Where(user => here.Contains(user.Id) && ids.Contains(user.Id))
            .ToDictionaryAsync(
                user => user.Id,
                user => (user.FirstName + " " + user.LastName).Trim(),
                cancellationToken);
    }

    private static List<ScenarioAdjustment> Adjustments(ScenarioRequest request) =>
    [
        .. request.Adjustments.Select(adjustment => new ScenarioAdjustment
        {
            DepartmentId = adjustment.DepartmentId,
            HeadcountChange = adjustment.HeadcountChange,
            AttritionRate = adjustment.AttritionRate,
            CostPerHire = adjustment.CostPerHire,
        }),
    ];

    private static string? Blank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private Guid? UserId() =>
        Guid.TryParse(requestContext.UserId, out Guid userId) ? userId : null;
}
