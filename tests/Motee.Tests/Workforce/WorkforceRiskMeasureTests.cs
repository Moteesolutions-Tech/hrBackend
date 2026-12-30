using Motee.Domain.Branches;
using Motee.Domain.Sickness;
using Motee.Domain.Workforce;

namespace Motee.Tests.Workforce;

// Reading a rule's figure when the rule is not firing.
//
// Written for a defect the frontend developer found: "Improvements achieved" could miss
// the results it exists to report. A risk whose problem had been fixed before anybody
// closed it was absent from detection, so the closure recorded the figure the risk opened
// with — before equalled after, and nothing showed.
//
// Detect answers "what is wrong today". Measure answers "where does this number stand",
// which is a different question and the one a closure asks. These pin the second.
//
// Pinned to 14 September 2026, to match WorkforceRiskDetectionTests.
public class WorkforceRiskMeasureTests
{
    private static readonly DateOnly Today = new(2026, 9, 14);

    private static readonly Guid Lagos = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Abuja = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid Ada = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid Bisi = Guid.Parse("44444444-4444-4444-4444-444444444444");

    // ── the case the defect was about ───────────────────────────────────────

    [Fact]
    public void ABranchThatHasClearedItsComplianceListMeasuresNought()
    {
        // Nothing outstanding anywhere, so the rule does not fire for either branch.
        Assert.Empty(WorkforceRiskDetection.Detect(Baseline()));

        IReadOnlyDictionary<string, RiskMetric> measured = Measure(input => input);

        Assert.Equal(0m, measured[$"{RiskRules.ComplianceDocs}:{Lagos}"].Value);
        Assert.Equal(0m, measured[$"{RiskRules.ComplianceDocs}:{Abuja}"].Value);
    }

    [Fact]
    public void SomebodyOffTheBradfordBoardMeasuresNoughtRatherThanNothing()
    {
        // The board drops anybody scoring nothing, so a cleared absence record is an
        // absent row — which is a score of nought and not an unknown.
        IReadOnlyDictionary<string, RiskMetric> measured = Measure(input => input with
        {
            Bradford = [Score(Ada, 240m, BradfordAction.FormalReview)],
        });

        Assert.Equal(240m, measured[$"{RiskRules.Bradford}:{Ada}"].Value);
        Assert.Equal(0m, measured[$"{RiskRules.Bradford}:{Bisi}"].Value);
    }

    [Fact]
    public void AFiguresRuleIsStillReadableAfterItStopsFiring()
    {
        // Attendance recovered to target: the rule is quiet, and the figure is 96.
        IReadOnlyDictionary<string, RiskMetric> measured = Measure(input => input with
        {
            Figures = [Figures(Lagos, (BranchKpi.Attendance, 96m))],
        });

        Assert.Empty(WorkforceRiskDetection.Detect(Amended(input => input with
        {
            Figures = [Figures(Lagos, (BranchKpi.Attendance, 96m))],
        })));

        Assert.Equal(96m, measured[$"{RiskRules.AttendanceTrend}:{Lagos}"].Value);
    }

    // ── it agrees with the rule it stands in for ────────────────────────────

    [Fact]
    public void AFiringRuleAndItsMeasurementReportTheSameFigure()
    {
        (BranchKpi Kpi, decimal Value)[] falling =
        [
            (BranchKpi.Attendance, 80m),
            (BranchKpi.Attendance, 95m),
        ];

        DetectedRisk risk = Assert.Single(
            WorkforceRiskDetection.Detect(Amended(input => input with
            {
                Figures = [Figures(Lagos, falling)],
            })),
            risk => string.Equals(
                risk.RuleId, RiskRules.AttendanceTrend, StringComparison.Ordinal));

        RiskMetric measured = Measure(input => input with
        {
            Figures = [Figures(Lagos, falling)],
        })[$"{RiskRules.AttendanceTrend}:{Lagos}"];

        // Same number, same words, same target. A before and after that disagreed about
        // which quantity was being compared would be worse than no figure at all.
        Assert.Equal(risk.Metric!.Value, measured.Value);
        Assert.Equal(risk.Metric.Label, measured.Label);
        Assert.Equal(risk.Metric.Target, measured.Target);
        Assert.Equal(risk.Metric.Unit, measured.Unit);
    }

