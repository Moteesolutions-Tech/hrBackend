using Motee.Domain.Branches;
using Motee.Domain.Sickness;
using Motee.Domain.Workflows;
using Motee.Domain.Workforce;

namespace Motee.Tests.Workforce;

// The eleven detection rules, and how a risk's status is derived from what HR did.
//
// Pinned to 14 September 2026 so "expires in 40 days" is a date and not a moving target.
public class WorkforceRiskDetectionTests
{
    private static readonly DateOnly Today = new(2026, 9, 14);

    private static readonly Guid Lagos = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Abuja = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid Ada = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid Bisi = Guid.Parse("44444444-4444-4444-4444-444444444444");

    // ── Right to work ───────────────────────────────────────────────────────

    [Fact]
    public void ALapsedRightToWorkCheckIsCritical()
    {
        DetectedRisk risk = Single(Detect(input => input with
        {
            Compliance =
            [
                Check(Ada, RiskComplianceKind.RightToWork, RiskComplianceState.Expired,
                    Today.AddDays(-10)),
            ],
        }));

        Assert.Equal(RiskRules.RtwExpired, risk.RuleId);
        Assert.Equal(WorkflowTaskPriority.Critical, risk.Priority);
        Assert.Equal(RiskKind.ExistingProblem, risk.Kind);
        Assert.Equal(RiskBasis.Actual, risk.Basis);
        Assert.Equal($"{RiskRules.RtwExpired}:{Ada}", risk.Id);
        Assert.Equal(RiskScope.Employee, risk.Affected.Scope);
        Assert.Equal("Ada Obi", risk.Affected.Label);
    }

    [Fact]
    public void ARightToWorkCheckInsideTheWarningWindowIsAnEmergingRisk()
    {
        DetectedRisk risk = Single(Detect(input => input with
        {
            Compliance =
            [
                Check(Ada, RiskComplianceKind.RightToWork, RiskComplianceState.InOrder,
                    Today.AddDays(40)),
            ],
        }));

        Assert.Equal(RiskRules.RtwExpiring, risk.RuleId);
        Assert.Equal(RiskKind.EmergingRisk, risk.Kind);

        // Forty days is inside the warning window and outside the thirty-day one.
        Assert.Equal(WorkflowTaskPriority.Normal, risk.Priority);
        Assert.Contains("40 days", risk.PriorityReason, StringComparison.Ordinal);
    }

    [Fact]
    public void AnExpiryInsideThirtyDaysIsHighRatherThanNormal()
    {
        DetectedRisk risk = Single(Detect(input => input with
        {
            Compliance =
            [
                Check(Ada, RiskComplianceKind.RightToWork, RiskComplianceState.InOrder,
                    Today.AddDays(12)),
            ],
        }));

        Assert.Equal(WorkflowTaskPriority.High, risk.Priority);

        // Seven days before it expires, which is the engine's own suggestion.
        Assert.Equal(5, risk.SuggestedDueDays);
    }

    [Fact]
    public void ALapsedCheckSilencesTheExpiringOneForTheSamePerson()
    {
        IReadOnlyList<DetectedRisk> risks = Detect(input => input with
        {
            Compliance =
            [
                Check(Ada, RiskComplianceKind.RightToWork, RiskComplianceState.Expired,
                    Today.AddDays(-5)),
                Check(Ada, RiskComplianceKind.RightToWork, RiskComplianceState.InOrder,
                    Today.AddDays(20)),
            ],
        });

        // One risk, not two: chasing a renewal for somebody whose evidence has already
        // lapsed is the lesser of the two things to do.
        Assert.DoesNotContain(risks, risk => risk.RuleId == RiskRules.RtwExpiring);
        Assert.Contains(risks, risk => risk.RuleId == RiskRules.RtwExpired);
    }

