using System.Globalization;
using Motee.Domain.Branches;
using Motee.Domain.Sickness;
using Motee.Domain.Workflows;

namespace Motee.Domain.Workforce;

// Where a compliance item came from. Structured, not sniffed out of a document name.
//
// The frontend matches "right to work|share code|visa|biometric residence|brp" against
// the document's title, because in the browser that is all it has. Here a check records
// what it is, so the sharper rule reads BackgroundCheckKind.RightToWork and a document
// called "Visa photos" is no longer mistaken for right-to-work evidence.
public enum RiskComplianceKind
{
    RightToWork,

    // DBS, police report, reference, identity — anything else on the checks tab.
    BackgroundCheck,

    // A file on the employee's documents tab.
    Document,
}

public enum RiskComplianceState
{
    // Verified, or a check that came back clear, and not past its date.
    InOrder,

    // Asked for and nothing back yet. Awaiting review counts here too.
    Pending,

    // Came back with something on it, or HR turned the document down.
    Rejected,

    Expired,
}

public sealed record RiskComplianceItem
{
    public required Guid EmployeeId { get; init; }

    // What to call it in the evidence: "DBS check", "Passport", "Share code".
    public required string Label { get; init; }

    public required RiskComplianceKind Kind { get; init; }

    public required RiskComplianceState State { get; init; }

    public DateOnly? ExpiresOn { get; init; }
}

// One person, flattened to what the rules need.
public sealed record RiskSubject
{
    public required Guid Id { get; init; }

    public required string Name { get; init; }

    // Null for somebody not posted to a site. They are in the company's figures and in
    // no branch's, which is the honest answer rather than quietly filing them somewhere.
    public Guid? BranchId { get; init; }

    public string? DepartmentName { get; init; }

    // When their probation ends, extensions included. Null when they are not on one.
    public DateOnly? ProbationEndDate { get; init; }

    // Still on probation with nothing recorded either way. A confirmed or failed
    // probation is a decision, and chasing a decision somebody has already taken is how
    // a register loses its credibility.
    public bool AwaitingProbationDecision { get; init; }
}

public sealed record RiskBranch
{
    public required Guid Id { get; init; }

    public required string Name { get; init; }

    public int? HeadcountTarget { get; init; }

    // Everybody in post at the site, whether or not the caller reaches them — the same
    // figure the staffing indicator divides by. See B25.
    public int Posted { get; init; }
}

public sealed record RiskBradfordRow
{
    public required Guid EmployeeId { get; init; }

    public required decimal Score { get; init; }

    public required int Spells { get; init; }

    public required decimal Days { get; init; }

    public required BradfordAction Action { get; init; }
}

// A branch's indicators this period and last, as the figures engine computed them.
public sealed record RiskBranchFigures
{
    public required Guid BranchId { get; init; }

    public required IReadOnlyDictionary<BranchKpi, decimal?> Values { get; init; }

    public required IReadOnlyDictionary<BranchKpi, decimal?> Previous { get; init; }
}

// The records the rules run over, already narrowed to one company.
//
// Deliberately not the entities: the engine is pure and the service is what knows about
// EF, which is what makes every rule below testable without a database.
public sealed record RiskDetectionInput
{
    public required DateOnly AsOf { get; init; }

    // As the tenant records it: "uk", "ng". Right-to-work rules only run in the UK.
    public string? Country { get; init; }

    public RiskRuleSettings Settings { get; init; } = RiskRuleSettings.Default;

    public IReadOnlyList<RiskSubject> People { get; init; } = [];

    public IReadOnlyList<RiskBranch> Branches { get; init; } = [];

    public IReadOnlyList<RiskComplianceItem> Compliance { get; init; } = [];

    public IReadOnlyList<RiskBradfordRow> Bradford { get; init; } = [];

    public IReadOnlyList<RiskBranchFigures> Figures { get; init; } = [];

    public IReadOnlyDictionary<BranchKpi, decimal> Targets { get; init; } =
        BranchFigures.DefaultTargets();
}

// The eleven rules.
//
// A port of detectRisks in the frontend's src/lib/workforce-risk/rules.ts. The two
// places it knowingly differs are commented as such.
public static class WorkforceRiskDetection
{
    // The indicators that produce an improvement opportunity rather than a problem.
    private static readonly BranchKpi[] ImprovementKpis =
    [
        BranchKpi.Training,
        BranchKpi.Punctuality,
        BranchKpi.TaskCompletion,
        BranchKpi.Rating,
    ];

    private static readonly Dictionary<BradfordAction, WorkflowTaskPriority?>
        BradfordPriority = new()
        {
            [BradfordAction.Monitor] = null,
            [BradfordAction.ManagerReview] = WorkflowTaskPriority.Normal,
            [BradfordAction.FormalReview] = WorkflowTaskPriority.High,
            [BradfordAction.SeniorHrReview] = WorkflowTaskPriority.Critical,
        };

    private static readonly Dictionary<BradfordAction, string> BradfordStep = new()
    {
        [BradfordAction.Monitor] = string.Empty,
        [BradfordAction.ManagerReview] =
            "an informal absence conversation with their line manager",
        [BradfordAction.FormalReview] = "a formal absence review meeting",
        [BradfordAction.SeniorHrReview] = "a senior HR absence review",
    };