    [Fact]
    public void AnOutstandingItemCountsTheSameWayItDoesInTheRule()
    {
        RiskDetectionInput input = Amended(baseline => baseline with
        {
            Compliance =
            [
                Check(Ada, RiskComplianceKind.Document, RiskComplianceState.Pending, null),
                Check(Ada, RiskComplianceKind.BackgroundCheck, RiskComplianceState.Expired,
                    Today.AddDays(-2), "DBS check"),
            ],
        });

        DetectedRisk risk = Assert.Single(WorkforceRiskDetection.Detect(input));

        Assert.Equal(
            risk.Metric!.Value,
            WorkforceRiskDetection.Measure(input)[$"{RiskRules.ComplianceDocs}:{Lagos}"].Value);
    }

    [Fact]
    public void EveryBranchIndicatorTheRulesJudgeCanBeRead()
    {
        IReadOnlyDictionary<string, RiskMetric> measured = Measure(input => input with
        {
            Figures =
            [
                Figures(
                    Lagos,
                    (BranchKpi.SicknessRate, 4m),
                    (BranchKpi.Attendance, 92m),
                    (BranchKpi.Staffing, 80m),
                    (BranchKpi.OverdueTasks, 6m),
                    (BranchKpi.Training, 70m),
                    (BranchKpi.Punctuality, 75m),
                    (BranchKpi.TaskCompletion, 60m),
                    (BranchKpi.Rating, 2.5m)),
            ],
        });

        Assert.Equal(4m, measured[$"{RiskRules.SicknessTrend}:{Lagos}"].Value);
        Assert.Equal(92m, measured[$"{RiskRules.AttendanceTrend}:{Lagos}"].Value);
        Assert.Equal(80m, measured[$"{RiskRules.Understaffed}:{Lagos}"].Value);
        Assert.Equal(6m, measured[$"{RiskRules.OverdueTasks}:{Lagos}"].Value);
        Assert.Equal(70m, measured[$"{RiskRules.KpiBelowTarget}:{Lagos}:training"].Value);
        Assert.Equal(75m, measured[$"{RiskRules.KpiBelowTarget}:{Lagos}:punctuality"].Value);
        Assert.Equal(60m, measured[$"{RiskRules.KpiBelowTarget}:{Lagos}:taskcompletion"].Value);
        Assert.Equal(2.5m, measured[$"{RiskRules.KpiBelowTarget}:{Lagos}:rating"].Value);
    }

    [Fact]
    public void ARatingIsMeasuredAsAScoreAndARateAsAPercentage()
    {
        IReadOnlyDictionary<string, RiskMetric> measured = Measure(input => input with
        {
            Figures = [Figures(Lagos, (BranchKpi.Rating, 2.5m), (BranchKpi.Training, 70m))],
        });

        Assert.Equal(
            RiskMetricUnit.Score, measured[$"{RiskRules.KpiBelowTarget}:{Lagos}:rating"].Unit);

        Assert.Equal(
            RiskMetricUnit.Percent,
            measured[$"{RiskRules.KpiBelowTarget}:{Lagos}:training"].Unit);
    }

    // ── what it declines to invent ──────────────────────────────────────────

    [Fact]
    public void AnIndicatorNothingCouldMeasureIsAbsentRatherThanNought()
    {
        // No shifts to measure attendance from. Reporting that as nought per cent would
        // invent a catastrophe, and reporting it as an improvement later would invent a
        // recovery from one.
        IReadOnlyDictionary<string, RiskMetric> measured = Measure(input => input with
        {
            Figures = [Nothing(Lagos, BranchKpi.Attendance)],
        });

        Assert.DoesNotContain($"{RiskRules.AttendanceTrend}:{Lagos}", measured.Keys);
    }

