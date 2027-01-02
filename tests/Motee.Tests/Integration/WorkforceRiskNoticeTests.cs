using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Branches;
using Motee.Application.Common;
using Motee.Application.Work;
using Motee.Application.Workforce;
using Motee.Domain.Authorization;
using Motee.Domain.Branches;
using Motee.Domain.Common;
using Motee.Domain.Employees;
using Motee.Domain.Identity;
using Motee.Domain.Notifications;
using Motee.Domain.Organisation;
using Motee.Domain.Tenants;
using Motee.Domain.Work;
using Motee.Domain.Workflows;
using Motee.Domain.Workforce;
using Motee.Infrastructure.Identity;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// Telling people about the work on a risk action plan, and what a closure records.
//
// Both halves were reported by the frontend developer against the first build of the
// register:
//
//   * a plan notified nobody. HR filled in an owner, collaborators and a verifier, and
//     not one of them was told anything — the work existed only on a screen behind
//     organization.workforce-lens, which a collaborator has no reason to hold.
//   * "improvements achieved" could miss its results. A problem fixed before the risk was
//     closed left the closure recording the figure the risk opened with, so before
//     equalled after and nothing showed.
//
// The risk used throughout is "compliance documents outstanding", because unlike the
// right-to-work rules it carries a figure — which is the thing the second half is about.
//
// Pinned to 14 September 2026. A UK company.
[Collection(PostgresCollection.Name)]
public class WorkforceRiskNoticeTests(PostgresFixture fixture)
{
    private static readonly DateOnly Pinned = new(2026, 9, 14);

    private readonly MovableClock _clock = new(
        new DateTimeOffset(Pinned.ToDateTime(new TimeOnly(9, 0)), TimeSpan.Zero));

    private Guid _tenantId;
    private Guid _ownerUserId;
    private Guid _manchesterId;

    private Guid _adaId;
    private Guid _adaUserId;
    private Guid _benId;
    private Guid _benUserId;

    private Guid _dbsCheckId;

    private string TheRisk => $"{RiskRules.ComplianceDocs}:{_manchesterId}";

    // ── what a closure records ──────────────────────────────────────────────

    [SkippableFact]
    public async Task ARiskFixedBeforeAnybodyClosedItRecordsTheFigureItEndedOn()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await PlanAsync(provider);

        // The gap is closed: the check comes back clear, so the rule stops firing.
        await ClearTheCheckAsync();

        Assert.DoesNotContain(
            (await RegisterAsync(provider)).Entries,
            entry => entry.Detected);

        await CloseAsync(provider);

        RiskEntryDto closed = Assert.Single((await RegisterAsync(provider)).Entries);

        Assert.Equal(1m, closed.Closure!.MetricAtOpen);