    [Fact]
    public void RightToWorkRulesDoNotRunOutsideTheUnitedKingdom()
    {
        IReadOnlyList<DetectedRisk> risks = Detect(input => input with
        {
            Country = "NG",
            Compliance =
            [
                Check(Ada, RiskComplianceKind.RightToWork, RiskComplianceState.Expired,
                    Today.AddDays(-5)),
            ],
        });

        Assert.DoesNotContain(risks, risk => risk.RuleId == RiskRules.RtwExpired);

        // It is still an outstanding compliance item, because in Nigeria nothing sharper
        // covers it.
        Assert.Contains(risks, risk => risk.RuleId == RiskRules.ComplianceDocs);
    }

    [Fact]
    public void GbAndUkAreTheSameCountry()
    {
        Assert.True(RiskRules.Applies(RiskRules.RtwExpired, "GB"));
        Assert.True(RiskRules.Applies(RiskRules.RtwExpired, "uk"));
        Assert.False(RiskRules.Applies(RiskRules.RtwExpired, "NG"));

        // A company with no country recorded gets no UK-only rule. Guessing would mean
        // applying UK immigration law to a Nigerian payroll.
        Assert.False(RiskRules.Applies(RiskRules.RtwExpired, null));
        Assert.True(RiskRules.Applies(RiskRules.Bradford, null));
    }

    // Knowingly different from the frontend, which drops every right-to-work document
    // from the branch rule in the UK and so hides a check nobody chased.
    [Fact]
    public void ARightToWorkCheckNobodyChasedIsStillAnOutstandingItem()
    {
        IReadOnlyList<DetectedRisk> risks = Detect(input => input with
        {
            Compliance =
            [
                Check(Ada, RiskComplianceKind.RightToWork, RiskComplianceState.Pending, null),
            ],
        });

        DetectedRisk outstanding = Assert.Single(risks);

        Assert.Equal(RiskRules.ComplianceDocs, outstanding.RuleId);
        Assert.Contains(
            outstanding.Evidence,
            item => item.Value.Contains("pending", StringComparison.Ordinal));
    }

    // ── Compliance documents ────────────────────────────────────────────────

    [Fact]
    public void OutstandingItemsGroupByBranchAndNameThePeopleBehindThem()
    {
        IReadOnlyList<DetectedRisk> risks = Detect(input => input with
        {
            Country = "NG",
            Compliance =
            [
                Check(Ada, RiskComplianceKind.Document, RiskComplianceState.Rejected, null),
                Check(Bisi, RiskComplianceKind.BackgroundCheck, RiskComplianceState.Expired,
                    Today.AddDays(-2)),
            ],
        });

        // Two branches, one risk each — Ada is at Lagos and Bisi at Abuja.
        Assert.Equal(2, risks.Count(risk => risk.RuleId == RiskRules.ComplianceDocs));

        DetectedRisk lagos = risks.First(risk =>
            risk.RuleId == RiskRules.ComplianceDocs && risk.Affected.BranchId == Lagos);

        Assert.Equal(RiskScope.Branch, lagos.Affected.Scope);
        Assert.Equal("Lagos branch", lagos.Affected.Label);
        Assert.Contains(
            lagos.Evidence,
            item => item.Value.Contains("Ada Obi", StringComparison.Ordinal));
    }

    [Fact]
    public void FiveOrMoreItemsAtOneBranchSuggestsTheProcessHasSlipped()
    {
        DetectedRisk risk = Single(Detect(input => input with
        {
            Country = "NG",
            Compliance =
            [
                .. Enumerable.Range(1, 5).Select(number =>
                    Check(
                        Ada,
                        RiskComplianceKind.Document,
                        RiskComplianceState.Rejected,
                        null,
                        $"Document {number}")),
            ],
        }));

        Assert.Equal(WorkflowTaskPriority.High, risk.Priority);
        Assert.Contains("the process", risk.PriorityReason, StringComparison.Ordinal);
        Assert.Equal(5m, risk.Metric?.Value);
    }