    [Fact]
    public void ARuleWithNoFigureOfItsOwnIsNotMeasured()
    {
        // Right to work and probation are dates, not quantities. There is no "before" to
        // improve on, which is why the register never reports them as improvements.
        IReadOnlyDictionary<string, RiskMetric> measured = Measure(input => input with
        {
            Compliance =
            [
                Check(Ada, RiskComplianceKind.RightToWork, RiskComplianceState.Expired,
                    Today.AddDays(-10)),
            ],
        });

        Assert.DoesNotContain($"{RiskRules.RtwExpired}:{Ada}", measured.Keys);
        Assert.DoesNotContain($"{RiskRules.ProbationOverdue}:{Ada}", measured.Keys);
    }

    // ── a measurement is not a judgement ────────────────────────────────────

    [Fact]
    public void TurningARuleOffDoesNotHideTheFigureItWasAbout()
    {
        // Somebody switched the rule off after a risk was raised under it. The work that
        // was done still has a result, and refusing to read it would lose it.
        IReadOnlyDictionary<string, RiskMetric> measured = Measure(input => input with
        {
            Settings = RiskRuleSettings.Default with
            {
                DisabledRules = [RiskRules.OverdueTasks],
            },
            Figures = [Figures(Lagos, (BranchKpi.OverdueTasks, 1m))],
        });

        Assert.Equal(1m, measured[$"{RiskRules.OverdueTasks}:{Lagos}"].Value);
    }

    [Fact]
    public void ACountryRuleDoesNotSilenceTheFiguresEither()
    {
        IReadOnlyDictionary<string, RiskMetric> measured = Measure(input => input with
        {
            Country = "ng",
            Figures = [Figures(Lagos, (BranchKpi.Staffing, 85m))],
        });

        Assert.Equal(85m, measured[$"{RiskRules.Understaffed}:{Lagos}"].Value);
    }

    // ── the fixture ─────────────────────────────────────────────────────────

    private static IReadOnlyDictionary<string, RiskMetric> Measure(
        Func<RiskDetectionInput, RiskDetectionInput> amend) =>
        WorkforceRiskDetection.Measure(Amended(amend));

    private static RiskDetectionInput Amended(
        Func<RiskDetectionInput, RiskDetectionInput> amend) =>
        amend(Baseline());

    private static RiskDetectionInput Baseline() => new()
    {
        AsOf = Today,
        Country = "GB",
        People =
        [
            Person(Ada, "Ada Obi", Lagos),
            Person(Bisi, "Bisi Eze", Abuja),
        ],
        Branches =
        [
            new RiskBranch { Id = Lagos, Name = "Lagos", Posted = 8 },
            new RiskBranch { Id = Abuja, Name = "Abuja", Posted = 4 },
        ],
    };

    private static RiskSubject Person(Guid id, string name, Guid branchId) => new()
    {
        Id = id,
        Name = name,
        BranchId = branchId,
        DepartmentName = "Operations",
    };

    private static RiskComplianceItem Check(
        Guid employeeId,
        RiskComplianceKind kind,
        RiskComplianceState state,
        DateOnly? expires,
        string label = "Share code") => new()
        {
            EmployeeId = employeeId,
            Label = label,
            Kind = kind,
            State = state,
            ExpiresOn = expires,
        };

    private static RiskBradfordRow Score(Guid employeeId, decimal score, BradfordAction action) =>
        new()
        {
            EmployeeId = employeeId,
            Score = score,
            Spells = 4,
            Days = 15m,
            Action = action,
        };

    // The first value for an indicator is this period; a second is the period before it.
    private static RiskBranchFigures Figures(
        Guid branchId,
        params (BranchKpi Kpi, decimal Value)[] values)
    {
        Dictionary<BranchKpi, decimal?> now = [];
        Dictionary<BranchKpi, decimal?> before = [];

        foreach ((BranchKpi kpi, decimal value) in values)
        {
            (now.ContainsKey(kpi) ? before : now)[kpi] = value;
        }

        return new RiskBranchFigures { BranchId = branchId, Values = now, Previous = before };
    }

    // An indicator present but unmeasurable, which is how the figures engine reports
    // "there was nothing to count".
    private static RiskBranchFigures Nothing(Guid branchId, BranchKpi kpi) => new()
    {
        BranchId = branchId,
        Values = new Dictionary<BranchKpi, decimal?> { [kpi] = null },
        Previous = new Dictionary<BranchKpi, decimal?> { [kpi] = null },
    };
}