    public static IReadOnlyList<DetectedRisk> Detect(RiskDetectionInput input)
    {
        Context context = new(input);

        List<DetectedRisk> all =
        [
            .. RightToWork(context),
            .. ComplianceDocuments(context),
            .. Bradford(context),
            .. Trends(context),
            .. BranchTargets(context),
            .. Probation(context),
        ];

        return RiskRules.Sort(all.Where(risk =>
            RiskRules.Applies(risk.RuleId, input.Country)
            && !input.Settings.DisabledRules.Contains(risk.RuleId, StringComparer.Ordinal)));
    }

    // What every measurable rule reads right now, whether or not it fires. Keyed by the
    // risk id the rule would use, so a caller holding a stored risk id can ask for its
    // current figure.
    //
    // Detect answers "what is wrong today", which is the wrong question for one job:
    // what the figure was when HR closed a risk. A risk that cleared before closure is
    // absent from Detect, so a closure reading the detection fell back to the stored
    // snapshot and recorded the number the risk *started* with — reporting no
    // improvement in precisely the case where the problem had been fixed.
    //
    // Unfiltered by country or by the disabled list on purpose. This is a measurement,
    // not a judgement: a rule switched off after a risk was raised still has a figure,
    // and refusing to read it would lose the result of work already done.
    public static IReadOnlyDictionary<string, RiskMetric> Measure(RiskDetectionInput input)
    {
        Context context = new(input);
        Dictionary<string, RiskMetric> measured = new(StringComparer.Ordinal);
        Dictionary<Guid, BranchTally> outstanding = Outstanding(context);

        // Every branch, not only the ones with something outstanding — a branch that has
        // cleared its list is the whole point of the exercise, and it is absent here.
        foreach (Guid branchId in context.Branches.Keys.Union(outstanding.Keys))
        {
            measured[$"{RiskRules.ComplianceDocs}:{branchId}"] = new RiskMetric
            {
                Label = "Outstanding items",
                Value = outstanding.TryGetValue(branchId, out BranchTally? tally)
                    ? tally.Items.Count
                    : 0,
                Target = 0m,
                Unit = RiskMetricUnit.Count,
            };
        }

        Dictionary<Guid, decimal> scores = context.Input.Bradford
            .ToDictionary(row => row.EmployeeId, row => row.Score);

        foreach (RiskSubject person in context.Input.People)
        {
            measured[$"{RiskRules.Bradford}:{person.Id}"] = new RiskMetric
            {
                Label = "Bradford score",

                // Off the board is nought, not unknown. BradfordBoardAsync drops anybody
                // scoring nothing, and somebody whose absences have aged out of the
                // window is exactly what a cleared absence risk looks like.
                Value = scores.TryGetValue(person.Id, out decimal score) ? score : 0m,
                Target = 0m,
                Unit = RiskMetricUnit.Score,
            };
        }

        foreach (RiskBranchFigures figures in context.Input.Figures)
        {
            Guid branchId = figures.BranchId;

            // A null indicator means the engine could not measure it — no shifts, no
            // target, nothing rated. Recording that as nought would invent a result.
            void Gauge(string ruleId, BranchKpi kpi, string label, RiskMetricUnit unit)
            {
                if (Value(figures.Values, kpi) is not decimal value)
                {
                    return;
                }

                measured[$"{ruleId}:{branchId}"] = new RiskMetric
                {
                    Label = label,
                    Value = value,
                    Target = context.Target(kpi),
                    Unit = unit,
                };
            }

            Gauge(
                RiskRules.SicknessTrend,
                BranchKpi.SicknessRate,
                "Sickness rate",
                RiskMetricUnit.Percent);

            Gauge(
                RiskRules.AttendanceTrend,
                BranchKpi.Attendance,
                "Attendance rate",
                RiskMetricUnit.Percent);

            Gauge(
                RiskRules.Understaffed,
                BranchKpi.Staffing,
                "Staffing vs target",
                RiskMetricUnit.Percent);

            Gauge(
                RiskRules.OverdueTasks,
                BranchKpi.OverdueTasks,
                "Overdue tasks",
                RiskMetricUnit.Count);

            foreach (BranchKpi kpi in ImprovementKpis)
            {
                if (Value(figures.Values, kpi) is not decimal value)
                {
                    continue;
                }

                BranchKpiDefinition definition = BranchFigures.Definition(kpi);

                measured[$"{RiskRules.KpiBelowTarget}:{branchId}:{Slug(kpi)}"] = new RiskMetric
                {
                    Label = definition.Label,
                    Value = value,
                    Target = context.Target(kpi),
                    Unit = definition.Unit == KpiUnit.Rating
                        ? RiskMetricUnit.Score
                        : RiskMetricUnit.Percent,
                };
            }
        }

        return measured;
    }

    // ── Rules ───────────────────────────────────────────────────────────────