    [Fact]
    public void ADocumentInOrderIsNotAnOutstandingItem()
    {
        IReadOnlyList<DetectedRisk> risks = Detect(input => input with
        {
            Compliance =
            [
                Check(Ada, RiskComplianceKind.Document, RiskComplianceState.InOrder,
                    Today.AddDays(400)),
                Check(Bisi, RiskComplianceKind.Document, RiskComplianceState.InOrder, null),
            ],
        });

        Assert.Empty(risks);
    }

    // ── Bradford ────────────────────────────────────────────────────────────

    [Fact]
    public void AMonitoringScoreIsNotRaisedAsARisk()
    {
        IReadOnlyList<DetectedRisk> risks = Detect(input => input with
        {
            Bradford = [Score(Ada, 12m, BradfordAction.Monitor)],
        });

        Assert.Empty(risks);
    }

    [Theory]
    [InlineData(BradfordAction.ManagerReview, WorkflowTaskPriority.Normal, 10)]
    [InlineData(BradfordAction.FormalReview, WorkflowTaskPriority.High, 10)]
    [InlineData(BradfordAction.SeniorHrReview, WorkflowTaskPriority.Critical, 5)]
    public void TheBandDecidesThePriorityAndHowLongItMayWait(
        BradfordAction action,
        WorkflowTaskPriority priority,
        int days)
    {
        DetectedRisk risk = Single(Detect(input => input with
        {
            Bradford = [Score(Ada, 240m, action)],
        }));

        Assert.Equal(RiskRules.Bradford, risk.RuleId);
        Assert.Equal(priority, risk.Priority);
        Assert.Equal(days, risk.SuggestedDueDays);
        Assert.Equal(RiskCategory.Absence, risk.Category);

        // The fingerprint is the band, so a score drifting within its band does not
        // reopen a risk HR has closed.
        Assert.Equal(action.ToString(), risk.Fingerprint);
    }

    [Fact]
    public void ABradfordRowForSomebodyNoLongerInPostIsIgnored()
    {
        IReadOnlyList<DetectedRisk> risks = Detect(input => input with
        {
            Bradford = [Score(Guid.NewGuid(), 500m, BradfordAction.SeniorHrReview)],
        });

        Assert.Empty(risks);
    }

    // ── Trends ──────────────────────────────────────────────────────────────

    [Fact]
    public void RisingSicknessAboveTargetIsHighAndBelowTargetIsAnEarlyWarning()
    {
        DetectedRisk over = Single(Detect(input => input with
        {
            Figures = [Figures(Lagos, (BranchKpi.SicknessRate, 4.5m), (BranchKpi.SicknessRate, 2m))],
        }));

        Assert.Equal(RiskRules.SicknessTrend, over.RuleId);
        Assert.Equal(RiskBasis.Forecast, over.Basis);
        Assert.Equal(WorkflowTaskPriority.High, over.Priority);
        Assert.Equal("over", over.Fingerprint);

        DetectedRisk within = Single(Detect(input => input with
        {
            Figures = [Figures(Lagos, (BranchKpi.SicknessRate, 2.5m), (BranchKpi.SicknessRate, 1m))],
        }));

        Assert.Equal(WorkflowTaskPriority.Normal, within.Priority);
        Assert.Equal("within", within.Fingerprint);
        Assert.Contains("early warning", within.PriorityReason, StringComparison.Ordinal);
    }

    [Fact]
    public void ARiseSmallerThanTheThresholdIsNotATrend()
    {
        IReadOnlyList<DetectedRisk> risks = Detect(input => input with
        {
            Figures = [Figures(Lagos, (BranchKpi.SicknessRate, 2.5m), (BranchKpi.SicknessRate, 2m))],
        });

        Assert.Empty(risks);
    }