        // The figure as it stands, not the one copied off the snapshot. This was the
        // defect: without reading it again the closure recorded 1, and a problem that had
        // been fixed reported no improvement.
        Assert.Equal(0m, closed.Closure.MetricAtClose);
    }

    [SkippableFact]
    public async Task TheRegisterCountsThatAsAnImprovementAchieved()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await PlanAsync(provider);
        await ClearTheCheckAsync();
        await CloseAsync(provider);

        RiskImprovementDto improvement = Assert.Single(
            (await RegisterAsync(provider)).Summary.Improvements);

        Assert.Equal(TheRisk, improvement.RiskId);
        Assert.Equal("Outstanding items", improvement.MetricLabel);
        Assert.Equal(1m, improvement.Before);
        Assert.Equal(0m, improvement.After);
    }

    [SkippableFact]
    public async Task ARiskClosedWhileStillFiringComparesAgainstWhatItOpenedOn()
    {
        await using ServiceProvider provider = await ArrangeAsync(secondCheck: true);

        // Two items outstanding when the risk is taken on.
        Assert.Equal(2m, Detected(await RegisterAsync(provider)).Risk.Metric!.Value);

        RiskEntryDto planned = await PlanAsync(provider);

        // One of them is dealt with. The rule still fires on the other.
        await ClearTheCheckAsync();

        Assert.Equal(1m, Detected(await RegisterAsync(provider)).Risk.Metric!.Value);

        // And the plan is finished, because the risk is still detected and a closure over
        // an outstanding step is refused.
        await SetStateAsync(provider, planned, RunTaskState.Completed);

        await CloseAsync(provider, RiskOutcome.PartlyResolved);

        RiskImprovementDto improvement = Assert.Single(
            (await RegisterAsync(provider)).Summary.Improvements);

        // Two to one. Taking "before" from today's detection would compare one against
        // one and report nothing gained from the work that halved it.
        Assert.Equal(2m, improvement.Before);
        Assert.Equal(1m, improvement.After);
    }

    [SkippableFact]
    public async Task TheSameProblemComingBackUnchangedReadsAsARecurrence()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await PlanAsync(provider);
        await ClearTheCheckAsync();
        await CloseAsync(provider);

        Assert.Equal(RiskStatus.Closed, Entry(await RegisterAsync(provider)).Status);

        // It lapses again, in exactly the way it had before.
        await ExpireTheCheckAsync();

        // Stamping the opening fingerprint onto a cleared closure would make this read as
        // still closed: the evidence matches what was stored, so nothing looks changed.
        Assert.Equal(RiskStatus.Reopened, Entry(await RegisterAsync(provider)).Status);
    }

    // ── telling the people on the plan ──────────────────────────────────────

    [SkippableFact]
    public async Task PlanningTellsEverybodyGivenAStep()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await PlanAsync(provider);

        Notification notice = Assert.Single(await NoticesAsync(_adaUserId));

        Assert.Equal(NotificationKind.RiskActionAssigned, notice.Kind);
        Assert.Contains("Compliance documents outstanding", notice.Title, StringComparison.Ordinal);
        Assert.Contains("Collect the missing documents", notice.Body, StringComparison.Ordinal);
        Assert.Equal(WorkforceRiskNoticeSubject, notice.SubjectType);
    }

    [SkippableFact]
    public async Task TheNoticeIsAgainstTheStepAndNotTheRisk()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        RiskEntryDto entry = await PlanAsync(provider);

        Notification notice = Assert.Single(await NoticesAsync(_adaUserId));

        // One risk's plan has several steps held by several people. Keyed on the risk,
        // one person finishing would take back everybody else's bell.
        Assert.Equal(entry.Plan!.Tasks[0].Id, notice.SubjectId);
    }

    [SkippableFact]
    public async Task SomebodyOutsideHrIsSentToTheirOwnTaskList()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await PlanAsync(provider);

        // Ada holds no access level. The risk screen sits behind a module she has no
        // reason to hold, so a link to it is a page her shell refuses.
        Assert.Equal(ClientRoutes.MyTasks, Assert.Single(await NoticesAsync(_adaUserId)).Href);

        // Ben holds a level and works in the console, so he goes straight to the risk.
        RiskEntryDto entry = Entry(await RegisterAsync(provider));

        RiskEntryResult moved = await Service(provider).UpdateTaskAsync(
            TheRisk,
            entry.Plan!.Tasks[0].Id,
            new RiskTaskRequest { AssigneeEmployeeId = _benId },
            Viewer.Everything);

        Assert.True(moved.Succeeded, moved.Refusal.ToString());

        Assert.Equal(
            ClientRoutes.WorkforceRisk(TheRisk),
            Assert.Single(await NoticesAsync(_benUserId)).Href);
    }

    // ── and putting it where they look ──────────────────────────────────────

    [SkippableFact]
    public async Task PlanningPutsTheStepOnTheHoldersOwnTaskList()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        RiskEntryDto entry = await PlanAsync(provider);

        TaskItem mirror = Assert.Single(await MirrorsAsync());

        Assert.Equal(entry.Plan!.Tasks[0].Id, mirror.SourceId);
        Assert.Equal(TaskSourceKind.WorkforceRisk, mirror.SourceKind);
        Assert.Equal(_adaId, mirror.AssigneeEmployeeId);
        Assert.Equal(ClientRoutes.WorkforceRisk(TheRisk), mirror.Link);

        // Nobody's doing. A row attributed to whichever HR user built the plan would show
        // up on their "assigned by me" list as work they handed out personally.
        Assert.Null(mirror.CreatedByEmployeeId);
    }

    [SkippableFact]
    public async Task ThatRowReadsAsSomethingWorkedSomewhereElse()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await PlanAsync(provider);

        TaskItemDto mine = Assert.Single(
            (await AsAdaAsync(provider, tasks => tasks.MineAsync(new TaskQuery()))).Items);

        Assert.True(mine.ReadOnly);
        Assert.Equal(TaskSourceKind.WorkforceRisk, mine.SourceKind);
        Assert.Equal(ClientRoutes.WorkforceRisk(TheRisk), mine.Link);
    }

    [SkippableFact]
    public async Task AMirroredRowCannotBeRetitledOrDeletedOnTheTaskScreen()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await PlanAsync(provider);

        Guid id = Assert.Single(await MirrorsAsync()).Id;

        // The title, the due date and whether the step exists at all belong to whoever
        // owns the risk. Editing the copy would leave it disagreeing with the step, and
        // deleting it would take the work off the list without taking it off the plan.
        Assert.Equal(
            TaskRefusal.NotYoursToChange,
            (await AsAdaAsync(provider, tasks => tasks.UpdateAsync(
                id, new TaskItemRequest { Title = "Something else" }))).Refusal);

        Assert.Equal(
            TaskRefusal.NotYoursToChange,
            (await AsAdaAsync(provider, tasks => tasks.DeleteAsync(id))).Refusal);
    }

    // ── the holder marking it done ──────────────────────────────────────────

    [SkippableFact]
    public async Task TheHolderCanTickTheirOwnStepOffWithoutReachingTheRegister()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        RiskEntryDto entry = await PlanAsync(provider);
        Guid stepId = entry.Plan!.Tasks[0].Id;
        Guid rowId = Assert.Single(await MirrorsAsync()).Id;

        // Ada holds no access level and cannot open the risk screen at all. The tick has
        // to work from the one list she can see.
        TaskResult ticked = await AsAdaAsync(provider, tasks => tasks.CompleteAsync(rowId));

        Assert.True(ticked.Succeeded, ticked.Outcome.ToString());

        // Written through to the step, not onto the copy.
        Assert.Equal(RunTaskState.Completed, await StateAsync(stepId));

        // And the step's own service has brought the row back into line behind it.
        Assert.Equal(Pinned, Assert.Single(await MirrorsAsync()).CompletedOn);
        Assert.Empty(await NoticesAsync(_adaUserId));
    }

    [SkippableFact]
    public async Task ThatMovesTheWholePlanOnAsIfHrHadDoneIt()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await PlanAsync(provider);

        Guid rowId = Assert.Single(await MirrorsAsync()).Id;

        await AsAdaAsync(provider, tasks => tasks.CompleteAsync(rowId));

        // Every step settled, so the plan is finished and the risk is waiting on somebody
        // to record an outcome — the same place it would reach if HR had ticked it.
        RiskEntryDto entry = Entry(await RegisterAsync(provider));

        Assert.Equal(RiskStatus.AwaitingClosure, entry.Status);
        Assert.Equal(RunState.Completed, entry.Plan!.State);
    }

    [SkippableFact]
    public async Task TheHolderCanSayItIsNotFinishedAfterAll()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        RiskEntryDto entry = await PlanAsync(provider);
        Guid stepId = entry.Plan!.Tasks[0].Id;
        Guid rowId = Assert.Single(await MirrorsAsync()).Id;

        await AsAdaAsync(provider, tasks => tasks.CompleteAsync(rowId));

        TaskResult reopened = await AsAdaAsync(provider, tasks => tasks.ReopenAsync(rowId));

        Assert.True(reopened.Succeeded, reopened.Outcome.ToString());

        // In progress rather than not started: they did begin it, and a tick somebody
        // cannot untick is a tick they are careful never to use.
        Assert.Equal(RunTaskState.InProgress, await StateAsync(stepId));
        Assert.Null(Assert.Single(await MirrorsAsync()).CompletedOn);
    }

    [SkippableFact]
    public async Task SomebodyElsesStepIsNotTheirsToTick()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        RiskEntryDto entry = await PlanAsync(provider);

        Assert.Equal(
            RiskRefusal.TaskNotYours,
            (await Service(provider).CompleteOwnStepAsync(
                entry.Plan!.Tasks[0].Id, done: true)).Refusal);
    }

    [SkippableFact]
    public async Task AStepOnAClosedRiskIsNoLongerWork()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        RiskEntryDto entry = await PlanAsync(provider);
        Guid stepId = entry.Plan!.Tasks[0].Id;

        // The gap closes itself, which is the one way a risk can now be closed with a step
        // still outstanding — otherwise the plan has to be finished first.
        await ClearTheCheckAsync();

        await CloseAsync(provider);

        // Accepting it would record a completion against a plan that had already stopped.
        Assert.Equal(
            RiskRefusal.TaskNotRunning,
            (await AsAdaStepAsync(provider, stepId)).Refusal);
    }

    [SkippableFact]
    public async Task SkippedIsNotAStateTheHolderCanUndo()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        RiskEntryDto entry = await PlanAsync(provider);
        Guid stepId = entry.Plan!.Tasks[0].Id;

        await SetStateAsync(provider, entry, RunTaskState.Skipped);

        // Skipping says the work was not worth doing, which is the risk owner's judgement.
        // Undoing it would put work back on the holder's list that HR had taken off it.
        Assert.Equal(
            RiskRefusal.TaskNotRunning,
            (await AsAdaStepAsync(provider, stepId)).Refusal);
    }

    [SkippableFact]
    public async Task FinishingAStepTakesBackTheNoticeAndLeavesTheRowDone()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        RiskEntryDto entry = await PlanAsync(provider);

        await SetStateAsync(provider, entry, RunTaskState.Completed);

        Assert.Empty(await NoticesAsync(_adaUserId));

        // Kept, and marked done. Somebody who cleared four things this week should see
        // four, and a row that vanishes on completion is a week that looks idle.
        TaskItem mirror = Assert.Single(await MirrorsAsync());

        Assert.Equal(Pinned, mirror.CompletedOn);
    }

    [SkippableFact]
    public async Task SkippingAStepLeavesNothingBehind()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        RiskEntryDto entry = await PlanAsync(provider);

        await SetStateAsync(provider, entry, RunTaskState.Skipped);

        Assert.Empty(await NoticesAsync(_adaUserId));

        // Nothing was finished, so there is nothing to show as finished.
        Assert.Empty(await MirrorsAsync());
    }

    [SkippableFact]
    public async Task HandingAStepToSomebodyElseMovesTheRowAndTheBell()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        RiskEntryDto entry = await PlanAsync(provider);

        RiskEntryResult moved = await Service(provider).UpdateTaskAsync(
            TheRisk,
            entry.Plan!.Tasks[0].Id,
            new RiskTaskRequest { AssigneeEmployeeId = _benId },
            Viewer.Everything);

        Assert.True(moved.Succeeded, moved.Refusal.ToString());

        // The previous holder keeps no bell for work that is no longer theirs.
        Assert.Empty(await NoticesAsync(_adaUserId));
        Assert.Single(await NoticesAsync(_benUserId));

        Assert.Equal(_benId, Assert.Single(await MirrorsAsync()).AssigneeEmployeeId);
    }

    [SkippableFact]
    public async Task ClosingTheRiskClearsWhatWasStillOutstanding()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await PlanAsync(provider);

        Assert.Single(await MirrorsAsync());

        // As above: a risk that cleared itself is the only one that can be closed over an
        // outstanding step, and therefore the only one with anything left to strand.
        await ClearTheCheckAsync();

        await CloseAsync(provider);

        // The plan is cancelled with it, so "this is yours to do" has stopped being true.
        Assert.Empty(await NoticesAsync(_adaUserId));
        Assert.Empty(await MirrorsAsync());
    }

    // ── chasing it ──────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task AReminderTellsTheOwnerAndIsRecorded()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        RiskEntryDto entry = await PlanAsync(provider);

        await MarkReadAsync(_adaUserId);

        RiskEntryResult reminded = await Service(provider).RemindAsync(
            TheRisk,
            entry.Plan!.Tasks[0].Id,
            new RiskReminderRequest(),
            Viewer.Everything);

        Assert.True(reminded.Succeeded, reminded.Refusal.ToString());

        // Raised anew rather than left as read. A nudge the recipient read last week is
        // not a way of asking them again.
        Notification notice = Assert.Single(await NoticesAsync(_adaUserId));

        Assert.Null(notice.ReadAt);
        Assert.StartsWith("Reminder:", notice.Title, StringComparison.Ordinal);

        RiskEventDto logged = Assert.Single(
            reminded.Entry!.History,
            entry => entry.Action == RiskEventAction.ReminderSent);

        Assert.Equal("To Ada Okafor", logged.Note);
    }

    [SkippableFact]
    public async Task AnEscalationGoesToTheVerifierRatherThanTheOwner()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        RiskEntryDto entry = await PlanAsync(provider, verifier: _benId);

        await MarkReadAsync(_adaUserId);

        RiskEntryResult escalated = await Service(provider).RemindAsync(
            TheRisk,
            entry.Plan!.Tasks[0].Id,
            new RiskReminderRequest { Escalate = true },
            Viewer.Everything);

        Assert.True(escalated.Succeeded, escalated.Refusal.ToString());

        Notification notice = Assert.Single(await NoticesAsync(_benUserId));

        Assert.StartsWith("Escalated:", notice.Title, StringComparison.Ordinal);
        Assert.Contains("Ada Okafor's action", notice.Body, StringComparison.Ordinal);

        // The owner is not asked again. They were already told, and an escalation is
        // somebody else's to pick up — so their own notice is left as they read it.
        Assert.NotNull(Assert.Single(await NoticesAsync(_adaUserId)).ReadAt);

        Assert.Single(escalated.Entry!.History, entry =>
            entry.Action == RiskEventAction.Escalated);
    }

    [SkippableFact]
    public async Task EscalatingAStepNobodyWasNamedToVerifyIsRefused()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        RiskEntryDto entry = await PlanAsync(provider);

        // There is no second person to escalate to, and sending it to the owner again
        // under the word "escalated" would be a record of something that did not happen.
        Assert.Equal(
            RiskRefusal.NoReviewer,
            (await Service(provider).RemindAsync(
                TheRisk,
                entry.Plan!.Tasks[0].Id,
                new RiskReminderRequest { Escalate = true },
                Viewer.Everything)).Refusal);
    }

    [SkippableFact]
    public async Task ChasingFinishedWorkIsRefused()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        RiskEntryDto entry = await PlanAsync(provider);
        Guid taskId = entry.Plan!.Tasks[0].Id;

        await SetStateAsync(provider, entry, RunTaskState.Completed);

        Assert.Equal(
            RiskRefusal.TaskNotRunning,
            (await Service(provider).RemindAsync(
                TheRisk, taskId, new RiskReminderRequest(), Viewer.Everything)).Refusal);
    }

    [SkippableFact]
    public async Task AVerifierNobodyCanAssignWorkToIsRefused()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        RiskEntryResult result = await Service(provider).PlanAsync(
            TheRisk,
            new RiskPlanRequest
            {
                Tasks =
                [
                    new RiskTaskInput
                    {
                        Title = "Collect the missing documents",
                        AssigneeEmployeeId = _adaId,
                        ReviewerEmployeeId = Guid.NewGuid(),
                    },
                ],
            },
            Viewer.Everything);

        // Its own refusal, not AssigneeNotFound: telling HR the assignee is wrong when the
        // verifier is sends them looking at the wrong half of the form.
        Assert.Equal(RiskRefusal.ReviewerNotFound, result.Refusal);
    }

    // ── and keeping it out of the figures it would otherwise distort ─────────

    [SkippableFact]
    public async Task AMirroredStepIsNotCountedAsTheBranchsOwnOverdueWork()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await PlanAsync(provider, due: Pinned.AddDays(-3));

        // Overdue, and on somebody's list at the branch.
        Assert.Equal(Pinned.AddDays(-3), Assert.Single(await MirrorsAsync()).DueOn);

        OutstandingActionsResult outstanding = await provider
            .CreateScope().ServiceProvider.GetRequiredService<IBranchFiguresService>()
            .OutstandingAsync(_manchesterId, Viewer.Everything);

        Assert.True(outstanding.Succeeded, outstanding.Refusal.ToString());

        // The register already reports it, under the risk it belongs to and with the
        // history this list cannot show. Counting the copy would report the same work
        // twice in two places, only one of which can be acted on — and for the overdue
        // and task-completion indicators it would be a loop, because those are two of the
        // figures the risk rules read.
        Assert.DoesNotContain(
            outstanding.Actions!,
            action => action.Kind == OutstandingActionKind.OverdueTask);
    }

    // ── the fixture ─────────────────────────────────────────────────────────

    private const string WorkforceRiskNoticeSubject = "workforce-risk-task";

    private async Task<ServiceProvider> ArrangeAsync(bool secondCheck = false)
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
        _adaId = Guid.NewGuid();
        _adaUserId = Guid.NewGuid();
        _benId = Guid.NewGuid();
        _benUserId = Guid.NewGuid();
        _dbsCheckId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            // No headcount target, so staffing has no denominator and the branch rules
            // stay quiet. These tests are about one risk.
            seed.Branches.Add(new Branch
            {
                Id = _manchesterId,
                TenantId = _tenantId,
                Name = "Manchester",
                Code = "MAN",
                CreatedAt = _clock.GetUtcNow(),
                UpdatedAt = _clock.GetUtcNow(),
            });

            // Both posted to the branch: the compliance rule groups outstanding items by
            // site, so somebody in no branch is in nobody's figures.
            seed.Employees.Add(Person(_adaId, "Ada", "Okafor", _manchesterId));
            seed.Employees.Add(Person(_benId, "Ben", "Hart", _manchesterId));

            // Ada signs in and holds no access level: the self-service portal. The owner
            // is Ben's account here, which does hold the console — the owner's own
            // membership cannot name an employee, so a second account stands in for the
            // verifier and is given the owner's console footing deliberately.
            Account(seed, _adaUserId, "Ada", "Okafor", _adaId);
            Account(seed, _benUserId, "Ben", "Hart", _benId);

            // Saved before the checks: the model does not carry the relationship between
            // a check and its employee, so EF cannot order the two inserts itself and the
            // database's own foreign key refuses the check.
            await seed.SaveChangesAsync();

            // A lapsed DBS check. Unlike right to work, this one is counted by
            // "compliance documents outstanding", which carries a figure.
            seed.EmployeeBackgroundChecks.Add(Check(
                _dbsCheckId, BackgroundCheckKind.DbsStandard, BackgroundCheckStatus.Expired));

            if (secondCheck)
            {
                seed.EmployeeBackgroundChecks.Add(Check(
                    Guid.NewGuid(),
                    BackgroundCheckKind.Reference,
                    BackgroundCheckStatus.Expired));
            }

            await seed.SaveChangesAsync();
        }

        // The verifier's account reads the console, which is what sends it to the risk
        // screen rather than to a task list.
        await GiveConsoleAsync(_benUserId);

        return provider;
    }

    private static Employee Person(Guid id, string first, string last, Guid branchId) => new()
    {
        Id = id,
        FirstName = first,
        LastName = last,
        Email = $"{first.ToLowerInvariant()}@acme.co.uk",
        JobTitle = "Analyst",
        BranchId = branchId,
        EmploymentType = EmploymentType.FullTime,
        Status = EmployeeStatus.Active,
        StartDate = new DateOnly(2024, 1, 8),
        OnboardingMethod = OnboardingMethod.Manual,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    private void Account(
        MoteeDbContext seed,
        Guid userId,
        string first,
        string last,
        Guid employeeId)
    {
        seed.Users.Add(new ApplicationUser
        {
            Id = userId,
            FirstName = first,
            LastName = last,
            Email = $"{first.ToLowerInvariant()}@acme.co.uk",
            NormalizedEmail = $"{first.ToUpperInvariant()}@ACME.CO.UK",
            EmailConfirmed = true,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        seed.TenantMemberships.Add(new TenantMembership
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            TenantId = _tenantId,
            EmployeeId = employeeId,
            Status = MembershipStatus.Active,
            CreatedAt = DateTimeOffset.UtcNow,
        });
    }

    // Holding an access level that is not the seeded line-manager one is what marks
    // somebody as working in the HR console rather than the employee portal. One of the
    // levels registration already seeded, rather than a new one: their names are unique
    // per tenant and "HR Admin" is taken.
    private async Task GiveConsoleAsync(Guid userId)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        string lineManager = Roles.ToSlug(Role.LineManager);

        Guid levelId = await seed.AccessLevels
            .Where(level => level.Status == AccessLevelStatus.Active
                && (level.TemplateSlug == null || level.TemplateSlug != lineManager))
            .Select(level => level.Id)
            .FirstAsync();

        seed.UserAccessLevels.Add(new UserAccessLevel
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            UserId = userId,
            AccessLevelId = levelId,
            AssignedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();
    }

    private EmployeeBackgroundCheck Check(
        Guid id,
        BackgroundCheckKind kind,
        BackgroundCheckStatus status) => new()
        {
            Id = id,
            TenantId = _tenantId,
            EmployeeId = _adaId,
            Kind = kind,
            Status = status,
            ExpiresOn = Pinned.AddDays(-20),
            CreatedAt = _clock.GetUtcNow(),
            UpdatedAt = _clock.GetUtcNow(),
        };

    private async Task ClearTheCheckAsync() =>
        await SetCheckAsync(BackgroundCheckStatus.Cleared, Pinned.AddYears(2));

    private async Task ExpireTheCheckAsync() =>
        await SetCheckAsync(BackgroundCheckStatus.Expired, Pinned.AddDays(-20));

    private async Task SetCheckAsync(BackgroundCheckStatus status, DateOnly expires)
    {
        await using MoteeDbContext write = fixture.CreateContext(_tenantId);

        await write.EmployeeBackgroundChecks
            .Where(check => check.Id == _dbsCheckId)
            .ExecuteUpdateAsync(set => set
                .SetProperty(check => check.Status, status)
                .SetProperty(check => check.ExpiresOn, expires));
    }

    private static IWorkforceRiskService Service(ServiceProvider provider) =>
        provider.CreateScope().ServiceProvider.GetRequiredService<IWorkforceRiskService>();

    private static async Task<RiskRegisterDto> RegisterAsync(ServiceProvider provider)
    {
        RiskRegisterResult result = await Service(provider).RegisterAsync(
            new RiskRegisterQuery(), Viewer.Everything);

        Assert.True(result.Succeeded, result.Refusal.ToString());

        return result.Register!;
    }

    private static RiskEntryDto Entry(RiskRegisterDto register) =>
        Assert.Single(register.Entries, entry =>
            string.Equals(entry.Risk.RuleId, RiskRules.ComplianceDocs, StringComparison.Ordinal));

    private static RiskEntryDto Detected(RiskRegisterDto register) =>
        Assert.Single(register.Entries, entry => entry.Detected);

    private async Task<RiskEntryDto> PlanAsync(
        ServiceProvider provider,
        DateOnly? due = null,
        Guid? verifier = null)
    {
        RiskEntryResult result = await Service(provider).PlanAsync(
            TheRisk,
            new RiskPlanRequest
            {
                Tasks =
                [
                    new RiskTaskInput
                    {
                        Title = "Collect the missing documents",
                        AssigneeEmployeeId = _adaId,
                        ReviewerEmployeeId = verifier,
                        DueOn = due ?? Pinned.AddDays(14),
                    },
                ],
            },
            Viewer.Everything);

        Assert.True(result.Succeeded, result.Refusal.ToString());

        return result.Entry!;
    }

    private async Task SetStateAsync(
        ServiceProvider provider,
        RiskEntryDto entry,
        RunTaskState state)
    {
        RiskEntryResult result = await Service(provider).UpdateTaskAsync(
            TheRisk,
            entry.Plan!.Tasks[0].Id,
            new RiskTaskRequest { State = state },
            Viewer.Everything);

        Assert.True(result.Succeeded, result.Refusal.ToString());
    }

    private async Task CloseAsync(
        ServiceProvider provider,
        RiskOutcome outcome = RiskOutcome.Resolved)
    {
        RiskEntryResult result = await Service(provider).CloseAsync(
            TheRisk,
            new RiskClosureRequest
            {
                Outcome = outcome,
                Evidence = "Fresh check recorded on file.",
            },
            Viewer.Everything);

        Assert.True(result.Succeeded, result.Refusal.ToString());
    }

    private async Task<RunTaskState> StateAsync(Guid stepId)
    {
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        return await read.WorkforceRiskTasks
            .IgnoreQueryFilters()
            .Where(task => task.Id == stepId)
            .Select(task => task.State)
            .FirstAsync();
    }

    // The step marked by its holder rather than through her task list, for the cases the
    // list cannot reach because the row has already gone.
    private async Task<RiskStepResult> AsAdaStepAsync(ServiceProvider provider, Guid stepId)
    {
        PostgresFixture.StubRequestContext context =
            provider.GetRequiredService<PostgresFixture.StubRequestContext>();

        context.UserId = _adaUserId.ToString();

        try
        {
            return await Service(provider).CompleteOwnStepAsync(stepId, done: true);
        }
        finally
        {
            context.UserId = _ownerUserId.ToString();
        }
    }

    // Runs one call as Ada rather than as the owner, so MineAsync resolves to her list.
    private async Task<T> AsAdaAsync<T>(
        ServiceProvider provider,
        Func<ITaskService, Task<T>> call)
    {
        PostgresFixture.StubRequestContext context =
            provider.GetRequiredService<PostgresFixture.StubRequestContext>();

        context.UserId = _adaUserId.ToString();

        try
        {
            return await call(
                provider.CreateScope().ServiceProvider.GetRequiredService<ITaskService>());
        }
        finally
        {
            context.UserId = _ownerUserId.ToString();
        }
    }

    private async Task<List<Notification>> NoticesAsync(Guid userId)
    {
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        return await read.Notifications
            .IgnoreQueryFilters()
            .Where(notice => notice.UserId == userId
                && notice.Kind == NotificationKind.RiskActionAssigned)
            .ToListAsync();
    }

    private async Task<List<TaskItem>> MirrorsAsync()
    {
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        return await read.TaskItems
            .IgnoreQueryFilters()
            .Where(task => task.SourceKind == TaskSourceKind.WorkforceRisk)
            .ToListAsync();
    }

    private async Task MarkReadAsync(Guid userId)
    {
        await using MoteeDbContext write = fixture.CreateContext(_tenantId);

        await write.Notifications
            .IgnoreQueryFilters()
            .Where(notice => notice.UserId == userId)
            .ExecuteUpdateAsync(set => set.SetProperty(
                notice => notice.ReadAt, _clock.GetUtcNow()));
    }
}