    private static IEnumerable<DetectedRisk> RightToWork(Context context)
    {
        DateOnly asOf = context.AsOf;
        DateOnly warnBy = asOf.AddDays(context.Settings.RtwWarningDays);

        Dictionary<Guid, RightToWorkTally> byPerson = [];

        foreach (RiskComplianceItem item in context.Input.Compliance)
        {
            if (item.Kind != RiskComplianceKind.RightToWork
                || !context.People.ContainsKey(item.EmployeeId))
            {
                continue;
            }

            if (!byPerson.TryGetValue(item.EmployeeId, out RightToWorkTally? entry))
            {
                entry = new RightToWorkTally();
                byPerson[item.EmployeeId] = entry;
            }

            if (Lapsed(item, asOf))
            {
                entry.Lapsed.Add(item.State == RiskComplianceState.Rejected
                    ? $"{item.Label} (came back with something on it)"
                    : $"{item.Label} (expired{Dated(item.ExpiresOn)})");
            }
            else if (item.State == RiskComplianceState.InOrder
                && item.ExpiresOn is DateOnly expiry
                && expiry <= warnBy)
            {
                entry.Expiring.Add(new ExpiringCheck
                {
                    Label = item.Label,
                    On = expiry,
                    Days = expiry.DayNumber - asOf.DayNumber,
                });
            }
        }

        foreach ((Guid employeeId, RightToWorkTally entry) in byPerson)
        {
            RiskSubject person = context.People[employeeId];

            if (entry.Lapsed.Count > 0)
            {
                yield return new DetectedRisk
                {
                    Id = $"{RiskRules.RtwExpired}:{employeeId}",
                    RuleId = RiskRules.RtwExpired,
                    Kind = RiskKind.ExistingProblem,
                    Basis = RiskBasis.Actual,
                    Category = RiskCategory.Compliance,
                    Priority = WorkflowTaskPriority.Critical,
                    Title = "Right-to-work evidence has lapsed",
                    Evidence =
                    [
                        .. entry.Lapsed
                            .OrderBy(label => label, StringComparer.Ordinal)
                            .Select(label => new RiskEvidence
                            {
                                Label = "Check",
                                Value = label,
                            }),
                    ],
                    Affected = context.Person(person),
                    Impact =
                        "Employing somebody without a valid right-to-work check can carry "
                        + "a civil penalty and removes the employer's statutory excuse.",
                    PriorityReason =
                        "Critical: the legal obligation is already unmet, so every day "
                        + "adds exposure.",
                    RecommendedAction =
                        "Contact the employee for current right-to-work evidence, "
                        + "complete and record a fresh check, and take advice before "
                        + "making any change to their employment.",
                    SuggestedDueDays = 3,
                    SourceHref = $"/organization/employees/{employeeId}",
                    SourceLabel = "Employee documents",
                    Fingerprint = Fingerprint(entry.Lapsed),
                    DetectedOn = asOf,
                };
            }
            else if (entry.Expiring.Count > 0)
            {
                ExpiringCheck soonest = entry.Expiring
                    .OrderBy(item => item.Days)
                    .ThenBy(item => item.Label, StringComparer.Ordinal)
                    .First();

                yield return new DetectedRisk
                {
                    Id = $"{RiskRules.RtwExpiring}:{employeeId}",
                    RuleId = RiskRules.RtwExpiring,
                    Kind = RiskKind.EmergingRisk,
                    Basis = RiskBasis.Actual,
                    Category = RiskCategory.Compliance,
                    Priority = soonest.Days <= 30
                        ? WorkflowTaskPriority.High
                        : WorkflowTaskPriority.Normal,
                    Title = "Right-to-work document expiring",
                    Evidence =
                    [
                        .. entry.Expiring
                            .OrderBy(item => item.Days)
                            .Select(item => new RiskEvidence
                            {
                                Label = item.Label,
                                Value = $"expires {item.On:yyyy-MM-dd} "
                                    + $"(in {Plural(item.Days, "day")})",
                            }),
                    ],
                    Affected = context.Person(person),
                    Impact =
                        "If the document lapses before a follow-up check, the employer "
                        + "loses its statutory excuse from that date.",
                    PriorityReason = soonest.Days <= 30
                        ? $"High: the earliest check expires in {Plural(soonest.Days, "day")}, "
                            + "inside the 30-day window."
                        : $"Normal: the earliest expiry is {Plural(soonest.Days, "day")} away, "
                            + $"inside the {context.Settings.RtwWarningDays}-day warning window.",
                    RecommendedAction =
                        "Ask the employee for their renewed document or share code and "
                        + "schedule the follow-up check before the expiry date.",
                    SuggestedDueDays = Math.Max(1, Math.Min(soonest.Days - 7, 30)),
                    SourceHref = $"/organization/employees/{employeeId}",
                    SourceLabel = "Employee documents",
                    Fingerprint = Fingerprint(entry.Expiring
                        .Select(item => $"{item.Label}@{item.On:yyyy-MM-dd}")),
                    DetectedOn = asOf,
                };
            }
        }
    }

    // Shared with Measure, so the count a closure records and the count that raised the
    // risk are the same arithmetic rather than two readings of the same intent.
    private static Dictionary<Guid, BranchTally> Outstanding(Context context)
    {
        DateOnly asOf = context.AsOf;
        Dictionary<Guid, BranchTally> byBranch = [];

        void Add(Guid employeeId, string item)
        {
            if (!context.People.TryGetValue(employeeId, out RiskSubject? person)
                || person.BranchId is not Guid branchId)
            {
                return;
            }

            if (!byBranch.TryGetValue(branchId, out BranchTally? entry))
            {
                entry = new BranchTally();
                byBranch[branchId] = entry;
            }

            entry.Items.Add($"{person.Name}: {item}");
            entry.People.Add(person.Id);
        }

        // Right to work has its own, sharper rule — but only over the states that rule
        // actually reports. The frontend drops every right-to-work document from this
        // rule in the UK, which hides a check that was asked for and never came back.
        bool rtwHandled = RiskRules.Applies(RiskRules.RtwExpired, context.Input.Country);

        foreach (RiskComplianceItem item in context.Input.Compliance)
        {
            bool lapsed = Lapsed(item, asOf);

            if (item.Kind == RiskComplianceKind.RightToWork && rtwHandled && lapsed)
            {
                continue;
            }

            if (lapsed)
            {
                Add(item.EmployeeId, item.State == RiskComplianceState.Rejected
                    ? $"{item.Label} rejected"
                    : $"{item.Label} expired");
            }
            else if (item.State == RiskComplianceState.Pending)
            {
                Add(item.EmployeeId, $"{item.Label} pending");
            }
        }

        return byBranch;
    }