    [Fact]
    public void APeriodWithNoRecordsBehindItIsNotComparedAtAll()
    {
        IReadOnlyList<DetectedRisk> risks = Detect(input => input with
        {
            Figures =
            [
                new RiskBranchFigures
                {
                    BranchId = Lagos,
                    Values = new Dictionary<BranchKpi, decimal?> { [BranchKpi.SicknessRate] = 9m },
                    Previous = new Dictionary<BranchKpi, decimal?> { [BranchKpi.SicknessRate] = null },
                },
            ],
        });

        // Nine per cent against nothing is not a rise. A branch with no sickness records
        // last period has no previous rate, and treating null as nought would report
        // every new branch as a crisis.
        Assert.Empty(risks);
    }

    [Fact]
    public void FallingAttendanceReadsItsOwnThreshold()
    {
        DetectedRisk risk = Single(Detect(input => input with
        {
            Figures = [Figures(Lagos, (BranchKpi.Attendance, 91m), (BranchKpi.Attendance, 96m))],
        }));

        Assert.Equal(RiskRules.AttendanceTrend, risk.RuleId);
        Assert.Equal(RiskCategory.Attendance, risk.Category);

        // Falling and already below the 95% target.
        Assert.Equal(WorkflowTaskPriority.High, risk.Priority);

        IReadOnlyList<DetectedRisk> gentle = Detect(input => input with
        {
            Figures = [Figures(Lagos, (BranchKpi.Attendance, 94m), (BranchKpi.Attendance, 96m))],
        });

        // A two-point fall is inside the three-point threshold, so nothing is raised —
        // even though it has crossed the target.
        Assert.DoesNotContain(gentle, raised => raised.RuleId == RiskRules.AttendanceTrend);
    }

    // ── Branch targets ──────────────────────────────────────────────────────

    [Fact]
    public void StaffingWellBelowTargetIsAProblemAndASmallGapIsAnOpportunity()
    {
        DetectedRisk severe = Single(Detect(input => input with
        {
            Figures = [Figures(Lagos, (BranchKpi.Staffing, 72m))],
        }));

        Assert.Equal(RiskRules.Understaffed, severe.RuleId);
        Assert.Equal(RiskKind.ExistingProblem, severe.Kind);
        Assert.Equal(WorkflowTaskPriority.High, severe.Priority);
        Assert.Equal("Branch is understaffed", severe.Title);
        Assert.Equal("severe", severe.Fingerprint);

        DetectedRisk minor = Single(Detect(input => input with
        {
            Figures = [Figures(Lagos, (BranchKpi.Staffing, 95m))],
        }));

        Assert.Equal(RiskKind.Improvement, minor.Kind);
        Assert.Equal(WorkflowTaskPriority.Low, minor.Priority);
        Assert.Equal("minor", minor.Fingerprint);
    }

    [Fact]
    public void AFullyStaffedBranchRaisesNothing()
    {
        IReadOnlyList<DetectedRisk> risks = Detect(input => input with
        {
            Figures = [Figures(Lagos, (BranchKpi.Staffing, 100m))],
        });

        Assert.Empty(risks);
    }

    [Fact]
    public void DoubleTheToleratedBacklogIsHighPriority()
    {
        DetectedRisk doubled = Single(Detect(input => input with
        {
            Figures = [Figures(Lagos, (BranchKpi.OverdueTasks, 4m))],
        }));

        Assert.Equal(RiskRules.OverdueTasks, doubled.RuleId);
        Assert.Equal(RiskCategory.Workload, doubled.Category);
        Assert.Equal(WorkflowTaskPriority.High, doubled.Priority);
        Assert.Equal("double", doubled.Fingerprint);

        DetectedRisk over = Single(Detect(input => input with
        {
            Figures = [Figures(Lagos, (BranchKpi.OverdueTasks, 3m))],
        }));

        Assert.Equal(WorkflowTaskPriority.Normal, over.Priority);
        Assert.Equal("over", over.Fingerprint);
    }

