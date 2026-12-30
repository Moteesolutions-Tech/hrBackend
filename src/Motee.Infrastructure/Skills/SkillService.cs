using Microsoft.EntityFrameworkCore;
using Motee.Application.Skills;
using Motee.Application.Tenancy;
using Motee.Domain.Authorization;
using Motee.Domain.Skills;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Authorization;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Skills;

// The skill catalogue, who holds what, and where the company is short.
//
// The gap is the interesting half. Nothing about it is stored: coverage changes every
// time anybody is hired, assessed or leaves, so a stored severity is a number that was
// true once. It is computed from three counts — what the jobs ask for, at what level,
// and who clears that bar — and narrowed to the viewer, because a company-wide
// shortfall is a fact about people a department-scoped manager cannot read.
internal sealed class SkillService(
    MoteeDbContext dbContext,
    EmployeeReach reach,
    ICurrentTenant currentTenant,
    TimeProvider timeProvider) : ISkillService
{
    // How long an assessment stays current. Eighteen months: long enough that nobody is
    // re-assessing constantly, short enough that a skill somebody learned two jobs ago
    // does not read as today's capability.
    private const int StaleAfterMonths = 18;

    public async Task<IReadOnlyList<SkillDto>> ListAsync(
        bool includeRetired = false,
        CancellationToken cancellationToken = default)
    {
        List<Skill> skills = await dbContext.Skills
            .AsNoTracking()
            .Where(skill => includeRetired || skill.IsActive)
            .OrderBy(skill => skill.Category)
            .ThenBy(skill => skill.Name)
            .ToListAsync(cancellationToken);

        if (skills.Count == 0)
        {
            return [];
        }

        List<Guid> ids = [.. skills.Select(skill => skill.Id)];

        // Counted so the catalogue screen can say what a skill is costing before
        // somebody tries to remove it and is told it was retired instead.
        Dictionary<Guid, int> held = await dbContext.EmployeeSkills
            .AsNoTracking()
            .Where(row => ids.Contains(row.SkillId))
            .GroupBy(row => row.SkillId)
            .Select(group => new { SkillId = group.Key, Count = group.Count() })
            .ToDictionaryAsync(row => row.SkillId, row => row.Count, cancellationToken);

        Dictionary<Guid, int> required = await dbContext.PositionSkills
            .AsNoTracking()
            .Where(row => ids.Contains(row.SkillId))
            .GroupBy(row => row.SkillId)
            .Select(group => new { SkillId = group.Key, Count = group.Count() })
            .ToDictionaryAsync(row => row.SkillId, row => row.Count, cancellationToken);

        return
        [
            .. skills.Select(skill => new SkillDto
            {
                Id = skill.Id,
                Name = skill.Name,
                Category = skill.Category,
                Description = skill.Description,
                IsActive = skill.IsActive,
                HeldByCount = held.GetValueOrDefault(skill.Id),
                RequiredByPositionCount = required.GetValueOrDefault(skill.Id),
            }),
        ];
    }

    public async Task<SkillResult> CreateAsync(
        SkillRequest request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            return SkillResult.Failed(SkillOutcome.NameRequired);
        }

        string name = request.Name.Trim();

        if (await ExistsAsync(name, null, cancellationToken))
        {
            return SkillResult.Failed(SkillOutcome.DuplicateName, name);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        Skill skill = new()
        {
            Id = Guid.NewGuid(),
            Name = name,
            Category = request.Category,
            Description = Trimmed(request.Description),
            IsActive = request.IsActive,
            CreatedAt = now,
            UpdatedAt = now,
        };

        dbContext.Skills.Add(skill);

        await dbContext.SaveChangesAsync(cancellationToken);

        return SkillResult.Ok(await DescribeAsync(skill, cancellationToken));
    }

    public async Task<SkillResult> UpdateAsync(
        Guid id,
        SkillRequest request,
        CancellationToken cancellationToken = default)
    {
        Skill? skill = await dbContext.Skills
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);

        if (skill is null)
        {
            return SkillResult.Failed(SkillOutcome.NotFound);
        }

        if (string.IsNullOrWhiteSpace(request.Name))
        {
            return SkillResult.Failed(SkillOutcome.NameRequired);
        }

        string name = request.Name.Trim();

        if (await ExistsAsync(name, id, cancellationToken))
        {
            return SkillResult.Failed(SkillOutcome.DuplicateName, name);
        }

        skill.Name = name;
        skill.Category = request.Category;
        skill.Description = Trimmed(request.Description);
        skill.IsActive = request.IsActive;
        skill.UpdatedAt = timeProvider.GetUtcNow();

        await dbContext.SaveChangesAsync(cancellationToken);

        return SkillResult.Ok(await DescribeAsync(skill, cancellationToken));
    }

    public async Task<SkillResult> RemoveAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        Skill? skill = await dbContext.Skills
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);

        if (skill is null)
        {
            return SkillResult.Failed(SkillOutcome.NotFound);
        }

        bool inUse = await dbContext.EmployeeSkills
            .AnyAsync(row => row.SkillId == id, cancellationToken)
            || await dbContext.PositionSkills
                .AnyAsync(row => row.SkillId == id, cancellationToken);

        // Retired rather than deleted where anybody has been assessed against it or a
        // job asks for it: deleting would erase the assessment, and the database refuses
        // it anyway. The caller is told which happened rather than left to guess why the
        // skill is still listed.
        if (inUse)
        {
            skill.IsActive = false;
            skill.UpdatedAt = timeProvider.GetUtcNow();

            await dbContext.SaveChangesAsync(cancellationToken);

            return SkillResult.Ok(
                await DescribeAsync(skill, cancellationToken), SkillOutcome.Retired);
        }

        dbContext.Skills.Remove(skill);

        await dbContext.SaveChangesAsync(cancellationToken);

        return SkillResult.Ok(new SkillDto
        {
            Id = skill.Id,
            Name = skill.Name,
            Category = skill.Category,
            Description = skill.Description,
            IsActive = false,
            HeldByCount = 0,
            RequiredByPositionCount = 0,
        });
    }

    // ── an employee's skills ────────────────────────────────────────────────

    public async Task<IReadOnlyList<EmployeeSkillDto>?> ForEmployeeAsync(
        Viewer viewer,
        Guid employeeId,
        CancellationToken cancellationToken = default)
    {
        if (!await CanSeeAsync(viewer, employeeId, cancellationToken))
        {
            return null;
        }

        DateOnly today = await TodayAsync(cancellationToken);

        var rows = await dbContext.EmployeeSkills
            .AsNoTracking()
            .Where(row => row.EmployeeId == employeeId)
            .Join(
                dbContext.Skills,
                row => row.SkillId,
                skill => skill.Id,
                (row, skill) => new
                {
                    row.Id,
                    row.SkillId,
                    skill.Name,
                    skill.Category,
                    row.Proficiency,
                    row.LastAssessedOn,
                    row.Notes,
                })
            .ToListAsync(cancellationToken);

        return
        [
            .. rows
                .OrderBy(row => row.Category)
                .ThenByDescending(row => row.Proficiency)
                .ThenBy(row => row.Name)
                .Select(row => new EmployeeSkillDto
                {
                    Id = row.Id,
                    SkillId = row.SkillId,
                    Skill = row.Name,
                    Category = row.Category,
                    Proficiency = row.Proficiency,
                    LastAssessedOn = row.LastAssessedOn,
                    Stale = Domain.Skills.Skills.IsStale(
                        row.LastAssessedOn, today, StaleAfterMonths),
                    Notes = row.Notes,
                }),
        ];
    }

    public async Task<EmployeeSkillResult> SaveForEmployeeAsync(
        Viewer viewer,
        Guid employeeId,
        IReadOnlyList<EmployeeSkillRequest> skills,
        CancellationToken cancellationToken = default)
    {
        if (!await CanSeeAsync(viewer, employeeId, cancellationToken))
        {
            return EmployeeSkillResult.Failed(SkillOutcome.EmployeeNotFound);
        }

        HashSet<Guid> seen = [];

        foreach (EmployeeSkillRequest skill in skills)
        {
            // The same skill twice would make "how good is Ada at this" a question with
            // two answers, and the unique index refuses it anyway.
            if (!seen.Add(skill.SkillId))
            {
                return EmployeeSkillResult.Failed(
                    SkillOutcome.DuplicateSkill, skill.SkillId.ToString());
            }
        }

        if (seen.Count > 0)
        {
            int known = await dbContext.Skills
                .CountAsync(skill => seen.Contains(skill.Id), cancellationToken);

            if (known != seen.Count)
            {
                return EmployeeSkillResult.Failed(SkillOutcome.UnknownSkill);
            }
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        // Replaced wholesale, which is what the assessment screen does: it submits the
        // list it is holding, and patching one at a time would make a removal
        // indistinguishable from an omission.
        List<EmployeeSkill> existing = await dbContext.EmployeeSkills
            .Where(row => row.EmployeeId == employeeId)
            .ToListAsync(cancellationToken);

        // Matched by SkillId, so a holding that survives the save keeps its row.
        //
        // This used to delete every row and insert new ones with fresh guids, untouched
        // skills included. A pending change request names the row it is about by
        // RecordId, which for a skill is EmployeeSkill.Id — so adding any unrelated
        // skill to somebody renumbered the row their request was about and the approval
        // could no longer find it. The employee still held the skill; the request was
        // simply unanswerable.
        //
        // Removing a skill and adding it back is still a new row, and deliberately: a
        // request raised against the first holding must not silently apply to a second.
        Dictionary<Guid, EmployeeSkill> bySkill = existing
            .GroupBy(row => row.SkillId)
            .ToDictionary(group => group.Key, group => group.First());

        List<EmployeeSkill> kept = [];

        foreach (EmployeeSkillRequest skill in skills)
        {
            if (!bySkill.TryGetValue(skill.SkillId, out EmployeeSkill? row))
            {
                row = new EmployeeSkill
                {
                    Id = Guid.NewGuid(),
                    EmployeeId = employeeId,
                    SkillId = skill.SkillId,
                    CreatedAt = now,
                };

                dbContext.EmployeeSkills.Add(row);
            }

            row.Proficiency = skill.Proficiency;
            row.LastAssessedOn = skill.LastAssessedOn;
            row.Notes = Trimmed(skill.Notes);
            row.UpdatedAt = now;

            kept.Add(row);
        }

        dbContext.EmployeeSkills.RemoveRange(existing.Except(kept));

        await dbContext.SaveChangesAsync(cancellationToken);

        return EmployeeSkillResult.Ok(
            (await ForEmployeeAsync(viewer, employeeId, cancellationToken))!);
    }

    // ── the gap ─────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<SkillGap>> GapAsync(
        Viewer viewer,
        SkillGapQuery query,
        CancellationToken cancellationToken = default)
    {
        // What the jobs ask for. Active positions only: a retired job's requirements are
        // not a shortfall, they are history.
        var demands = await dbContext.PositionSkills
            .AsNoTracking()
            .Where(row => !query.EssentialOnly || row.Essential)
            .Join(
                dbContext.Positions.Where(position => position.IsActive),
                row => row.PositionId,
                position => position.Id,
                (row, position) => new
                {
                    row.SkillId,
                    row.Minimum,
                    row.Essential,
                    position.Id,
                    position.DepartmentId,
                    position.Headcount,
                })
            .Where(row => query.DepartmentId == null || row.DepartmentId == query.DepartmentId)
            .Where(row => query.PositionId == null || row.Id == query.PositionId)
            .ToListAsync(cancellationToken);

        if (demands.Count == 0)
        {
            return [];
        }

        List<Guid> skillIds = [.. demands.Select(row => row.SkillId).Distinct()];

        Dictionary<Guid, Skill> catalogue = await dbContext.Skills
            .AsNoTracking()
            .Where(skill => skillIds.Contains(skill.Id))
            .Where(skill => query.Category == null || skill.Category == query.Category)
            .ToDictionaryAsync(skill => skill.Id, cancellationToken);

        // Who holds them, narrowed to the viewer's reach. A company-wide shortfall is a
        // fact about people a department-scoped manager cannot read, so their figure is
        // their own departments' rather than everybody's.
        IQueryable<EmployeeSkill> holdings = dbContext.EmployeeSkills
            .AsNoTracking()
            .Where(row => skillIds.Contains(row.SkillId));

        if (!viewer.ReachesEveryone)
        {
            IQueryable<Guid> reachable = reach.IdsOf(viewer);
            holdings = holdings.Where(row => reachable.Contains(row.EmployeeId));
        }

        var held = await holdings
            .Select(row => new { row.SkillId, row.EmployeeId, row.Proficiency })
            .ToListAsync(cancellationToken);

        List<SkillGap> gaps = [];

        foreach (Guid skillId in skillIds)
        {
            if (!catalogue.TryGetValue(skillId, out Skill? skill))
            {
                continue;
            }

            var forSkill = demands.Where(row => row.SkillId == skillId).ToList();

            SkillProficiency bar = Domain.Skills.Skills.BarFor(
                forSkill.Select(row => row.Minimum));

            // A job's whole headcount, so four seats needing a skill count as four.
            // Distinct by position, because a position can appear once per demand row
            // and counting its headcount twice would double the shortfall.
            int required = forSkill
                .GroupBy(row => row.Id)
                .Sum(group => Math.Max(0, group.First().Headcount));

            int available = held
                .Where(row => row.SkillId == skillId
                    && Domain.Skills.Skills.Meets(row.Proficiency, bar))
                .Select(row => row.EmployeeId)
                .Distinct()
                .Count();

            gaps.Add(Domain.Skills.Skills.GapFor(
                skillId, skill.Name, skill.Category, bar, required, available));
        }

        // Worst first, which is the order somebody acts in.
        return
        [
            .. gaps
                .OrderBy(gap => gap.CoveragePercent)
                .ThenByDescending(gap => gap.GapCount)
                .ThenBy(gap => gap.Skill),
        ];
    }

    // ── shared ──────────────────────────────────────────────────────────────

    private async Task<bool> CanSeeAsync(
        Viewer viewer,
        Guid employeeId,
        CancellationToken cancellationToken) =>
        await reach.ReachesAsync(viewer, employeeId, cancellationToken)
        && await dbContext.Employees
            .AnyAsync(employee => employee.Id == employeeId, cancellationToken);

    private Task<bool> ExistsAsync(
        string name,
        Guid? excluding,
        CancellationToken cancellationToken) =>
        dbContext.Skills.AnyAsync(
            skill => skill.Id != excluding
                && EF.Functions.ILike(skill.Name, Escaped(name), "\\"),
            cancellationToken);

    private async Task<SkillDto> DescribeAsync(Skill skill, CancellationToken cancellationToken)
        => new()
        {
            Id = skill.Id,
            Name = skill.Name,
            Category = skill.Category,
            Description = skill.Description,
            IsActive = skill.IsActive,
            HeldByCount = await dbContext.EmployeeSkills
                .CountAsync(row => row.SkillId == skill.Id, cancellationToken),
            RequiredByPositionCount = await dbContext.PositionSkills
                .CountAsync(row => row.SkillId == skill.Id, cancellationToken),
        };

    private static string? Trimmed(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    // A literal, not a pattern: a skill called "C_" must not match "C#".
    private static string Escaped(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);

    private async Task<DateOnly> TodayAsync(CancellationToken cancellationToken)
    {
        if (currentTenant.TenantId is not Guid tenantId)
        {
            return DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);
        }

        TenantSettings? settings = await dbContext.Tenants
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Where(tenant => tenant.Id == tenantId)
            .Select(tenant => tenant.Settings)
            .FirstOrDefaultAsync(cancellationToken);

        return TenantClock.DayOf(timeProvider.GetUtcNow(), settings?.TimeZoneId);
    }
}