    private static IEnumerable<DetectedRisk> ComplianceDocuments(Context context)
    {
        DateOnly asOf = context.AsOf;

        foreach ((Guid branchId, BranchTally entry) in Outstanding(context))
        {
            WorkflowTaskPriority priority = entry.Items.Count >= 5
                ? WorkflowTaskPriority.High
                : WorkflowTaskPriority.Normal;

            List<string> ordered = [.. entry.Items.OrderBy(item => item, StringComparer.Ordinal)];

            yield return new DetectedRisk
            {
                Id = $"{RiskRules.ComplianceDocs}:{branchId}",
                RuleId = RiskRules.ComplianceDocs,
                Kind = RiskKind.ExistingProblem,
                Basis = RiskBasis.Actual,
                Category = RiskCategory.Compliance,
                Priority = priority,
                Title = "Compliance documents outstanding",
                Evidence =
                [
                    new RiskEvidence
                    {
                        Label = "Outstanding items",
                        Value = ordered.Count.ToString(CultureInfo.InvariantCulture),
                    },
                    .. ordered.Take(8).Select(item => new RiskEvidence
                    {
                        Label = "Item",
                        Value = item,
                    }),
                    .. ordered.Count > 8
                        ?
                        [
                            new RiskEvidence
                            {
                                Label = "And",
                                Value = $"{ordered.Count - 8} more",
                            },
                        ]
                        : Array.Empty<RiskEvidence>(),
                ],
                Affected = context.Branch(branchId, entry.People),
                Impact =
                    "Lapsed or unverified records weaken audit readiness and can leave "
                    + "people working without the checks their role requires.",
                PriorityReason = priority == WorkflowTaskPriority.High
                    ? $"High: {ordered.Count} items at one branch suggests the process, "
                        + "not one person, has slipped."
                    : $"Normal: {Plural(ordered.Count, "item")} to chase, none of them a "
                        + "right-to-work lapse.",
                RecommendedAction =
                    "Ask the branch manager to collect the missing documents, verify "
                    + "them, and confirm any checks still in progress.",
                SuggestedDueDays = 14,
                SourceHref = "/organization/branches",
                SourceLabel = "Branch compliance",
                Metric = new RiskMetric
                {
                    Label = "Outstanding items",
                    Value = ordered.Count,
                    Target = 0m,
                    Unit = RiskMetricUnit.Count,
                },
                Fingerprint = Fingerprint(ordered),
                DetectedOn = asOf,
            };
        }
    }

    private static IEnumerable<DetectedRisk> Bradford(Context context)
    {
        foreach (RiskBradfordRow row in context.Input.Bradford)
        {
            if (BradfordPriority[row.Action] is not WorkflowTaskPriority priority
                || !context.People.TryGetValue(row.EmployeeId, out RiskSubject? person))
            {
                continue;
            }

            string step = BradfordStep[row.Action];

            yield return new DetectedRisk
            {
                Id = $"{RiskRules.Bradford}:{row.EmployeeId}",
                RuleId = RiskRules.Bradford,
                Kind = RiskKind.ExistingProblem,
                Basis = RiskBasis.Actual,
                Category = RiskCategory.Absence,
                Priority = priority,
                Title = "Bradford Factor review threshold reached",
                Evidence =
                [
                    new RiskEvidence { Label = "Bradford score", Value = Number(row.Score) },
                    new RiskEvidence
                    {
                        Label = "Spells in window",
                        Value = row.Spells.ToString(CultureInfo.InvariantCulture),
                    },
                    new RiskEvidence { Label = "Days lost", Value = Number(row.Days) },
                ],
                Affected = context.Person(person),
                Impact =
                    "Frequent short absences disrupt rotas and cover costs; left "
                    + "unreviewed, any underlying health or workload issue is missed.",
                PriorityReason =
                    $"{Word(priority)}: the score sits in the band that calls for {step}.",
                RecommendedAction =
                    $"Arrange {step}, explore any underlying cause, and consider an "
                    + "Occupational Health referral. The score is a prompt for a "
                    + "conversation, not grounds for a decision on its own.",
                SuggestedDueDays = priority == WorkflowTaskPriority.Critical ? 5 : 10,
                SourceHref = "/time-payroll/sickness",
                SourceLabel = "Sickness & Absence",
                Metric = new RiskMetric
                {
                    Label = "Bradford score",
                    Value = row.Score,
                    Target = 0m,
                    Unit = RiskMetricUnit.Score,
                },
                Fingerprint = row.Action.ToString(),
                DetectedOn = context.AsOf,
            };
        }
    }