    [Fact]
    public void AnIndicatorBelowTargetIsAnImprovementOpportunity()
    {
        DetectedRisk risk = Single(Detect(input => input with
        {
            Figures = [Figures(Lagos, (BranchKpi.Training, 60m))],
        }));

        Assert.Equal(RiskRules.KpiBelowTarget, risk.RuleId);
        Assert.Equal(RiskKind.Improvement, risk.Kind);
        Assert.Equal(RiskCategory.Learning, risk.Category);
        Assert.Equal($"{RiskRules.KpiBelowTarget}:{Lagos}:training", risk.Id);

        // A 25-point gap is wide enough to be worth somebody's time.
        Assert.Equal(WorkflowTaskPriority.Normal, risk.Priority);
    }

    [Fact]
    public void ARatingBelowTargetIsJudgedInStarsRatherThanPoints()
    {
        DetectedRisk wide = Single(Detect(input => input with
        {
            Figures = [Figures(Lagos, (BranchKpi.Rating, 2.9m))],
        }));

        // Six tenths of a star below 3.5, which is past the half-star band.
        Assert.Equal(WorkflowTaskPriority.Normal, wide.Priority);
        Assert.Equal(RiskCategory.Performance, wide.Category);
        Assert.Equal(RiskMetricUnit.Score, wide.Metric?.Unit);

        DetectedRisk narrow = Single(Detect(input => input with
        {
            Figures = [Figures(Lagos, (BranchKpi.Rating, 3.3m))],
        }));

        Assert.Equal(WorkflowTaskPriority.Low, narrow.Priority);
    }

    [Fact]
    public void AnIndicatorGapIsBandedSoASmallDriftDoesNotReopenAClosedRisk()
    {
        DetectedRisk first = Single(Detect(input => input with
        {
            Figures = [Figures(Lagos, (BranchKpi.Training, 70m))],
        }));

        DetectedRisk later = Single(Detect(input => input with
        {
            Figures = [Figures(Lagos, (BranchKpi.Training, 69m))],
        }));

        // Both gaps land in the same five-point band.
        Assert.Equal(first.Fingerprint, later.Fingerprint);

        DetectedRisk worse = Single(Detect(input => input with
        {
            Figures = [Figures(Lagos, (BranchKpi.Training, 50m))],
        }));

        Assert.NotEqual(first.Fingerprint, worse.Fingerprint);
    }

    [Fact]
    public void FiguresForABranchNobodyNamedAreIgnored()
    {
        IReadOnlyList<DetectedRisk> risks = Detect(input => input with
        {
            Branches = [],
            Figures = [Figures(Lagos, (BranchKpi.Staffing, 10m))],
        });

        Assert.Empty(risks);
    }

    // ── Probation ───────────────────────────────────────────────────────────

    [Fact]
    public void ProbationPastItsEndDateIsOverdue()
    {
        DetectedRisk risk = Single(Detect(input => input with
        {
            People = [Person(Ada, "Ada Obi", Lagos, Today.AddDays(-8), awaiting: true)],
        }));

        Assert.Equal(RiskRules.ProbationOverdue, risk.RuleId);
        Assert.Equal(WorkflowTaskPriority.Normal, risk.Priority);
        Assert.Contains(risk.Evidence, item => item.Value == "8");
    }

    [Fact]
    public void MoreThanThirtyDaysPastTheEndDateIsHigh()
    {
        DetectedRisk risk = Single(Detect(input => input with
        {
            People = [Person(Ada, "Ada Obi", Lagos, Today.AddDays(-45), awaiting: true)],
        }));

        Assert.Equal(WorkflowTaskPriority.High, risk.Priority);
    }

    [Fact]
    public void ProbationInsideTheWarningWindowIsFlaggedEarly()
    {
        DetectedRisk risk = Single(Detect(input => input with
        {
            People = [Person(Ada, "Ada Obi", Lagos, Today.AddDays(9), awaiting: true)],
        }));

        Assert.Equal(RiskRules.ProbationDue, risk.RuleId);
        Assert.Equal(RiskKind.EmergingRisk, risk.Kind);
        Assert.Equal(9, risk.SuggestedDueDays);
    }

