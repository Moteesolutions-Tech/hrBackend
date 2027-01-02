using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Workforce;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Domain.Organisation;
using Motee.Domain.Workflows;
using Motee.Domain.Workforce;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// The risk register against real records.
//
// The rules themselves are settled in WorkforceRiskDetectionTests without a database.
// What is pinned here is everything between the records and them: that nothing is stored
// until somebody acts, that a decision survives the rule going quiet, that a risk coming
// back gets a fresh plan rather than reusing the one that did not work, and that a
// branch-scoped caller is only told about their own site.
//
// Pinned to 14 September 2026. A UK company, so the right-to-work rules run.
[Collection(PostgresCollection.Name)]
public class WorkforceRiskServiceTests(PostgresFixture fixture)
{
    private static readonly DateOnly Pinned = new(2026, 9, 14);

    private readonly MovableClock _clock = new(
        new DateTimeOffset(Pinned.ToDateTime(new TimeOnly(9, 0)), TimeSpan.Zero));

    private Guid _tenantId;
    private Guid _ownerUserId;
    private Guid _adaId;
    private Guid _bisiId;

    // A third person, so a plan can name an owner and a verifier who are not each other
    // and neither of whom is the person the risk is about. Carries no checks of her own,
    // so she adds nobody to the register.
    private Guid _chikaId;
    private Guid _manchesterId;
    private Guid _londonId;

    private string AdasRisk => $"{RiskRules.RtwExpired}:{_adaId}";

    private async Task<ServiceProvider> ArrangeAsync(bool secondBranch = false)
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await fixture.ResetAsync();