    private static IEnumerable<DetectedRisk> Trends(Context context)
    {
        RiskRuleSettings settings = context.Settings;

        foreach (RiskBranchFigures figures in context.Input.Figures)
        {
            if (!context.Branches.ContainsKey(figures.BranchId))
            {
                continue;
            }

            decimal? sick = Value(figures.Values, BranchKpi.SicknessRate);
            decimal? sickBefore = Value(figures.Previous, BranchKpi.SicknessRate);

            if (sick is decimal now && sickBefore is decimal before
                && now - before >= settings.SicknessRiseThreshold)
            {
                decimal target = context.Target(BranchKpi.SicknessRate);
                bool over = now > target;

                yield return new DetectedRisk
                {
                    Id = $"{RiskRules.SicknessTrend}:{figures.BranchId}",
                    RuleId = RiskRules.SicknessTrend,
                    Kind = RiskKind.EmergingRisk,
                    Basis = RiskBasis.Forecast,
                    Category = RiskCategory.Absence,
                    Priority = over ? WorkflowTaskPriority.High : WorkflowTaskPriority.Normal,
                    Title = "Sickness absence is rising",
                    Evidence =
                    [
                        new RiskEvidence
                        {
                            Label = "This period",
                            Value = Figure(BranchKpi.SicknessRate, now),
                        },
                        new RiskEvidence
                        {
                            Label = "Previous period",
                            Value = Figure(BranchKpi.SicknessRate, before),
                        },
                        new RiskEvidence
                        {
                            Label = "Target",
                            Value = $"{Figure(BranchKpi.SicknessRate, target)} or less",
                        },
                    ],
                    Affected = context.Branch(figures.BranchId, context.At(figures.BranchId)),
                    Impact =
                        "If the trend continues, cover costs and overtime rise and the "
                        + "remaining team is stretched, which tends to drive further "
                        + "absence.",
                    PriorityReason = over
                        ? "High: the rate is rising and already above target."
                        : "Normal: the rate is rising but still within target. This is an "
                            + "early warning.",
                    RecommendedAction =
                        "Review the absence pattern with the branch manager, check for a "
                        + "common cause (workload, a team, a season), and agree a "
                        + "targeted attendance intervention.",
                    SuggestedDueDays = 14,
                    SourceHref = "/organization/branches",
                    SourceLabel = "Branch performance",
                    Metric = new RiskMetric
                    {
                        Label = "Sickness rate",
                        Value = now,
                        Target = target,
                        Unit = RiskMetricUnit.Percent,
                    },
                    Fingerprint = over ? "over" : "within",
                    DetectedOn = context.AsOf,
                };
            }

            decimal? attendance = Value(figures.Values, BranchKpi.Attendance);
            decimal? attendanceBefore = Value(figures.Previous, BranchKpi.Attendance);

            if (attendance is decimal rate && attendanceBefore is decimal was
                && was - rate >= settings.AttendanceFallThreshold)
            {
                decimal target = context.Target(BranchKpi.Attendance);
                bool under = rate < target;

                yield return new DetectedRisk
                {
                    Id = $"{RiskRules.AttendanceTrend}:{figures.BranchId}",
                    RuleId = RiskRules.AttendanceTrend,
                    Kind = RiskKind.EmergingRisk,
                    Basis = RiskBasis.Forecast,
                    Category = RiskCategory.Attendance,
                    Priority = under ? WorkflowTaskPriority.High : WorkflowTaskPriority.Normal,
                    Title = "Attendance is falling",
                    Evidence =
                    [
                        new RiskEvidence
                        {
                            Label = "This period",
                            Value = Figure(BranchKpi.Attendance, rate),
                        },
                        new RiskEvidence
                        {
                            Label = "Previous period",
                            Value = Figure(BranchKpi.Attendance, was),
                        },
                        new RiskEvidence
                        {
                            Label = "Target",
                            Value = Figure(BranchKpi.Attendance, target),
                        },
                    ],
                    Affected = context.Branch(figures.BranchId, context.At(figures.BranchId)),
                    Impact =
                        "A continuing fall in attendance reduces service capacity and, if "
                        + "it settles in, becomes an ongoing staffing cost.",
                    PriorityReason = under
                        ? "High: attendance is falling and already below target."
                        : "Normal: attendance is falling but still at or above target.",
                    RecommendedAction =
                        "Look at who and which shifts account for the drop, and agree a "
                        + "targeted attendance-management plan with the branch manager.",
                    SuggestedDueDays = 14,
                    SourceHref = "/time-payroll/attendance",
                    SourceLabel = "Attendance",
                    Metric = new RiskMetric
                    {
                        Label = "Attendance rate",
                        Value = rate,
                        Target = target,
                        Unit = RiskMetricUnit.Percent,
                    },
                    Fingerprint = under ? "under" : "within",
                    DetectedOn = context.AsOf,
                };
            }
        }
    }

    private static IEnumerable<DetectedRisk> BranchTargets(Context context)
    {
        RiskRuleSettings settings = context.Settings;

        foreach (RiskBranchFigures figures in context.Input.Figures)
        {
            if (!context.Branches.TryGetValue(figures.BranchId, out RiskBranch? branch))
            {
                continue;
            }

            foreach (DetectedRisk risk in Understaffed(context, figures, branch, settings))
            {
                yield return risk;
            }

            foreach (DetectedRisk risk in OverdueWork(context, figures, branch))
            {
                yield return risk;
            }

            foreach (DetectedRisk risk in BelowTarget(context, figures, branch))
            {
                yield return risk;
            }
        }
    }