    [Fact]
    public void ProbationEndingBeyondTheWindowIsNotYetAnybodysProblem()
    {
        IReadOnlyList<DetectedRisk> risks = Detect(input => input with
        {
            People = [Person(Ada, "Ada Obi", Lagos, Today.AddDays(60), awaiting: true)],
        });

        Assert.Empty(risks);
    }

    [Fact]
    public void AProbationSomebodyHasAlreadyDecidedIsNotChased()
    {
        IReadOnlyList<DetectedRisk> risks = Detect(input => input with
        {
            People = [Person(Ada, "Ada Obi", Lagos, Today.AddDays(-40), awaiting: false)],
        });

        Assert.Empty(risks);
    }

    // ── Settings and ordering ───────────────────────────────────────────────

    [Fact]
    public void ADisabledRuleProducesNothing()
    {
        IReadOnlyList<DetectedRisk> risks = Detect(input => input with
        {
            Settings = RiskRuleSettings.Default with
            {
                DisabledRules = [RiskRules.Understaffed],
            },
            Figures = [Figures(Lagos, (BranchKpi.Staffing, 40m))],
        });

        Assert.Empty(risks);
    }

    [Fact]
    public void ACompanysOwnThresholdsReplaceTheDefaults()
    {
        IReadOnlyList<DetectedRisk> risks = Detect(input => input with
        {
            Settings = RiskRuleSettings.Default with { ProbationWarningDays = 60 },
            People = [Person(Ada, "Ada Obi", Lagos, Today.AddDays(45), awaiting: true)],
        });

        DetectedRisk risk = Assert.Single(risks);

        Assert.Equal(RiskRules.ProbationDue, risk.RuleId);
        Assert.Contains("60-day", risk.PriorityReason, StringComparison.Ordinal);
    }

    [Fact]
    public void RisksAreOrderedMostUrgentFirstAndProblemsBeforeWarnings()
    {
        IReadOnlyList<DetectedRisk> risks = Detect(input => input with
        {
            Compliance =
            [
                Check(Ada, RiskComplianceKind.RightToWork, RiskComplianceState.Expired,
                    Today.AddDays(-1)),
            ],
            People =
            [
                Person(Ada, "Ada Obi", Lagos, Today.AddDays(5), awaiting: true),
                Person(Bisi, "Bisi Eze", Abuja, null, awaiting: false),
            ],
            Figures = [Figures(Lagos, (BranchKpi.Training, 80m))],
        });

        Assert.Equal(RiskRules.RtwExpired, risks[0].RuleId);
        Assert.Equal(RiskRules.ProbationDue, risks[1].RuleId);
        Assert.Equal(RiskRules.KpiBelowTarget, risks[^1].RuleId);
    }

    [Fact]
    public void TheSameEvidenceInADifferentOrderHasTheSameFingerprint()
    {
        string one = Single(Detect(input => input with
        {
            Country = "NG",
            Compliance =
            [
                Check(Ada, RiskComplianceKind.Document, RiskComplianceState.Rejected, null, "Passport"),
                Check(Ada, RiskComplianceKind.Document, RiskComplianceState.Rejected, null, "Visa"),
            ],
        })).Fingerprint;

        string two = Single(Detect(input => input with
        {
            Country = "NG",
            Compliance =
            [
                Check(Ada, RiskComplianceKind.Document, RiskComplianceState.Rejected, null, "Visa"),
                Check(Ada, RiskComplianceKind.Document, RiskComplianceState.Rejected, null, "Passport"),
            ],
        })).Fingerprint;

        Assert.Equal(one, two);
    }

    // ── Status derivation ───────────────────────────────────────────────────