        RegisterTenantResult registration = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Owner",
            LastName = "Whitfield",
            Email = "owner@acme.co.uk",
            CompanyName = "Acme Limited",
            Password = "correct-horse",
            CountryCode = "GB",
        });

        Assert.True(registration.Succeeded, string.Join("; ", registration.Errors));

        _tenantId = registration.TenantId;
        _ownerUserId = registration.UserId;

        ServiceProvider provider = fixture.BuildProvider(
            services => services.AddSingleton<TimeProvider>(_clock));

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            _ownerUserId.ToString();

        _manchesterId = Guid.NewGuid();
        _londonId = Guid.NewGuid();
        _adaId = Guid.NewGuid();
        _bisiId = Guid.NewGuid();
        _chikaId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            // No headcount targets. Staffing then has no denominator and the branch
            // rules stay quiet, which keeps these tests about the one risk they seed.
            seed.Branches.Add(Branch(_manchesterId, "Manchester", "MAN"));
            seed.Branches.Add(Branch(_londonId, "London", "LDN"));

            seed.Employees.Add(Person(_adaId, "Ada", "Okafor", _manchesterId));
            seed.Employees.Add(Person(_bisiId, "Bisi", "Eze", _londonId));
            seed.Employees.Add(Person(_chikaId, "Chika", "Nwosu", _londonId));

            // Saved before the checks. The model does not carry the relationship between
            // a check and its employee, so EF cannot order the two inserts itself and
            // the database's own foreign key refuses the check.
            await seed.SaveChangesAsync();

            // Ada's right to work lapsed a fortnight ago: one critical risk, detected
            // and never stored.
            seed.EmployeeBackgroundChecks.Add(
                Check(_adaId, BackgroundCheckStatus.Expired, Pinned.AddDays(-14)));

            if (secondBranch)
            {
                seed.EmployeeBackgroundChecks.Add(
                    Check(_bisiId, BackgroundCheckStatus.Expired, Pinned.AddDays(-3)));
            }

            await seed.SaveChangesAsync();
        }

        return provider;
    }

    // ── Reading ─────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task TheRegisterDetectsARiskNobodyEverTypedIn()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        RiskRegisterDto register = await RegisterAsync(provider);

        RiskEntryDto entry = Assert.Single(register.Entries);

        Assert.Equal(AdasRisk, entry.RiskId);
        Assert.Equal(RiskRules.RtwExpired, entry.Risk.RuleId);
        Assert.Equal(WorkflowTaskPriority.Critical, entry.Risk.Priority);
        Assert.Equal(RiskStatus.New, entry.Status);
        Assert.True(entry.Detected);
        Assert.Equal("Ada Okafor", entry.Risk.Affected.Label);
        Assert.Equal("Manchester", entry.Risk.Affected.BranchName);
        Assert.Equal(Pinned, entry.Risk.DetectedOn);

        // Nothing stored, and the recommendation on offer is the engine's.
        Assert.Null(entry.RowVersion);
        Assert.Equal(entry.Risk.RecommendedAction, entry.Recommendation);
        Assert.Equal($"{_tenantId}::{AdasRisk}", entry.Key);

        Assert.Equal(1, register.Summary.Open);
        Assert.Equal(1, register.Summary.OpenByKind[RiskKind.ExistingProblem]);
        Assert.Equal(RiskRules.All.Count, register.Rules.Count);
        Assert.Equal(Pinned, register.AsOf);
    }

    [SkippableFact]
    public async Task ReadingTheRegisterStoresNothing()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await RegisterAsync(provider);
        await RegisterAsync(provider);

        await using MoteeDbContext context = fixture.CreateContext(_tenantId);

        Assert.Equal(0, await context.WorkforceRiskRecords.CountAsync());
        Assert.Equal(0, await context.WorkforceRiskEvents.CountAsync());
    }

    [SkippableFact]
    public async Task ABranchScopedCallerIsOnlyToldAboutTheirOwnSite()
    {
        await using ServiceProvider provider = await ArrangeAsync(secondBranch: true);

        Assert.Equal(2, (await RegisterAsync(provider)).Entries.Count);

        RiskRegisterDto manchester = await RegisterAsync(
            provider, viewer: Viewer.Of(DataScope.Branches(_manchesterId), null));

        RiskEntryDto entry = Assert.Single(manchester.Entries);

        Assert.Equal(AdasRisk, entry.RiskId);
    }

    [SkippableFact]
    public async Task ADisabledRuleDisappearsFromTheRegister()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        RiskSettingsResult saved = await Service(provider).SaveSettingsAsync(
            new RiskSettingsRequest
            {
                Thresholds = RiskRuleSettings.Default with
                {
                    DisabledRules = [RiskRules.RtwExpired],
                },
            });

        Assert.True(saved.Succeeded, saved.Refusal.ToString());

        Assert.Empty((await RegisterAsync(provider)).Entries);
    }

    [SkippableFact]
    public async Task AThresholdOutsideWhatTheRuleCanMeanIsRefused()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            RiskRefusal.InvalidThreshold,
            (await Service(provider).SaveSettingsAsync(new RiskSettingsRequest
            {
                Thresholds = RiskRuleSettings.Default with { UnderstaffedBelowPct = 400m },
            })).Refusal);

        Assert.Equal(
            RiskRefusal.InvalidThreshold,
            (await Service(provider).SaveSettingsAsync(new RiskSettingsRequest
            {
                Thresholds = RiskRuleSettings.Default with { RtwWarningDays = -1 },
            })).Refusal);

        // A rule nobody has written cannot be switched off.
        Assert.Equal(
            RiskRefusal.InvalidThreshold,
            (await Service(provider).SaveSettingsAsync(new RiskSettingsRequest
            {
                Thresholds = RiskRuleSettings.Default with { DisabledRules = ["made-up"] },
            })).Refusal);
    }

    [SkippableFact]
    public async Task SettingsReadAsTheDefaultsUntilSomebodyChangesThem()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        RiskSettingsDto before = await Service(provider).SettingsAsync();

        Assert.Equal(60, before.Thresholds.RtwWarningDays);
        Assert.Null(before.UpdatedAt);
        Assert.Null(before.RowVersion);

        await Service(provider).SaveSettingsAsync(new RiskSettingsRequest
        {
            Thresholds = RiskRuleSettings.Default with { RtwWarningDays = 90 },
        });

        RiskSettingsDto after = await Service(provider).SettingsAsync();

        Assert.Equal(90, after.Thresholds.RtwWarningDays);
        Assert.NotNull(after.UpdatedAt);
        Assert.NotNull(after.RowVersion);
    }

    [SkippableFact]
    public async Task AnUnknownRiskIsNotFound()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            RiskRefusal.NotFound,
            (await Service(provider).GetAsync("made-up:1", Viewer.Everything)).Refusal);

        Assert.Equal(
            RiskRefusal.NotFound,
            (await Service(provider).AcknowledgeAsync(
                "made-up:1", new RiskNoteRequest(), Viewer.Everything)).Refusal);
    }

    // ── Acting on a risk ────────────────────────────────────────────────────

    [SkippableFact]
    public async Task AcknowledgingWritesTheRecordAndKeepsTheDetectionWithIt()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        RiskEntryResult result = await Service(provider).AcknowledgeAsync(
            AdasRisk, new RiskNoteRequest { Note = "Chasing her share code" }, Viewer.Everything);

        Assert.True(result.Succeeded, result.Refusal.ToString());

        RiskEntryDto entry = result.Entry!;

        Assert.Equal(RiskStatus.Acknowledged, entry.Status);
        Assert.NotNull(entry.RowVersion);

        RiskEventDto logged = Assert.Single(entry.History);

        Assert.Equal(RiskEventAction.Acknowledged, logged.Action);
        Assert.Equal("Chasing her share code", logged.Note);
        Assert.Equal("Owner Whitfield", logged.By);

        await using MoteeDbContext context = fixture.CreateContext(_tenantId);

        WorkforceRiskRecord stored = await context.WorkforceRiskRecords.SingleAsync();

        // The detection as it stood, kept for the audit trail.
        Assert.Equal(AdasRisk, stored.RiskId);
        Assert.Equal(RiskRules.RtwExpired, stored.RuleId);
        Assert.Equal("Right-to-work evidence has lapsed", stored.Snapshot.Title);
        Assert.Equal(0, stored.Attempt);
    }

    [SkippableFact]
    public async Task HrsOwnWordingReplacesTheEnginesAndCanBeSignedOff()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        RiskEntryResult result = await Service(provider).RecommendAsync(
            AdasRisk,
            new RiskRecommendationRequest
            {
                Recommendation = "Suspend from the rota until the check is redone.",
                Approve = true,
            },
            Viewer.Everything);

        Assert.True(result.Succeeded, result.Refusal.ToString());

        RiskEntryDto entry = result.Entry!;

        Assert.Equal("Suspend from the rota until the check is redone.", entry.Recommendation);
        Assert.Equal("Owner Whitfield", entry.RecommendationApprovedBy);
        Assert.NotNull(entry.RecommendationApprovedAt);

        Assert.Contains(entry.History, line => line.Action == RiskEventAction.RecommendationEdited);
        Assert.Contains(
            entry.History, line => line.Action == RiskEventAction.RecommendationApproved);
    }

    [SkippableFact]
    public async Task AmendingAgainWithdrawsTheSignOff()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await Service(provider).RecommendAsync(
            AdasRisk,
            new RiskRecommendationRequest { Recommendation = "First go", Approve = true },
            Viewer.Everything);

        RiskEntryResult second = await Service(provider).RecommendAsync(
            AdasRisk,
            new RiskRecommendationRequest { Recommendation = "Second thoughts" },
            Viewer.Everything);

        Assert.True(second.Succeeded, second.Refusal.ToString());

        // An amended recommendation is no longer the one somebody approved.
        Assert.Null(second.Entry!.RecommendationApprovedBy);
        Assert.Null(second.Entry.RecommendationApprovedAt);
    }

    [SkippableFact]
    public async Task ClearingTheAmendmentPutsTheEnginesSuggestionBack()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await Service(provider).RecommendAsync(
            AdasRisk,
            new RiskRecommendationRequest { Recommendation = "Mine" },
            Viewer.Everything);

        RiskEntryResult cleared = await Service(provider).RecommendAsync(
            AdasRisk, new RiskRecommendationRequest { Recommendation = "  " }, Viewer.Everything);

        Assert.Equal(cleared.Entry!.Risk.RecommendedAction, cleared.Entry.Recommendation);
    }

    [SkippableFact]
    public async Task AStaleRowVersionIsRefused()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await Service(provider).AcknowledgeAsync(
            AdasRisk, new RiskNoteRequest(), Viewer.Everything);

        Assert.Equal(
            RiskRefusal.StaleVersion,
            (await Service(provider).AcknowledgeAsync(
                AdasRisk,
                new RiskNoteRequest { RowVersion = "1" },
                Viewer.Everything)).Refusal);
    }

    // ── Action plans ────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task AnActionPlanPutsTheRiskInActionAndNamesItsOwner()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        RiskEntryResult result = await Service(provider).PlanAsync(
            AdasRisk,
            new RiskPlanRequest
            {
                Title = "Redo Ada's right-to-work check",
                Tasks =
                [
                    new RiskTaskInput
                    {
                        Title = "Ask Ada for her share code",
                        AssigneeEmployeeId = _bisiId,
                        DueOn = Pinned.AddDays(2),
                        Priority = WorkflowTaskPriority.Critical,
                        EscalateAfterDays = 1,
                    },
                    new RiskTaskInput { Title = "Record the fresh check" },
                ],
            },
            Viewer.Everything);

        Assert.True(result.Succeeded, result.Refusal.ToString());

        RiskEntryDto entry = result.Entry!;

        Assert.Equal(RiskStatus.InAction, entry.Status);
        Assert.Equal("Bisi Eze", entry.Owner);
        Assert.Equal(Pinned.AddDays(2), entry.DueDate);
        Assert.False(entry.Overdue);

        RiskPlanDto plan = entry.Plan!;

        Assert.Equal(1, plan.Attempt);
        Assert.Equal("Redo Ada's right-to-work check", plan.Title);
        Assert.Equal(RunState.Active, plan.State);
        Assert.Equal(2, plan.Tally.Tasks);
        Assert.Equal(0, plan.Tally.PercentComplete);

        // The second step had no date, so it inherits the engine's own urgency — three
        // days for a lapsed right-to-work check.
        Assert.Equal(Pinned.AddDays(3), plan.Tasks[1].DueOn);
        Assert.Equal("Unassigned", plan.Tasks[1].AssigneeName);
        Assert.Contains(entry.History, line => line.Action == RiskEventAction.ActionPlanCreated);
    }

    [SkippableFact]
    public async Task APlanNeedsAtLeastOneStepAndNoMoreThanTwenty()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            RiskRefusal.NoTasks,
            (await Service(provider).PlanAsync(
                AdasRisk, new RiskPlanRequest(), Viewer.Everything)).Refusal);

        Assert.Equal(
            RiskRefusal.TooManyTasks,
            (await Service(provider).PlanAsync(
                AdasRisk,
                new RiskPlanRequest
                {
                    Tasks =
                    [
                        .. Enumerable.Range(1, RiskRegister.MostTasks + 1)
                            .Select(number => new RiskTaskInput { Title = $"Step {number}" }),
                    ],
                },
                Viewer.Everything)).Refusal);

        // Neither refusal left a record behind saying somebody acted.
        await using MoteeDbContext context = fixture.CreateContext(_tenantId);

        Assert.Equal(0, await context.WorkforceRiskRecords.CountAsync());
    }

    [SkippableFact]
    public async Task AStepCannotBeGivenToSomebodyTheCallerCannotSee()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            RiskRefusal.AssigneeNotFound,
            (await Service(provider).PlanAsync(
                AdasRisk,
                new RiskPlanRequest
                {
                    Tasks = [new RiskTaskInput { Title = "Chase it", AssigneeEmployeeId = _bisiId }],
                },
                Viewer.Of(DataScope.Branches(_manchesterId), null))).Refusal);
    }

    [SkippableFact]
    public async Task ASecondPlanIsRefusedWhileOneIsStillRunning()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await PlanAsync(provider);

        Assert.Equal(
            RiskRefusal.PlanAlreadyRunning,
            (await Service(provider).PlanAsync(
                AdasRisk,
                new RiskPlanRequest { Tasks = [new RiskTaskInput { Title = "Again" }] },
                Viewer.Everything)).Refusal);
    }

    [SkippableFact]
    public async Task FinishingEveryStepLeavesTheRiskAwaitingClosure()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        RiskEntryDto planned = await PlanAsync(provider);

        RiskEntryResult result = await Service(provider).UpdateTaskAsync(
            AdasRisk,
            planned.Plan!.Tasks[0].Id,
            new RiskTaskRequest
            {
                State = RunTaskState.Completed,
                Note = "Share code verified",
                RowVersion = planned.Plan.Tasks[0].RowVersion,
            },
            Viewer.Everything);

        Assert.True(result.Succeeded, result.Refusal.ToString());

        RiskEntryDto entry = result.Entry!;

        Assert.Equal(RiskStatus.AwaitingClosure, entry.Status);
        Assert.Equal(RunState.Completed, entry.Plan!.State);
        Assert.Equal(100, entry.Plan.Tally.PercentComplete);
        Assert.Equal(RunTaskStatus.Completed, entry.Plan.Tasks[0].Status);
        Assert.NotNull(entry.Plan.Tasks[0].CompletedAt);
    }

    [SkippableFact]
    public async Task AStepPastItsDateShowsTheRiskAsOverdue()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await PlanAsync(provider, due: Pinned.AddDays(1));

        _clock.Advance(TimeSpan.FromDays(9));

        RiskEntryDto entry = Assert.Single((await RegisterAsync(provider)).Entries);

        Assert.True(entry.Overdue);
        Assert.Equal(RiskStatus.InAction, entry.Status);
        Assert.Equal(8, entry.Plan!.Tasks[0].DaysOverdue);

        // No grace period was set, so it is late and not escalated.
        Assert.False(entry.Escalated);
        Assert.Equal(1, (await RegisterAsync(provider)).Summary.OverdueActions);
    }

    [SkippableFact]
    public async Task AStepForAnotherRisksPlanIsNotFound()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await PlanAsync(provider);

        Assert.Equal(
            RiskRefusal.TaskNotFound,
            (await Service(provider).UpdateTaskAsync(
                AdasRisk,
                Guid.NewGuid(),
                new RiskTaskRequest { State = RunTaskState.Completed },
                Viewer.Everything)).Refusal);
    }

    // ── Who may be named on a plan ──────────────────────────────────────────
    //
    // The screen has refused all of this from the start and the service accepted it, so
    // anything that is not their form could write a plan that marks itself off. Both rules
    // are the client's own, matched deliberately: see action-plan-dialog.tsx.

    [SkippableFact]
    public async Task AStepCannotBeOwnedAndVerifiedByTheSamePerson()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            RiskRefusal.OwnerIsVerifier,
            (await Service(provider).PlanAsync(
                AdasRisk,
                new RiskPlanRequest
                {
                    Tasks =
                    [
                        new RiskTaskInput
                        {
                            Title = "Chase the share code",
                            AssigneeEmployeeId = _bisiId,
                            ReviewerEmployeeId = _bisiId,
                        },
                    ],
                },
                Viewer.Everything)).Refusal);

        // And nothing was written on the way to refusing.
        await using MoteeDbContext context = fixture.CreateContext(_tenantId);

        Assert.Equal(0, await context.WorkforceRiskRecords.CountAsync());
    }

    // Per step, not across the plan. The client's own plan has the verifier signing step
    // one off and then holding a "verify the result" step of their own — a rule that
    // refused one person appearing in both roles anywhere would refuse every plan the
    // screen sends.
    [SkippableFact]
    public async Task ButTheOwnerOfOneStepMayVerifyAnother()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        RiskEntryResult result = await Service(provider).PlanAsync(
            AdasRisk,
            new RiskPlanRequest
            {
                Tasks =
                [
                    new RiskTaskInput
                    {
                        Title = "Act on: right to work lapsed",
                        AssigneeEmployeeId = _bisiId,
                        ReviewerEmployeeId = _chikaId,
                    },
                    new RiskTaskInput
                    {
                        Title = "Verify: right to work lapsed",
                        AssigneeEmployeeId = _chikaId,
                    },
                ],
            },
            Viewer.Everything);

        Assert.True(result.Succeeded, result.Refusal.ToString());
        Assert.Equal(2, result.Entry!.Plan!.Tally.Tasks);
    }

    // Ada's lapsed right-to-work check is Ada's risk. Handing her the step that chases it
    // makes her the person who reports whether it was dealt with.
    [SkippableFact]
    public async Task ThePersonARiskIsAboutCannotOwnAStepOfIt()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            RiskRefusal.SubjectCannotAct,
            (await Service(provider).PlanAsync(
                AdasRisk,
                new RiskPlanRequest
                {
                    Tasks =
                    [
                        new RiskTaskInput
                        {
                            Title = "Ask Ada for her share code",
                            AssigneeEmployeeId = _adaId,
                        },
                    ],
                },
                Viewer.Everything)).Refusal);
    }

    [SkippableFact]
    public async Task NorVerifyOne()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            RiskRefusal.SubjectCannotAct,
            (await Service(provider).PlanAsync(
                AdasRisk,
                new RiskPlanRequest
                {
                    Tasks =
                    [
                        new RiskTaskInput
                        {
                            Title = "Record the fresh check",
                            AssigneeEmployeeId = _bisiId,
                            ReviewerEmployeeId = _adaId,
                        },
                    ],
                },
                Viewer.Everything)).Refusal);
    }

    // Both rules hold on the edit route as well. Enforcing them only where the plan is
    // created is not enforcing them: this is the route that reassigns a step.
    [SkippableFact]
    public async Task AStepCannotBeReassignedToTheSubjectAfterwards()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        RiskEntryDto planned = await PlanAsync(provider);
        RiskTaskDto step = planned.Plan!.Tasks[0];

        Assert.Equal(
            RiskRefusal.SubjectCannotAct,
            (await Service(provider).UpdateTaskAsync(
                AdasRisk,
                step.Id,
                new RiskTaskRequest
                {
                    AssigneeEmployeeId = _adaId,
                    RowVersion = step.RowVersion,
                },
                Viewer.Everything)).Refusal);
    }

    // Judged on who the step would end up with. The request says nothing about the owner,
    // and the verifier it names is already holding it.
    [SkippableFact]
    public async Task NorVerifiedByWhoeverAlreadyOwnsIt()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        RiskEntryDto planned = await PlanAsync(provider);
        RiskTaskDto step = planned.Plan!.Tasks[0];

        Assert.Equal(
            RiskRefusal.OwnerIsVerifier,
            (await Service(provider).UpdateTaskAsync(
                AdasRisk,
                step.Id,
                new RiskTaskRequest
                {
                    ReviewerEmployeeId = _bisiId,
                    RowVersion = step.RowVersion,
                },
                Viewer.Everything)).Refusal);
    }

    // ── Closing, dismissing, coming back ────────────────────────────────────

    [SkippableFact]
    public async Task ClosingNeedsEvidenceOfWhatWasDone()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            RiskRefusal.EvidenceRequired,
            (await Service(provider).CloseAsync(
                AdasRisk,
                new RiskClosureRequest { Outcome = RiskOutcome.Resolved, Evidence = "   " },
                Viewer.Everything)).Refusal);
    }

    [SkippableFact]
    public async Task ClosingRecordsTheOutcomeTheEvidenceAndWhoSaidSo()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        RiskEntryResult result = await Service(provider).CloseAsync(
            AdasRisk,
            new RiskClosureRequest
            {
                Outcome = RiskOutcome.Resolved,
                Evidence = "Fresh share code checked on 16 September, reference AB123.",
            },
            Viewer.Everything);

        Assert.True(result.Succeeded, result.Refusal.ToString());

        RiskEntryDto entry = result.Entry!;

        Assert.Equal(RiskStatus.Closed, entry.Status);
        Assert.Equal(RiskOutcome.Resolved, entry.Closure!.Outcome);
        Assert.Equal("Owner Whitfield", entry.Closure.By);
        Assert.Contains("AB123", entry.Closure.Evidence, StringComparison.Ordinal);

        // Closed is no longer open, and the register still carries the row.
        RiskRegisterDto register = await RegisterAsync(provider);

        Assert.Equal(0, register.Summary.Open);
        Assert.Equal(1, register.Summary.Closed);
        Assert.Single(register.Entries);

        // And it is gone from the open-only view, which is what the screen asks for.
        Assert.Empty((await RegisterAsync(provider, openOnly: true)).Entries);
    }

    [SkippableFact]
    public async Task ClosingTwiceIsRefused()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await CloseAsync(provider);

        Assert.Equal(
            RiskRefusal.AlreadyClosed,
            (await Service(provider).CloseAsync(
                AdasRisk,
                new RiskClosureRequest { Outcome = RiskOutcome.Resolved, Evidence = "Again" },
                Viewer.Everything)).Refusal);
    }

    // ── Closing while the plan is still running ─────────────────────────────
    //
    // The client's own dialog says "The result is verified before the risk can be closed",
    // and only the dialog checked it. A closure while steps are outstanding also cancelled
    // the plan on its way out, so the work was both unfinished and called off, and the
    // register reported the risk resolved.

    [SkippableFact]
    public async Task ClosingIsRefusedWhileThePlanStillHasStepsOutstanding()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await PlanAsync(provider);

        Assert.Equal(
            RiskRefusal.PlanUnfinished,
            (await Service(provider).CloseAsync(
                AdasRisk,
                new RiskClosureRequest
                {
                    Outcome = RiskOutcome.Resolved,
                    Evidence = "Sorted it.",
                },
                Viewer.Everything)).Refusal);

        // Still in action, and the plan was not cancelled on the way to refusing.
        RiskEntryDto entry = await GetAsync(provider);

        Assert.Equal(RiskStatus.InAction, entry.Status);
        Assert.Equal(RunState.Active, entry.Plan!.State);
        Assert.Null(entry.Closure);
    }

    [SkippableFact]
    public async Task AndGoesThroughOnceEveryStepIsSettled()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        RiskEntryDto planned = await PlanAsync(provider);

        await SettleAsync(provider, planned, RunTaskState.Completed);

        await CloseAsync(provider);

        Assert.Equal(RiskStatus.Closed, (await GetAsync(provider)).Status);
    }

    // Skipped is settled too. Somebody decided that step was not worth doing, which is a
    // judgement on the record — not an open step.
    [SkippableFact]
    public async Task ASkippedStepIsSettledForThisPurpose()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        RiskEntryDto planned = await PlanAsync(provider);

        await SettleAsync(provider, planned, RunTaskState.Skipped);

        await CloseAsync(provider);

        Assert.Equal(RiskStatus.Closed, (await GetAsync(provider)).Status);
    }

    // The escape hatch, and the one that matters most in practice: the problem went away
    // before anybody got round to the paperwork. Holding the closure open until somebody
    // ticks off steps for a risk the rules no longer detect is asking for a tidy-up of
    // records nobody is reading.
    [SkippableFact]
    public async Task ARiskTheRulesNoLongerDetectCanBeClosedWithStepsOutstanding()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await PlanAsync(provider);

        await using (MoteeDbContext context = fixture.CreateContext(_tenantId))
        {
            EmployeeBackgroundCheck check = await context.EmployeeBackgroundChecks
                .SingleAsync(candidate => candidate.EmployeeId == _adaId);

            check.Status = BackgroundCheckStatus.Cleared;
            check.ExpiresOn = Pinned.AddYears(2);

            await context.SaveChangesAsync();
        }

        await CloseAsync(provider);

        RiskEntryDto entry = await GetAsync(provider);

        Assert.Equal(RiskStatus.Closed, entry.Status);
        Assert.False(entry.Detected);
    }

    // Dismissing is not closing. "This is not a risk here" is a judgement about the
    // finding itself, and making somebody finish a plan before they may say the plan was
    // unnecessary is the wrong way round.
    [SkippableFact]
    public async Task DismissingIsStillAllowedWithStepsOutstanding()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await PlanAsync(provider);

        RiskEntryResult result = await Service(provider).DismissAsync(
            AdasRisk,
            new RiskDismissRequest { Reason = "She is a British citizen; the visa is historic." },
            Viewer.Everything);

        Assert.True(result.Succeeded, result.Refusal.ToString());
        Assert.Equal(RiskStatus.Dismissed, result.Entry!.Status);
    }

    [SkippableFact]
    public async Task ADecisionSurvivesTheRuleGoingQuiet()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await CloseAsync(provider);

        // Ada's check is redone, so the rule stops firing.
        await using (MoteeDbContext context = fixture.CreateContext(_tenantId))
        {
            EmployeeBackgroundCheck check = await context.EmployeeBackgroundChecks
                .SingleAsync(candidate => candidate.EmployeeId == _adaId);

            check.Status = BackgroundCheckStatus.Cleared;
            check.ExpiresOn = Pinned.AddYears(2);

            await context.SaveChangesAsync();
        }

        RiskEntryDto entry = Assert.Single((await RegisterAsync(provider)).Entries);

        // Still listed, because the outcome is the thing the register exists to record —
        // but marked as no longer detected.
        Assert.False(entry.Detected);
        Assert.Equal(RiskStatus.Closed, entry.Status);
        Assert.Equal("Right-to-work evidence has lapsed", entry.Risk.Title);
    }

    [SkippableFact]
    public async Task AClosedRiskWhoseEvidenceChangesComesBack()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await CloseAsync(provider);

        Assert.Equal(RiskStatus.Closed, (await GetAsync(provider)).Status);

        // A second lapsed check: same risk, different evidence.
        await using (MoteeDbContext context = fixture.CreateContext(_tenantId))
        {
            context.EmployeeBackgroundChecks.Add(
                Check(_adaId, BackgroundCheckStatus.Flagged, null));

            await context.SaveChangesAsync();
        }

        RiskEntryDto entry = await GetAsync(provider);

        Assert.Equal(RiskStatus.Reopened, entry.Status);
        Assert.True(entry.Detected);
    }

    [SkippableFact]
    public async Task PlanningARiskThatCameBackStartsAFreshNumberedPlan()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        RiskEntryDto planned = await PlanAsync(provider);

        // Finished before it is closed, which is now the only way round.
        await SettleAsync(provider, planned, RunTaskState.Completed);

        await CloseAsync(provider);

        await using (MoteeDbContext context = fixture.CreateContext(_tenantId))
        {
            context.EmployeeBackgroundChecks.Add(
                Check(_adaId, BackgroundCheckStatus.Flagged, null));

            await context.SaveChangesAsync();
        }

        RiskEntryResult result = await Service(provider).PlanAsync(
            AdasRisk,
            new RiskPlanRequest { Tasks = [new RiskTaskInput { Title = "Start again" }] },
            Viewer.Everything);

        Assert.True(result.Succeeded, result.Refusal.ToString());

        RiskEntryDto entry = result.Entry!;

        Assert.Equal(RiskStatus.InAction, entry.Status);
        Assert.Equal(2, entry.Plan!.Attempt);
        Assert.Equal("Start again", entry.Plan.Tasks[0].Title);

        // The plan that did not work is kept, not overwritten.
        RiskPlanDto first = Assert.Single(entry.PastPlans);

        Assert.Equal(1, first.Attempt);
        Assert.Equal(1, entry.RecurrenceCount);
        Assert.Null(entry.Closure);
        Assert.Contains(entry.History, line => line.Action == RiskEventAction.Reopened);
    }

    [SkippableFact]
    public async Task DismissingNeedsAReasonAndTakesItOffTheOpenList()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            RiskRefusal.ReasonRequired,
            (await Service(provider).DismissAsync(
                AdasRisk, new RiskDismissRequest(), Viewer.Everything)).Refusal);

        RiskEntryResult result = await Service(provider).DismissAsync(
            AdasRisk,
            new RiskDismissRequest { Reason = "She is a British citizen; the visa is historic." },
            Viewer.Everything);

        Assert.True(result.Succeeded, result.Refusal.ToString());

        Assert.Equal(RiskStatus.Dismissed, result.Entry!.Status);
        Assert.Equal("Owner Whitfield", result.Entry.Dismissed!.By);
        Assert.Empty((await RegisterAsync(provider, openOnly: true)).Entries);
    }

    [SkippableFact]
    public async Task ReopeningSomethingThatWasNeverClosedIsRefused()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await Service(provider).AcknowledgeAsync(
            AdasRisk, new RiskNoteRequest(), Viewer.Everything);

        Assert.Equal(
            RiskRefusal.NotClosed,
            (await Service(provider).ReopenAsync(
                AdasRisk, new RiskNoteRequest(), Viewer.Everything)).Refusal);
    }

    [SkippableFact]
    public async Task ReopeningByHandClearsTheClosureAndCountsTheRecurrence()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await CloseAsync(provider);

        RiskEntryResult result = await Service(provider).ReopenAsync(
            AdasRisk,
            new RiskNoteRequest { Note = "The replacement check was rejected." },
            Viewer.Everything);

        Assert.True(result.Succeeded, result.Refusal.ToString());

        Assert.Null(result.Entry!.Closure);
        Assert.Equal(1, result.Entry.RecurrenceCount);
        Assert.Equal(RiskStatus.Reopened, result.Entry.Status);
        Assert.Equal(1, (await RegisterAsync(provider)).Summary.Recurring);
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private static IWorkforceRiskService Service(ServiceProvider provider) =>
        provider.CreateScope().ServiceProvider.GetRequiredService<IWorkforceRiskService>();

    private static async Task<RiskRegisterDto> RegisterAsync(
        ServiceProvider provider,
        Viewer? viewer = null,
        bool openOnly = false)
    {
        RiskRegisterResult result = await Service(provider).RegisterAsync(
            new RiskRegisterQuery { OpenOnly = openOnly },
            viewer ?? Viewer.Everything);

        Assert.True(result.Succeeded, result.Refusal.ToString());

        return result.Register!;
    }

    private async Task<RiskEntryDto> GetAsync(ServiceProvider provider)
    {
        RiskEntryResult result = await Service(provider).GetAsync(AdasRisk, Viewer.Everything);

        Assert.True(result.Succeeded, result.Refusal.ToString());

        return result.Entry!;
    }

    private async Task<RiskEntryDto> PlanAsync(ServiceProvider provider, DateOnly? due = null)
    {
        RiskEntryResult result = await Service(provider).PlanAsync(
            AdasRisk,
            new RiskPlanRequest
            {
                Tasks =
                [
                    new RiskTaskInput
                    {
                        Title = "Ask Ada for her share code",

                        // Bisi, not Ada. The step chases Ada's own lapsed check, and the
                        // person a risk is about may not be the one who reports whether
                        // it was dealt with.
                        AssigneeEmployeeId = _bisiId,
                        DueOn = due,
                    },
                ],
            },
            Viewer.Everything);

        Assert.True(result.Succeeded, result.Refusal.ToString());

        return result.Entry!;
    }

    private async Task SettleAsync(
        ServiceProvider provider,
        RiskEntryDto planned,
        RunTaskState state)
    {
        RiskTaskDto step = planned.Plan!.Tasks[0];

        RiskEntryResult result = await Service(provider).UpdateTaskAsync(
            AdasRisk,
            step.Id,
            new RiskTaskRequest { State = state, RowVersion = step.RowVersion },
            Viewer.Everything);

        Assert.True(result.Succeeded, result.Refusal.ToString());
    }

    private async Task CloseAsync(ServiceProvider provider)
    {
        RiskEntryResult result = await Service(provider).CloseAsync(
            AdasRisk,
            new RiskClosureRequest
            {
                Outcome = RiskOutcome.Resolved,
                Evidence = "Fresh check recorded.",
            },
            Viewer.Everything);

        Assert.True(result.Succeeded, result.Refusal.ToString());
    }

    private Branch Branch(Guid id, string name, string code) => new()
    {
        Id = id,
        TenantId = _tenantId,
        Name = name,
        Code = code,
        CreatedAt = _clock.GetUtcNow(),
        UpdatedAt = _clock.GetUtcNow(),
    };

    private Employee Person(Guid id, string first, string last, Guid branchId) => new()
    {
        Id = id,
        TenantId = _tenantId,
        FirstName = first,
        LastName = last,
        Email = $"{first.ToLowerInvariant()}@acme.co.uk",
        JobTitle = "Analyst",
        BranchId = branchId,
        EmploymentType = EmploymentType.FullTime,
        Status = EmployeeStatus.Active,
        StartDate = new DateOnly(2024, 1, 8),
        OnboardingMethod = OnboardingMethod.Manual,
        CreatedAt = _clock.GetUtcNow(),
        UpdatedAt = _clock.GetUtcNow(),
    };

    private EmployeeBackgroundCheck Check(
        Guid employeeId,
        BackgroundCheckStatus status,
        DateOnly? expiresOn) => new()
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            EmployeeId = employeeId,
            Kind = BackgroundCheckKind.RightToWork,
            Status = status,
            ExpiresOn = expiresOn,
            CreatedAt = _clock.GetUtcNow(),
            UpdatedAt = _clock.GetUtcNow(),
        };
}
