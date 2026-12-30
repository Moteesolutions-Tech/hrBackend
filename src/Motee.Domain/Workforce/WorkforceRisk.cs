using Motee.Domain.Workflows;

namespace Motee.Domain.Workforce;

// Workforce Risk & Action Management.
//
// A risk is detected, never typed in. Every rule below is a pure function of the records
// the company already holds, so a risk cannot drift from the thing it describes, and its
// id is deterministic — which is what lets a re-detection find the record HR wrote
// against it instead of producing a second row.
//
// What HR does about a risk — the amended recommendation, the action plan, the outcome —
// is the only part that is stored. See WorkforceRiskRecord.
//
// Rules recommend; they never act. Nothing here changes an employment record.

// The three kinds, so HR is not handed a wall of identical warnings.
public enum RiskKind
{
    // Something has already gone wrong.
    ExistingProblem,

    // The evidence suggests a problem may occur or worsen.
    EmergingRisk,

    // Below target, with no immediate exposure.
    Improvement,
}

// A finding read straight off the records is never shown the same way as a projection
// from a trend. Governance asked for the distinction in as many words.
public enum RiskBasis
{
    Actual,
    Forecast,
}

public enum RiskCategory
{
    Compliance,
    Absence,
    Attendance,
    Performance,
    Learning,
    Staffing,
    Workload,
}

public enum RiskScope
{
    Employee,
    Branch,
    Organisation,
}

public enum RiskMetricUnit
{
    Percent,
    Count,
    Score,
}

public sealed record RiskEvidence
{
    public required string Label { get; init; }

    public required string Value { get; init; }
}

public sealed record RiskPersonRef
{
    public required Guid Id { get; init; }

    public required string Name { get; init; }
}

public sealed record RiskAffected
{
    public required RiskScope Scope { get; init; }

    // Employee or branch ids, depending on the scope.
    public required IReadOnlyList<Guid> Ids { get; init; }

    // "Arjun Taylor", or "Manchester branch".
    public required string Label { get; init; }

    public required int Count { get; init; }

    public Guid? BranchId { get; init; }

    public string? BranchName { get; init; }

    public string? DepartmentName { get; init; }

    // Named people behind the risk, so the screen can link to their records. Left off a
    // branch risk covering a large site: a list of two hundred names is not evidence.
    public IReadOnlyList<RiskPersonRef>? People { get; init; }
}

// The measured value behind a risk, where there is one. Read again at closure so
// "improvements achieved" is a before and after rather than a claim.
public sealed record RiskMetric
{
    public required string Label { get; init; }

    public required decimal Value { get; init; }

    public decimal? Target { get; init; }

    public required RiskMetricUnit Unit { get; init; }
}

// One detection, rebuilt from the records every time it is read.
public sealed record DetectedRisk
{
    // "{ruleId}:{scopeId}", and for an indicator "{ruleId}:{branchId}:{kpi}". Stable, so
    // a re-detection lines up with the record HR wrote against it.
    public required string Id { get; init; }

    public required string RuleId { get; init; }

    public required RiskKind Kind { get; init; }

    public required RiskBasis Basis { get; init; }

    public required RiskCategory Category { get; init; }

    public required WorkflowTaskPriority Priority { get; init; }

    public required string Title { get; init; }

    public required IReadOnlyList<RiskEvidence> Evidence { get; init; }

    public required RiskAffected Affected { get; init; }

    // What could happen if nothing is done.
    public required string Impact { get; init; }

    // Why it sits at this priority. Written out because a priority nobody can account
    // for is a priority somebody will argue with.
    public required string PriorityReason { get; init; }

    // The suggested next step. HR may amend it; nothing acts on it unaided.
    public required string RecommendedAction { get; init; }

    public required int SuggestedDueDays { get; init; }

    // Where the underlying records live, in the frontend's own routes.
    public required string SourceHref { get; init; }

    public required string SourceLabel { get; init; }

    public RiskMetric? Metric { get; init; }

    // Summarises the evidence. When it changes after a risk was closed, the problem has
    // come back in a new form and the risk reopens rather than staying shut.
    public required string Fingerprint { get; init; }

    public required DateOnly DetectedOn { get; init; }
}

public sealed record RiskRuleDefinition
{
    public required string Id { get; init; }

    public required string Label { get; init; }

    public required string Description { get; init; }

    // Countries the rule applies in; every country when empty. Right to work is UK law.
    public IReadOnlyList<string> Countries { get; init; } = [];
}

// Thresholds per rule. One row per company overrides these — see WorkforceRiskSettings.
public sealed record RiskRuleSettings
{
    public static readonly RiskRuleSettings Default = new();

    // Days before a right-to-work document expires that HR is warned.
    public int RtwWarningDays { get; init; } = 60;

    // Days before a probation period ends without a decision.
    public int ProbationWarningDays { get; init; } = 14;

    // Sickness rate rise, in percentage points period on period, that marks a trend.
    public decimal SicknessRiseThreshold { get; init; } = 1m;

    // Attendance rate fall, in percentage points, that marks a trend.
    public decimal AttendanceFallThreshold { get; init; } = 3m;

    // Staffing below this share of target is a problem rather than an opportunity.
    public decimal UnderstaffedBelowPct { get; init; } = 90m;