    [Fact]
    public void ARiskNobodyHasTouchedIsNew()
    {
        Assert.Equal(RiskStatus.New, RiskRegister.Derive(Risk("abc"), null, null, 0));
        Assert.Equal(RiskStatus.New, RiskRegister.Derive(Risk("abc"), Record(), null, 0));
    }

    [Fact]
    public void ARecordWithHistoryAndNoPlanIsAcknowledged() =>
        Assert.Equal(RiskStatus.Acknowledged, RiskRegister.Derive(Risk("abc"), Record(), null, 1));

    [Fact]
    public void ARunningPlanIsInActionAndAFinishedOneAwaitsClosure()
    {
        Assert.Equal(
            RiskStatus.InAction,
            RiskRegister.Derive(Risk("abc"), Record(), RunState.Active, 1));

        Assert.Equal(
            RiskStatus.AwaitingClosure,
            RiskRegister.Derive(Risk("abc"), Record(), RunState.Completed, 1));
    }

    [Fact]
    public void AClosedRiskStaysClosedWhileItsEvidenceIsUnchanged()
    {
        WorkforceRiskRecord record = Record();
        record.ClosedAt = DateTimeOffset.UnixEpoch;
        record.Outcome = RiskOutcome.Resolved;
        record.ClosureFingerprint = "abc";

        Assert.Equal(RiskStatus.Closed, RiskRegister.Derive(Risk("abc"), record, null, 2));

        // Gone quiet altogether: still closed, and still listed, because the outcome is
        // the thing the register exists to record.
        Assert.Equal(RiskStatus.Closed, RiskRegister.Derive(null, record, null, 2));
    }

    [Fact]
    public void AClosedRiskWhoseEvidenceChangedHasComeBack()
    {
        WorkforceRiskRecord record = Record();
        record.ClosedAt = DateTimeOffset.UnixEpoch;
        record.Outcome = RiskOutcome.Resolved;
        record.ClosureFingerprint = "abc";

        Assert.Equal(RiskStatus.Reopened, RiskRegister.Derive(Risk("def"), record, null, 2));
    }

    [Fact]
    public void AClosureRecordedAsUnresolvedReopensWhateverTheEvidenceSays()
    {
        WorkforceRiskRecord record = Record();
        record.ClosedAt = DateTimeOffset.UnixEpoch;
        record.Outcome = RiskOutcome.NotResolved;
        record.ClosureFingerprint = "abc";

        Assert.Equal(RiskStatus.Reopened, RiskRegister.Derive(Risk("abc"), record, null, 2));
    }

    [Fact]
    public void ADismissedRiskComesBackWhenItsEvidenceChanges()
    {
        WorkforceRiskRecord record = Record();
        record.DismissedAt = DateTimeOffset.UnixEpoch;

        Assert.Equal(RiskStatus.Dismissed, RiskRegister.Derive(Risk("abc"), record, null, 1));
        Assert.Equal(RiskStatus.Reopened, RiskRegister.Derive(Risk("def"), record, null, 1));
    }

    [Fact]
    public void ARiskThatCameBackAndHasNoNewPlanYetReadsAsReopened()
    {
        WorkforceRiskRecord record = Record();
        record.RecurrenceCount = 1;

        Assert.Equal(RiskStatus.Reopened, RiskRegister.Derive(Risk("abc"), record, null, 3));

        // Until somebody starts the next plan, at which point it is being worked on.
        Assert.Equal(
            RiskStatus.InAction,
            RiskRegister.Derive(Risk("abc"), record, RunState.Active, 3));
    }

    [Fact]
    public void AnEmptyPlanIsNotAFinishedPlan() =>
        Assert.Equal(RunState.Active, RiskRegister.StateOf([], null));

    [Fact]
    public void ACancelledPlanIsCancelledHoweverMuchOfItWasDone() =>
        Assert.Equal(
            RunState.Cancelled,
            RiskRegister.StateOf([Step(RunTaskState.Completed)], DateTimeOffset.UnixEpoch));

