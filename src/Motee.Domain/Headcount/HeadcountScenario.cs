using Motee.Domain.Common;

namespace Motee.Domain.Headcount;

// A what-if against the plan: "suppose Engineering grew by twelve and lost ten
// percent to attrition — how many do we hire, and what does that cost?"
//
// Stored, never applied. A scenario has no path into HeadcountPlan, which is
// what makes it a what-if rather than a draft: keeping them in separate tables
// makes writing back impossible instead of merely discouraged.
//
// The projection is not here. The numbers a scenario implies — expected
// leavers, hires required, the cost of them — are worked out by the screen from
// this plus the live board, and a second implementation of that arithmetic here
// would be a second set of numbers to disagree with the first.
public class HeadcountScenario : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public required string Name { get; set; }

    public string? Description { get; set; }

    // The period the scenario is modelled against, in the plan board's own
    // grammar — "Q3 2026" or "FY 2026". Validated with PlanPeriods.IsValid, so
    // a scenario cannot be modelled against a period nothing can parse.
    public required string BasePeriod { get; set; }

    // Read with the scenario, replaced with it, never queried across. jsonb
    // rather than rows of its own for the same reason as a vacancy's
    // application form: nothing filters on it in SQL.
    public List<ScenarioAdjustment> Adjustments { get; set; } = [];

    public Guid? CreatedByUserId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

// One department's assumptions within a scenario.
public sealed record ScenarioAdjustment
{
    // The department by id, not by name. The frontend's draft keyed these on
    // the name, which would silently stop projecting the day somebody renames
    // a department — the scenario would keep an adjustment for "Engineering"
    // that no longer matches anything on the board.
    public required Guid DepartmentId { get; init; }

    // Added, or removed where negative, on top of the department's actual.
    public required int HeadcountChange { get; init; }

    // Expected annual attrition for this department, as a percentage.
    public required decimal AttritionRate { get; init; }

    // Average annual cost of a new hire. Null means nobody has costed hiring
    // here, which the screen falls back on the department's own average for —
    // different from a cost of nothing, which would claim hiring is free.
    public decimal? CostPerHire { get; init; }
}

public static class HeadcountScenarios
{
    public static ScenarioRefusal Check(
        string? name, string? basePeriod, IReadOnlyList<ScenarioAdjustment> adjustments)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return ScenarioRefusal.NameRequired;
        }

        if (!PlanPeriods.IsValid(basePeriod))
        {
            return ScenarioRefusal.PeriodNotUnderstood;
        }

        // Two adjustments for one department is two answers to one question,
        // and the screen would render whichever it read first.
        if (adjustments.Select(row => row.DepartmentId).Distinct().Count() != adjustments.Count)
        {
            return ScenarioRefusal.DepartmentAdjustedTwice;
        }

        foreach (ScenarioAdjustment adjustment in adjustments)
        {
            // Negative is how a scenario models shrinking, so HeadcountChange
            // is deliberately unbounded in that direction.
            if (adjustment.AttritionRate is < 0m or > 100m)
            {
                return ScenarioRefusal.AttritionRateOutOfRange;
            }

            if (adjustment.CostPerHire is decimal cost && cost < 0m)
            {
                return ScenarioRefusal.CostOutOfRange;
            }
        }

        return ScenarioRefusal.None;
    }
}

public enum ScenarioRefusal
{
    None,
    NameRequired,

    // Not "Q3 2026" or "FY 2026".
    PeriodNotUnderstood,

    UnknownDepartment,
    DepartmentAdjustedTwice,
    AttritionRateOutOfRange,
    CostOutOfRange,
}
