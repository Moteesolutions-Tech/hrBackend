using Motee.Domain.Authorization;
using Motee.Domain.Skills;

namespace Motee.Application.Skills;

// The skill catalogue, who holds what, and where the company is short.
public interface ISkillService
{
    Task<IReadOnlyList<SkillDto>> ListAsync(
        bool includeRetired = false,
        CancellationToken cancellationToken = default);

    Task<SkillResult> CreateAsync(
        SkillRequest request,
        CancellationToken cancellationToken = default);

    Task<SkillResult> UpdateAsync(
        Guid id,
        SkillRequest request,
        CancellationToken cancellationToken = default);

    // Retired rather than deleted once anybody has been assessed against it: removing
    // the skill would erase the assessment, and "we used to need this" is a fact worth
    // keeping. A skill nobody holds and no job asks for is deleted outright.
    Task<SkillResult> RemoveAsync(Guid id, CancellationToken cancellationToken = default);

    // Null for an employee out of the viewer's reach, and for one who does not exist.
    Task<IReadOnlyList<EmployeeSkillDto>?> ForEmployeeAsync(
        Viewer viewer,
        Guid employeeId,
        CancellationToken cancellationToken = default);

    // Replaced wholesale, which is what the assessment screen does: it submits the list
    // it is holding. Patching one at a time would make a removal indistinguishable from
    // an omission.
    Task<EmployeeSkillResult> SaveForEmployeeAsync(
        Viewer viewer,
        Guid employeeId,
        IReadOnlyList<EmployeeSkillRequest> skills,
        CancellationToken cancellationToken = default);

    // Where the company is short, narrowed to what the viewer can see. A
    // department-scoped manager gets their own departments' shortfall rather than the
    // company's, because the company's is a fact about people they cannot read.
    Task<IReadOnlyList<SkillGap>> GapAsync(
        Viewer viewer,
        SkillGapQuery query,
        CancellationToken cancellationToken = default);
}

public enum SkillOutcome
{
    Succeeded,
    NotFound,
    EmployeeNotFound,
    NameRequired,

    // Two skills with one name would split the gap figure in half.
    DuplicateName,

    // The same skill twice in one employee's list.
    DuplicateSkill,

    // A skill id nobody's catalogue holds.
    UnknownSkill,

    // Retired instead of deleted, because somebody has been assessed against it or a
    // job asks for it. Not a failure — the caller is told which happened.
    Retired,
}

public sealed record SkillRequest
{
    public required string Name { get; init; }

    public SkillCategory Category { get; init; } = SkillCategory.Technical;

    public string? Description { get; init; }

    public bool IsActive { get; init; } = true;
}

public sealed record SkillDto
{
    public required Guid Id { get; init; }

    public required string Name { get; init; }

    public required SkillCategory Category { get; init; }

    public string? Description { get; init; }

    public required bool IsActive { get; init; }

    // How many people hold it and how many jobs ask for it, so the catalogue screen can
    // say what a skill is costing before somebody tries to remove it.
    public required int HeldByCount { get; init; }

    public required int RequiredByPositionCount { get; init; }
}

public sealed record EmployeeSkillRequest
{
    public required Guid SkillId { get; init; }

    public SkillProficiency Proficiency { get; init; } = SkillProficiency.Working;

    public DateOnly? LastAssessedOn { get; init; }

    public string? Notes { get; init; }
}

public sealed record EmployeeSkillDto
{
    // This row's own id, which is not the skill's.
    //
    // Needed because a record change request names the row it is about by RecordId, and
    // for a skill that is EmployeeSkill.Id. Without it an employee could ask to add a
    // skill and never to change or remove one — the approval path for both was already
    // there, with nothing a client could address it by. Qualifications, languages and
    // aspirations have always returned theirs; this list differed only because its DTO
    // lives here rather than beside them on IEmployeeProfileRecordService.
    public required Guid Id { get; init; }

    public required Guid SkillId { get; init; }

    public required string Skill { get; init; }

    public required SkillCategory Category { get; init; }

    public required SkillProficiency Proficiency { get; init; }

    public DateOnly? LastAssessedOn { get; init; }

    // Derived, not stored: an assessment nobody has revisited inside the window is not
    // wrong but is not current either, and a succession plan built on four-year-old
    // assessments is a plan about people who have since changed job twice.
    public required bool Stale { get; init; }

    public string? Notes { get; init; }
}

public sealed record SkillGapQuery
{
    public Guid? DepartmentId { get; init; }

    public Guid? PositionId { get; init; }

    public SkillCategory? Category { get; init; }

    // Essential requirements only. A gap in an essential skill is a hiring problem; a
    // gap in a desirable one is a training plan, and mixing them makes the list
    // unusable for either.
    public bool EssentialOnly { get; init; }
}

public sealed record SkillResult
{
    public required SkillOutcome Outcome { get; init; }

    public SkillDto? Skill { get; init; }

    public string? Offending { get; init; }

    public bool Succeeded =>
        Outcome is SkillOutcome.Succeeded or SkillOutcome.Retired;

    public static SkillResult Failed(SkillOutcome outcome, string? offending = null) =>
        new() { Outcome = outcome, Offending = offending };

    public static SkillResult Ok(SkillDto skill, SkillOutcome outcome = SkillOutcome.Succeeded) =>
        new() { Outcome = outcome, Skill = skill };
}

public sealed record EmployeeSkillResult
{
    public required SkillOutcome Outcome { get; init; }

    public IReadOnlyList<EmployeeSkillDto>? Skills { get; init; }

    public string? Offending { get; init; }

    public bool Succeeded => Outcome == SkillOutcome.Succeeded;

    public static EmployeeSkillResult Failed(SkillOutcome outcome, string? offending = null) =>
        new() { Outcome = outcome, Offending = offending };

    public static EmployeeSkillResult Ok(IReadOnlyList<EmployeeSkillDto> skills) =>
        new() { Outcome = SkillOutcome.Succeeded, Skills = skills };
}