    [Fact]
    public void SkippedWorkCountsAsSettled() =>
        Assert.Equal(
            RunState.Completed,
            RiskRegister.StateOf(
                [Step(RunTaskState.Completed), Step(RunTaskState.Skipped)], null));

    [Fact]
    public void WorkPastItsDateIsOverdueAndEscalatesOnlyWithAGracePeriod()
    {
        WorkforceRiskTask late = Step(RunTaskState.NotStarted, Today.AddDays(-9));

        Assert.Equal(RunTaskStatus.Overdue, RiskRegister.StatusOf(late, Today));
        Assert.Equal(9, RiskRegister.DaysOverdue(late, Today));
        Assert.False(RiskRegister.HasEscalated(late, Today));

        late.EscalateAfterDays = 5;
        Assert.True(RiskRegister.HasEscalated(late, Today));

        late.State = RunTaskState.Completed;
        Assert.Equal(0, RiskRegister.DaysOverdue(late, Today));
        Assert.False(RiskRegister.HasEscalated(late, Today));
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private static IReadOnlyList<DetectedRisk> Detect(
        Func<RiskDetectionInput, RiskDetectionInput> amend) =>
        WorkforceRiskDetection.Detect(amend(Baseline()));

    private static DetectedRisk Single(IReadOnlyList<DetectedRisk> risks) => Assert.Single(risks);

    private static RiskDetectionInput Baseline() => new()
    {
        AsOf = Today,

        // The UK by default, so the right-to-work rules run unless a test says otherwise.
        Country = "GB",
        People =
        [
            Person(Ada, "Ada Obi", Lagos, null, awaiting: false),
            Person(Bisi, "Bisi Eze", Abuja, null, awaiting: false),
        ],
        Branches =
        [
            new RiskBranch { Id = Lagos, Name = "Lagos", HeadcountTarget = 10, Posted = 8 },
            new RiskBranch { Id = Abuja, Name = "Abuja", HeadcountTarget = 4, Posted = 4 },
        ],
    };

    private static RiskSubject Person(
        Guid id,
        string name,
        Guid branchId,
        DateOnly? probationEnds,
        bool awaiting) => new()
        {
            Id = id,
            Name = name,
            BranchId = branchId,
            DepartmentName = "Operations",
            ProbationEndDate = probationEnds,
            AwaitingProbationDecision = awaiting,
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

    // One branch's figures. The first value is this period; a second entry for the same
    // indicator is the period before it.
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

    private static DetectedRisk Risk(string fingerprint) => new()
    {
        Id = "bradford:1",
        RuleId = RiskRules.Bradford,
        Kind = RiskKind.ExistingProblem,
        Basis = RiskBasis.Actual,
        Category = RiskCategory.Absence,
        Priority = WorkflowTaskPriority.Normal,
        Title = "Bradford Factor review threshold reached",
        Evidence = [],
        Affected = new RiskAffected
        {
            Scope = RiskScope.Employee,
            Ids = [Ada],
            Label = "Ada Obi",
            Count = 1,
        },
        Impact = "—",
        PriorityReason = "—",
        RecommendedAction = "—",
        SuggestedDueDays = 10,
        SourceHref = "/time-payroll/sickness",
        SourceLabel = "Sickness & Absence",
        Fingerprint = fingerprint,
        DetectedOn = Today,
    };

    private static WorkforceRiskRecord Record() => new()
    {
        Id = Guid.NewGuid(),
        TenantId = Guid.NewGuid(),
        RiskId = "bradford:1",
        RuleId = RiskRules.Bradford,
        Snapshot = Risk("abc"),
    };

    private static WorkforceRiskTask Step(RunTaskState state, DateOnly? dueOn = null) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = Guid.NewGuid(),
        PlanId = Guid.NewGuid(),
        Sequence = 1,
        Title = "Do the thing",
        AssigneeName = "Ada Obi",
        State = state,
        DueOn = dueOn ?? Today.AddDays(7),
    };
}