    private static IEnumerable<DetectedRisk> Understaffed(
        Context context,
        RiskBranchFigures figures,
        RiskBranch branch,
        RiskRuleSettings settings)
    {
        decimal? staffing = Value(figures.Values, BranchKpi.Staffing);
        decimal target = context.Target(BranchKpi.Staffing);

        if (staffing is not decimal level || level >= target)
        {
            yield break;
        }

        bool severe = level < settings.UnderstaffedBelowPct;

        yield return new DetectedRisk
        {
            Id = $"{RiskRules.Understaffed}:{branch.Id}",
            RuleId = RiskRules.Understaffed,
            Kind = severe ? RiskKind.ExistingProblem : RiskKind.Improvement,
            Basis = RiskBasis.Actual,
            Category = RiskCategory.Staffing,
            Priority = severe ? WorkflowTaskPriority.High : WorkflowTaskPriority.Low,
            Title = severe
                ? "Branch is understaffed"
                : "Branch is below its headcount target",
            Evidence =
            [
                new RiskEvidence
                {
                    Label = "Staffing vs target",
                    Value = Figure(BranchKpi.Staffing, level),
                },
                new RiskEvidence
                {
                    Label = "People posted",
                    Value = branch.Posted.ToString(CultureInfo.InvariantCulture),
                },
                new RiskEvidence
                {
                    Label = "Headcount target",
                    Value = branch.HeadcountTarget?.ToString(CultureInfo.InvariantCulture)
                        ?? "—",
                },
            ],
            Affected = context.Branch(branch.Id, context.At(branch.Id)),
            Impact = severe
                ? "The team is carrying vacant roles, which drives overtime, missed work "
                    + "and burnout."
                : "Small gap to plan; filling it would ease pressure but nothing is at "
                    + "immediate risk.",
            PriorityReason = severe
                ? $"High: staffing is under {Number(settings.UnderstaffedBelowPct)}% of target."
                : $"Low: within {Number(settings.UnderstaffedBelowPct)}% of target.",
            RecommendedAction = severe
                ? "Confirm the vacancies with the branch manager and raise a workforce "
                    + "request for the gap; consider temporary cover meanwhile."
                : "Review the gap at the next workforce planning cycle.",
            SuggestedDueDays = severe ? 14 : 30,
            SourceHref = "/organization/headcount",
            SourceLabel = "Headcount planning",
            Metric = new RiskMetric
            {
                Label = "Staffing vs target",
                Value = level,
                Target = target,
                Unit = RiskMetricUnit.Percent,
            },
            Fingerprint = severe ? "severe" : "minor",
            DetectedOn = context.AsOf,
        };
    }

    private static IEnumerable<DetectedRisk> OverdueWork(
        Context context,
        RiskBranchFigures figures,
        RiskBranch branch)
    {
        decimal? overdue = Value(figures.Values, BranchKpi.OverdueTasks);
        decimal target = context.Target(BranchKpi.OverdueTasks);

        if (overdue is not decimal count || count <= target)
        {
            yield break;
        }

        bool doubled = count >= target * 2m;

        yield return new DetectedRisk
        {
            Id = $"{RiskRules.OverdueTasks}:{branch.Id}",
            RuleId = RiskRules.OverdueTasks,
            Kind = RiskKind.ExistingProblem,
            Basis = RiskBasis.Actual,
            Category = RiskCategory.Workload,
            Priority = doubled ? WorkflowTaskPriority.High : WorkflowTaskPriority.Normal,
            Title = "Overdue work is building up",
            Evidence =
            [
                new RiskEvidence { Label = "Overdue tasks", Value = Number(count) },
                new RiskEvidence { Label = "Target", Value = $"{Number(target)} or fewer" },
            ],
            Affected = context.Branch(branch.Id, context.At(branch.Id)),
            Impact =
                "Backlogs compound: late tasks delay the work that depends on them and "
                + "hide which items genuinely matter.",
            PriorityReason = doubled
                ? "High: at least double the tolerated backlog."
                : "Normal: above the tolerated backlog.",
            RecommendedAction =
                "Have the branch manager triage the overdue list: close, reassign or "
                + "re-date each item, and flag anything blocked.",
            SuggestedDueDays = 7,
            SourceHref = "/organization/branches",
            SourceLabel = "Branch performance",
            Metric = new RiskMetric
            {
                Label = "Overdue tasks",
                Value = count,
                Target = target,
                Unit = RiskMetricUnit.Count,
            },
            Fingerprint = doubled ? "double" : "over",
            DetectedOn = context.AsOf,
        };
    }

