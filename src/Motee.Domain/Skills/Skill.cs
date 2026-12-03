using Motee.Domain.Common;

namespace Motee.Domain.Skills;

// What people can do, what the company needs them to be able to do, and the distance
// between the two.
//
// Three facts rather than one table, because they have different owners. The catalogue
// is a company list somebody curates. An employee's proficiency is an assessment of a
// person. A position's requirement is a statement about a job. Collapsing any two of
// them would mean editing one to change the other.

public enum SkillCategory
{
    Technical,
    Leadership,
    Communication,

    // Knowledge of the business the company is in, as distinct from the tools it uses.
    Domain,

    Tools,
}

// How well somebody can do it. Five levels, because that is what the assessment form
// offers and because fewer cannot distinguish "can do it with help" from "can teach
// it" — which is the distinction a succession plan turns on.
public enum SkillProficiency
{
    Awareness = 1,
    Working = 2,
    Practitioner = 3,
    Advanced = 4,
    Expert = 5,
}

// How badly a skill is short. Derived from coverage, never stored: a gap changes every
// time somebody is hired, assessed or leaves, and a stored severity is a number that
// was true once.
public enum SkillGapSeverity
{
    Critical,
    Moderate,
    Adequate,
}

public class Skill : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public required string Name { get; set; }

    public SkillCategory Category { get; set; } = SkillCategory.Technical;

    public string? Description { get; set; }

    // Retired rather than deleted once anybody has been assessed against it: removing
    // the skill would erase the assessment, and "we used to need this" is a fact worth
    // keeping.
    public bool IsActive { get; set; } = true;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

public class EmployeeSkill : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid EmployeeId { get; set; }

    public Guid SkillId { get; set; }

    public SkillProficiency Proficiency { get; set; } = SkillProficiency.Working;

    // When somebody last checked. An assessment from four years ago is a claim about a
    // person who has since changed job twice, and the date is what lets a screen say so.
    public DateOnly? LastAssessedOn { get; set; }

    public string? Notes { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

// A skill a job needs, and the level it needs it at.
//
// Against the position rather than the employee, which is what makes a gap computable:
// a requirement that lived on people could only ever describe who is here, never what
// is missing.
public class PositionSkill : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid PositionId { get; set; }

    public Guid SkillId { get; set; }

    public SkillProficiency Minimum { get; set; } = SkillProficiency.Working;

    // A skill the job wants but can train. Counted separately, because a gap in an
    // essential skill is a hiring problem and a gap in a desirable one is a training
    // plan.
    public bool Essential { get; set; } = true;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

// One skill's shortfall, as at now.
public sealed record SkillGap
{
    public required Guid SkillId { get; init; }

    public required string Skill { get; init; }

    public required SkillCategory Category { get; init; }

    // The bar used to decide who counts as available: the highest level any requiring
    // position demands.
    public required SkillProficiency RequiredProficiency { get; init; }

    // How many seats need it, counting a position's whole headcount.
    public required int RequiredCount { get; init; }

    public required int AvailableCount { get; init; }

    public required int GapCount { get; init; }

    public required int CoveragePercent { get; init; }

    public required SkillGapSeverity Severity { get; init; }
}

public static class Skills
{
    // Coverage thresholds. Half is the line between a shortfall somebody is managing
    // and one they are not; three quarters is the line between managing it and being
    // comfortable. Named rather than inlined because they are a judgement, and a tenant
    // arguing with the colours should be arguing with these.
    private const int ModerateCoverage = 50;
    private const int AdequateCoverage = 75;

    // One skill's gap from the two counts.
    //
    // Nothing required means nothing missing — not a division by zero, and not a
    // hundred per cent covered either. A skill nobody's job asks for is simply not a
    // gap, however few people have it.
    public static SkillGap GapFor(
        Guid skillId,
        string name,
        SkillCategory category,
        SkillProficiency requiredProficiency,
        int requiredCount,
        int availableCount)
    {
        int required = Math.Max(0, requiredCount);
        int available = Math.Max(0, availableCount);

        // Capped at the requirement. Six people holding a skill five seats need is not
        // 120% coverage, and letting it read that way makes a company look as though it
        // could lose one of them without consequence.
        int covered = Math.Min(available, required);

        int coverage = required == 0 ? 100 : (int)Math.Round(covered * 100m / required);

        return new SkillGap
        {
            SkillId = skillId,
            Skill = name,
            Category = category,
            RequiredProficiency = requiredProficiency,
            RequiredCount = required,
            AvailableCount = available,
            GapCount = Math.Max(0, required - available),
            CoveragePercent = coverage,
            Severity = SeverityFor(coverage),
        };
    }

    public static SkillGapSeverity SeverityFor(int coveragePercent) => coveragePercent switch
    {
        >= AdequateCoverage => SkillGapSeverity.Adequate,
        >= ModerateCoverage => SkillGapSeverity.Moderate,
        _ => SkillGapSeverity.Critical,
    };

    // Whether somebody's proficiency clears a required level.
    public static bool Meets(SkillProficiency held, SkillProficiency required) =>
        held >= required;

    // The bar for a skill: the highest level any requiring position demands.
    //
    // Conservative on purpose. Where one job needs Expert and another Working, counting
    // everybody at Working as available would claim coverage the Expert role does not
    // have — and a skills gap is the safer thing to overstate, because overstating it
    // prompts hiring while understating it hides a shortfall nobody is managing.
    public static SkillProficiency BarFor(IEnumerable<SkillProficiency> demanded)
    {
        SkillProficiency bar = SkillProficiency.Awareness;

        foreach (SkillProficiency level in demanded)
        {
            if (level > bar)
            {
                bar = level;
            }
        }

        return bar;
    }

    // An assessment nobody has revisited inside the window. Not wrong, but not current
    // either, and a succession plan built on four-year-old assessments is a plan about
    // people who have since changed job twice.
    public static bool IsStale(DateOnly? lastAssessedOn, DateOnly asOf, int afterMonths) =>
        lastAssessedOn is not DateOnly assessed
        || assessed < asOf.AddMonths(-Math.Max(1, afterMonths));
}