    // Rules the company has switched off.
    public IReadOnlyList<string> DisabledRules { get; init; } = [];
}

public static class RiskRules
{
    public const string RtwExpired = "rtw-expired";
    public const string RtwExpiring = "rtw-expiring";
    public const string ComplianceDocs = "compliance-docs";
    public const string Bradford = "bradford";
    public const string SicknessTrend = "sickness-trend";
    public const string AttendanceTrend = "attendance-trend";
    public const string ProbationOverdue = "probation-overdue";
    public const string ProbationDue = "probation-due";
    public const string Understaffed = "understaffed";
    public const string OverdueTasks = "overdue-tasks";
    public const string KpiBelowTarget = "kpi-below-target";

    // The country the right-to-work rules run in, spelled the frontend's way. Its own
    // catalogue uses "uk" as a bundle key; the tenant persists ISO "GB". Both are
    // accepted below rather than making one side translate — see Applies.
    public const string UnitedKingdom = "uk";

    // Every rule the engine runs, for the settings screen and the reports.
    //
    // The ids are the frontend's, exactly: src/lib/workforce-risk/rules.ts. They appear
    // in stored records, in a company's disabled list and in the register's filters, so
    // renaming one is a migration rather than a tidy-up.
    public static readonly IReadOnlyList<RiskRuleDefinition> All =
    [
        new()
        {
            Id = RtwExpired,
            Label = "Right to work lapsed",
            Description =
                "A right-to-work check has expired, or came back with something on it.",
            Countries = [UnitedKingdom],
        },
        new()
        {
            Id = RtwExpiring,
            Label = "Right to work expiring",
            Description = "A right-to-work check expires within the warning window.",
            Countries = [UnitedKingdom],
        },
        new()
        {
            Id = ComplianceDocs,
            Label = "Compliance documents outstanding",
            Description =
                "Expired or rejected employee documents, or DBS checks still pending, "
                + "at a branch.",
        },
        new()
        {
            Id = Bradford,
            Label = "Bradford trigger reached",
            Description = "An employee's Bradford Factor has crossed a review threshold.",
        },
        new()
        {
            Id = SicknessTrend,
            Label = "Rising sickness absence",
            Description = "A branch's sickness rate is climbing period on period.",
        },
        new()
        {
            Id = AttendanceTrend,
            Label = "Falling attendance",
            Description = "A branch's attendance rate is dropping period on period.",
        },
        new()
        {
            Id = ProbationOverdue,
            Label = "Probation decision overdue",
            Description = "A probation period has ended with no recorded outcome.",
        },
        new()
        {
            Id = ProbationDue,
            Label = "Probation ending soon",
            Description =
                "A probation period ends within the warning window with no outcome yet.",
        },
        new()
        {
            Id = Understaffed,
            Label = "Branch understaffed",
            Description =
                "People posted to a branch are well below its headcount target.",
        },
        new()
        {
            Id = OverdueTasks,
            Label = "Overdue work building up",
            Description = "A branch has more overdue tasks than its target allows.",
        },
        new()
        {
            Id = KpiBelowTarget,
            Label = "Indicator below target",
            Description =
                "Training, punctuality, task completion or ratings below target, with "
                + "no immediate risk.",
        },
    ];

    public static RiskRuleDefinition? Find(string ruleId) =>
        All.FirstOrDefault(rule => string.Equals(rule.Id, ruleId, StringComparison.Ordinal));

    // Whether a rule runs for this company. A rule with no countries runs everywhere.
    public static bool Applies(string ruleId, string? country)
    {
        IReadOnlyList<string>? countries = Find(ruleId)?.Countries;

        if (countries is null || countries.Count == 0)
        {
            return true;
        }

        string? asked = Normalise(country);

        return asked is not null
            && countries.Any(code =>
                string.Equals(Normalise(code), asked, StringComparison.Ordinal));
    }

    // "GB" and "uk" are the same country. Rather than making the service translate on
    // the way in — which is the sort of mapping that gets forgotten at one call site and
    // quietly switches off a legal rule for a whole country.
    private static string? Normalise(string? country)
    {
        string trimmed = country?.Trim().ToLowerInvariant() ?? string.Empty;

        return trimmed.Length == 0 ? null : trimmed == "gb" ? "uk" : trimmed;
    }

    // Most urgent first, existing problems before emerging ones, then by title — so two
    // reads of an unchanged company list the same risks in the same order.
    public static int Rank(WorkflowTaskPriority priority) => priority switch
    {
        WorkflowTaskPriority.Critical => 0,
        WorkflowTaskPriority.High => 1,
        WorkflowTaskPriority.Normal => 2,
        _ => 3,
    };

    public static int Rank(RiskKind kind) => kind switch
    {
        RiskKind.ExistingProblem => 0,
        RiskKind.EmergingRisk => 1,
        _ => 2,
    };

    public static IReadOnlyList<DetectedRisk> Sort(IEnumerable<DetectedRisk> risks) =>
    [
        .. risks
            .OrderBy(risk => Rank(risk.Priority))
            .ThenBy(risk => Rank(risk.Kind))
            .ThenBy(risk => risk.Title, StringComparer.Ordinal)
            .ThenBy(risk => risk.Id, StringComparer.Ordinal),
    ];
}