    private static IEnumerable<DetectedRisk> BelowTarget(
        Context context,
        RiskBranchFigures figures,
        RiskBranch branch)
    {
        foreach (BranchKpi kpi in ImprovementKpis)
        {
            decimal? value = Value(figures.Values, kpi);
            decimal target = context.Target(kpi);

            if (value is not decimal level || level >= target)
            {
                continue;
            }

            BranchKpiDefinition definition = BranchFigures.Definition(kpi);
            bool rating = definition.Unit == KpiUnit.Rating;
            decimal gap = target - level;

            yield return new DetectedRisk
            {
                Id = $"{RiskRules.KpiBelowTarget}:{branch.Id}:{Slug(kpi)}",
                RuleId = RiskRules.KpiBelowTarget,
                Kind = RiskKind.Improvement,
                Basis = RiskBasis.Actual,
                Category = kpi switch
                {
                    BranchKpi.Training => RiskCategory.Learning,
                    BranchKpi.Punctuality => RiskCategory.Attendance,
                    _ => RiskCategory.Performance,
                },
                Priority = (rating ? gap >= 0.5m : gap >= 10m)
                    ? WorkflowTaskPriority.Normal
                    : WorkflowTaskPriority.Low,
                Title = $"{definition.Label} below target",
                Evidence =
                [
                    new RiskEvidence { Label = "This period", Value = Figure(kpi, level) },
                    new RiskEvidence { Label = "Target", Value = Figure(kpi, target) },
                    new RiskEvidence { Label = "Measured from", Value = definition.Source },
                ],
                Affected = context.Branch(branch.Id, context.At(branch.Id)),
                Impact =
                    "No immediate risk, but closing the gap would lift the branch's "
                    + "overall performance score.",
                PriorityReason =
                    "Improvement opportunity: below target with no compliance or safety "
                    + "exposure.",
                RecommendedAction = kpi switch
                {
                    BranchKpi.Training =>
                        "Send reminders for incomplete enrolments and agree protected "
                        + "time to finish them.",
                    BranchKpi.Punctuality =>
                        "Share punctuality figures with the team and review rota start "
                        + "times with the branch manager.",
                    BranchKpi.TaskCompletion =>
                        "Review task load and due dates with the branch manager to see "
                        + "where work is stalling.",
                    _ =>
                        "Discuss development support for the branch's lowest-rated "
                        + "reviews at the next calibration.",
                },
                SuggestedDueDays = 30,
                SourceHref = "/organization/branches",
                SourceLabel = "Branch performance",
                Metric = new RiskMetric
                {
                    Label = definition.Label,
                    Value = level,
                    Target = target,
                    Unit = rating ? RiskMetricUnit.Score : RiskMetricUnit.Percent,
                },
                // Banded, so a figure drifting by a point does not reopen a risk HR has
                // already closed. Half a star for a rating, five points for a rate.
                Fingerprint = Math
                    .Floor(gap / (rating ? 0.5m : 5m))
                    .ToString(CultureInfo.InvariantCulture),
                DetectedOn = context.AsOf,
            };
        }
    }

    private static IEnumerable<DetectedRisk> Probation(Context context)
    {
        DateOnly asOf = context.AsOf;

        foreach (RiskSubject person in context.Input.People)
        {
            if (!person.AwaitingProbationDecision
                || person.ProbationEndDate is not DateOnly end)
            {
                continue;
            }

            int days = end.DayNumber - asOf.DayNumber;

            if (days < 0)
            {
                yield return new DetectedRisk
                {
                    Id = $"{RiskRules.ProbationOverdue}:{person.Id}",
                    RuleId = RiskRules.ProbationOverdue,
                    Kind = RiskKind.ExistingProblem,
                    Basis = RiskBasis.Actual,
                    Category = RiskCategory.Performance,
                    Priority = days < -30
                        ? WorkflowTaskPriority.High
                        : WorkflowTaskPriority.Normal,
                    Title = "Probation ended without a decision",
                    Evidence =
                    [
                        new RiskEvidence
                        {
                            Label = "Probation end date",
                            Value = end.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        },
                        new RiskEvidence
                        {
                            Label = "Days past",
                            Value = (-days).ToString(CultureInfo.InvariantCulture),
                        },
                    ],
                    Affected = context.Person(person),
                    Impact =
                        "An undecided probation leaves the employee uncertain and the "
                        + "organisation without a documented decision if one is later "
                        + "needed.",
                    PriorityReason = days < -30
                        ? "High: more than 30 days past the end date."
                        : "Normal: recently past the end date.",
                    RecommendedAction =
                        "Ask the line manager to hold the probation review and record the "
                        + "outcome: confirm, extend with objectives, or seek HR advice.",
                    SuggestedDueDays = 7,
                    SourceHref = $"/organization/employees/{person.Id}",
                    SourceLabel = "Employee record",
                    Fingerprint = end.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    DetectedOn = asOf,
                };
            }
            else if (days <= context.Settings.ProbationWarningDays)
            {
                yield return new DetectedRisk
                {
                    Id = $"{RiskRules.ProbationDue}:{person.Id}",
                    RuleId = RiskRules.ProbationDue,
                    Kind = RiskKind.EmergingRisk,
                    Basis = RiskBasis.Actual,
                    Category = RiskCategory.Performance,
                    Priority = WorkflowTaskPriority.Normal,
                    Title = "Probation ending soon",
                    Evidence =
                    [
                        new RiskEvidence
                        {
                            Label = "Probation end date",
                            Value = end.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        },
                        new RiskEvidence
                        {
                            Label = "Days left",
                            Value = days.ToString(CultureInfo.InvariantCulture),
                        },
                    ],
                    Affected = context.Person(person),
                    Impact =
                        "If the review is not held before the end date, the probation "
                        + "lapses without a documented decision.",
                    PriorityReason =
                        $"Normal: ends within the {context.Settings.ProbationWarningDays}-day "
                        + "warning window.",
                    RecommendedAction =
                        "Book the probation review meeting with the line manager before "
                        + "the end date.",
                    SuggestedDueDays = Math.Max(1, days),
                    SourceHref = $"/organization/employees/{person.Id}",
                    SourceLabel = "Employee record",
                    Fingerprint = end.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    DetectedOn = asOf,
                };
            }
        }
    }

    // ── Shared ──────────────────────────────────────────────────────────────

    private static bool Lapsed(RiskComplianceItem item, DateOnly asOf) =>
        item.State is RiskComplianceState.Expired or RiskComplianceState.Rejected
            || (item.ExpiresOn is DateOnly expiry && expiry < asOf);

    private static string Dated(DateOnly? on) =>
        on is DateOnly day
            ? $" {day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}"
            : string.Empty;

    private static decimal? Value(
        IReadOnlyDictionary<BranchKpi, decimal?> values,
        BranchKpi kpi) =>
        values.TryGetValue(kpi, out decimal? value) ? value : null;

    private static string Plural(int count, string one) =>
        $"{count.ToString(CultureInfo.InvariantCulture)} {(count == 1 ? one : one + "s")}";

    private static string Number(decimal value) =>
        value == Math.Truncate(value)
            ? ((long)value).ToString(CultureInfo.InvariantCulture)
            : value.ToString("0.##", CultureInfo.InvariantCulture);

    private static string Figure(BranchKpi kpi, decimal value) =>
        BranchFigures.Definition(kpi).Unit switch
        {
            KpiUnit.Percent => $"{Number(Math.Round(value, 1, MidpointRounding.AwayFromZero))}%",
            KpiUnit.Rating => value.ToString("0.0", CultureInfo.InvariantCulture),
            _ => Number(value),
        };

    private static string Word(WorkflowTaskPriority priority) => priority switch
    {
        WorkflowTaskPriority.Critical => "Critical",
        WorkflowTaskPriority.High => "High",
        WorkflowTaskPriority.Normal => "Normal",
        _ => "Low",
    };

    // The indicator's own name, lower-cased, so a risk id reads
    // "kpi-below-target:{branch}:training" rather than carrying an enum's ordinal.
    private static string Slug(BranchKpi kpi) =>
        kpi.ToString().ToLowerInvariant();

    // Order-independent: the same evidence in a different order is the same evidence, and
    // a reordering that reopened a closed risk would be a bug nobody could explain.
    private static string Fingerprint(IEnumerable<string> parts) =>
        string.Join("|", parts.OrderBy(part => part, StringComparer.Ordinal));

    private sealed record ExpiringCheck
    {
        public required string Label { get; init; }

        public required DateOnly On { get; init; }

        public required int Days { get; init; }
    }

    // What one person's right-to-work evidence adds up to: what has gone, and what is
    // about to. Gathered per person because one lapsed document outranks three expiring
    // ones — the sharper risk is the only one worth raising.
    private sealed class RightToWorkTally
    {
        public List<string> Lapsed { get; } = [];

        public List<ExpiringCheck> Expiring { get; } = [];
    }

    private sealed class BranchTally
    {
        public List<string> Items { get; } = [];

        public HashSet<Guid> People { get; } = [];
    }

    private sealed class Context
    {
        public Context(RiskDetectionInput input)
        {
            // Somebody who has left is not a risk. Their records stay, and chasing a
            // lapsed document on a leaver is noise.
            Input = input;
            People = input.People.ToDictionary(person => person.Id);
            Branches = input.Branches.ToDictionary(branch => branch.Id);
        }

        public RiskDetectionInput Input { get; }

        public Dictionary<Guid, RiskSubject> People { get; }

        public Dictionary<Guid, RiskBranch> Branches { get; }

        public DateOnly AsOf => Input.AsOf;

        public RiskRuleSettings Settings => Input.Settings;

        public decimal Target(BranchKpi kpi) =>
            Input.Targets.TryGetValue(kpi, out decimal target)
                ? target
                : BranchFigures.Definition(kpi).DefaultTarget;

        public RiskAffected Person(RiskSubject person) => new()
        {
            Scope = RiskScope.Employee,
            Ids = [person.Id],
            Label = person.Name,
            Count = 1,
            BranchId = person.BranchId,
            BranchName = person.BranchId is Guid id && Branches.TryGetValue(id, out RiskBranch? branch)
                ? branch.Name
                : null,
            DepartmentName = person.DepartmentName,
            People = [new RiskPersonRef { Id = person.Id, Name = person.Name }],
        };

        public RiskAffected Branch(Guid branchId, IReadOnlyCollection<Guid> peopleIds)
        {
            string name = Branches.TryGetValue(branchId, out RiskBranch? branch)
                ? branch.Name
                : branchId.ToString();

            List<RiskPersonRef> named =
            [
                .. peopleIds
                    .Select(id => People.TryGetValue(id, out RiskSubject? person) ? person : null)
                    .Where(person => person is not null)
                    .Select(person => new RiskPersonRef { Id = person!.Id, Name = person.Name })
                    .OrderBy(person => person.Name, StringComparer.Ordinal),
            ];

            return new RiskAffected
            {
                Scope = RiskScope.Branch,
                Ids = [branchId],
                Label = $"{name} branch",
                Count = peopleIds.Count,
                BranchId = branchId,
                BranchName = name,
                // Named only where the list is short enough to be evidence. Two hundred
                // names on a staffing risk is a directory, not a finding.
                People = named.Count is > 0 and <= 25 ? named : null,
            };
        }

        // Everybody posted to a site, for a risk about the site rather than a person.
        public IReadOnlyCollection<Guid> At(Guid branchId) =>
        [
            .. Input.People
                .Where(person => person.BranchId == branchId)
                .Select(person => person.Id),
        ];
    }
}
