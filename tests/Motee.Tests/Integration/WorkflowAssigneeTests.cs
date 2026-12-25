using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Employees;
using Motee.Application.Onboarding;
using Motee.Application.Organisation;
using Motee.Application.Workflows;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Domain.Identity;
using Motee.Domain.Onboarding;
using Motee.Domain.Organisation;
using Motee.Domain.Workflows;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// Who a workflow task lands on.
//
// Two things were wrong, and both of them silently. A task could not name the person the
// run was about: the Employee access level resolved to an arbitrary employee in post, and
// a joiner is Pending, so "the joiner fills in their own form" went to somebody else
// entirely. And a task handed to a function went to holders[0] — the first row of an
// unordered query — so "IT sets up their laptop" landed on one person who might be on
// leave, and no other holder could see it at all.
//
// Written before the resolution.
[Collection(PostgresCollection.Name)]
public class WorkflowAssigneeTests(PostgresFixture fixture)
{
    private readonly MovableClock _clock = new(
        new DateTimeOffset(2027, 4, 1, 9, 0, 0, TimeSpan.Zero));

    private static readonly DateOnly Today = new(2027, 4, 1);

    private Guid _tenantId;
    private Guid _departmentId;
    private Guid _headId;
    private Guid _itLevelId;

    // ── relative to the person the run is about ─────────────────────────────

    // The acceptance criterion: the joiner's own task is the joiner's, in their own list
    // and in nobody else's.
    [SkippableFact]
    public async Task TheJoinersOwnTaskIsTheirsAndNobodyElsesr()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Joiner joiner = await JoinerAsync(provider, "ada");

        Guid workflowId = await WorkflowAsync(
            provider, Step("Fill in your starter form", AssigneeKind.Subject));

        RunDto run = await StartAsync(provider, workflowId, joiner);

        RunTaskDto task = Assert.Single(run.Tasks);

        Assert.Equal(joiner.EmployeeId, task.AssigneeEmployeeId);
        Assert.Equal("Ada Okafor", task.AssigneeName);
        Assert.Null(task.UnassignedReason);
        Assert.Null(task.QueueAccessLevelId);

        ActAs(provider, joiner.UserId);

        Assert.Equal(
            ["Fill in your starter form"],
            (await Runs(provider).MyWorkAsync()).Todo.Select(item => item.Title));

        // And it is not on the head's list, who would have been given it before: they
        // are in post and the joiner is not.
        ActAs(provider, await UserForAsync(_headId));

        MyWorkDto theirs = await Runs(provider).MyWorkAsync();

        Assert.Empty(theirs.Todo);
        Assert.Empty(theirs.Queue);
    }

    [SkippableFact]
    public async Task ATaskForTheirManagerGoesToTheirManager()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Joiner joiner = await JoinerAsync(provider, "ada", managerId: _headId);

        Guid workflowId = await WorkflowAsync(
            provider, Step("Agree their objectives", AssigneeKind.SubjectLineManager));

        RunTaskDto task = Assert.Single((await StartAsync(provider, workflowId, joiner)).Tasks);

        Assert.Equal(_headId, task.AssigneeEmployeeId);
        Assert.Equal("Cara Nwosu", task.AssigneeName);
        Assert.Null(task.UnassignedReason);
    }

    // The case the whole thing turns on. It must not fall back to a holder of some
    // access level, because that is how a joiner's objectives ended up with a stranger.
    [SkippableFact]
    public async Task WithNoManagerRecordedTheTaskSaysSoRatherThanGoingToAnybody()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Joiner joiner = await JoinerAsync(provider, "ada");

        Guid workflowId = await WorkflowAsync(
            provider, Step("Agree their objectives", AssigneeKind.SubjectLineManager));

        RunTaskDto task = Assert.Single((await StartAsync(provider, workflowId, joiner)).Tasks);

        Assert.Null(task.AssigneeEmployeeId);
        Assert.Equal("No line manager is recorded for this employee.", task.UnassignedReason);

        // Nobody has it, which is the point: it is not quietly somebody else's.
        ActAs(provider, await UserForAsync(_headId));

        MyWorkDto theirs = await Runs(provider).MyWorkAsync();

        Assert.Empty(theirs.Todo);
        Assert.Empty(theirs.Queue);
    }

    [SkippableFact]
    public async Task ATaskForTheDepartmentHeadGoesToTheHead()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Joiner joiner = await JoinerAsync(provider, "ada");

        Guid workflowId = await WorkflowAsync(
            provider, Step("Introduce them to the team", AssigneeKind.SubjectDepartmentHead));

        RunTaskDto task = Assert.Single((await StartAsync(provider, workflowId, joiner)).Tasks);

        Assert.Equal(_headId, task.AssigneeEmployeeId);
        Assert.Null(task.UnassignedReason);
    }

    // A reviewer relative to the joiner, which is the half the old model could not
    // express at all: a reviewer could only ever be an access level.
    [SkippableFact]
    public async Task AReviewerRelativeToTheJoinerIsTheirManager()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Joiner joiner = await JoinerAsync(provider, "ada", managerId: _headId);

        Guid workflowId = await WorkflowAsync(
            provider,
            Step("Fill in your starter form", AssigneeKind.Subject) with
            {
                HasReviewer = true,
                ReviewerKind = ReviewerKind.SubjectLineManager,
            });

        RunDto run = await StartAsync(provider, workflowId, joiner);
        RunTaskDto task = Assert.Single(run.Tasks);

        Assert.Equal(_headId, task.ReviewerEmployeeId);
        Assert.Equal("Cara Nwosu", task.ReviewerName);

        // The joiner hands it in; their manager signs it off.
        ActAs(provider, joiner.UserId);

        Assert.True((await Runs(provider).SubmitTaskAsync(run.Run.Id, task.Id, null)).Succeeded);

        ActAs(provider, await UserForAsync(_headId));

        Assert.Equal(
            ["Fill in your starter form"],
            (await Runs(provider).MyWorkAsync()).Review.Select(item => item.Title));
    }

    // A run about a vacancy has nobody at its centre. Not an error in the workflow: the
    // same workflow resolves perfectly well for a joiner.
    [SkippableFact]
    public async Task ARunAboutNobodyLeavesTheRelativeTaskUnassigned()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid workflowId = await WorkflowAsync(
            provider, Step("Fill in your starter form", AssigneeKind.Subject));

        RunResult started = await Runs(provider).StartAsync(new StartRunRequest
        {
            WorkflowId = workflowId,
            SubjectKind = RunSubjectKind.Vacancy,
            SubjectId = Guid.NewGuid(),
        });

        Assert.True(started.Succeeded, started.Outcome.ToString());

        RunTaskDto task = Assert.Single(started.Run!.Tasks);

        Assert.Null(task.AssigneeEmployeeId);
        Assert.Equal("This run is not about a person.", task.UnassignedReason);
    }

    // ── a function's work is a queue ────────────────────────────────────────

    // The acceptance criterion: every holder in scope sees it until one of them takes
    // it, and then only the claimant does.
    [SkippableFact]
    public async Task ATeamTaskSitsInEveryHoldersQueueUntilSomebodyTakesIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Joiner joiner = await JoinerAsync(provider, "ada");
        (Guid chidi, Guid chidiUser) = await HolderAsync(provider, "chidi");
        (_, Guid dejiUser) = await HolderAsync(provider, "deji");

        Guid workflowId = await WorkflowAsync(
            provider, Step("Open their IT account", AssigneeKind.AccessLevel));

        RunDto run = await StartAsync(provider, workflowId, joiner);
        RunTaskDto queued = Assert.Single(run.Tasks);

        // Nobody's, and it says whose kind of job it is.
        Assert.Null(queued.AssigneeEmployeeId);
        Assert.Equal(_itLevelId, queued.QueueAccessLevelId);
        Assert.Null(queued.ClaimedAt);
        Assert.Equal("IT Support", queued.AssigneeName);

        foreach (Guid holder in (Guid[])[chidiUser, dejiUser])
        {
            ActAs(provider, holder);

            MyWorkDto theirs = await Runs(provider).MyWorkAsync();

            Assert.Equal(
                ["Open their IT account"], theirs.Queue.Select(item => item.Title));

            // Not an instruction until they take it.
            Assert.Empty(theirs.Todo);
        }

        ActAs(provider, chidiUser);

        RunResult claimed = await Runs(provider).ClaimTaskAsync(run.Run.Id, queued.Id);

        Assert.True(claimed.Succeeded, $"{claimed.Outcome} / {claimed.Reason}");

        RunTaskDto mine = Assert.Single(claimed.Run!.Tasks);

        Assert.Equal(chidi, mine.AssigneeEmployeeId);
        Assert.Equal("Chidi Okafor", mine.AssigneeName);
        Assert.NotNull(mine.ClaimedAt);
        Assert.Null(mine.QueueAccessLevelId);

        MyWorkDto after = await Runs(provider).MyWorkAsync();

        Assert.Equal(["Open their IT account"], after.Todo.Select(item => item.Title));
        Assert.Empty(after.Queue);

        // And it has left the other holder's queue.
        ActAs(provider, dejiUser);

        MyWorkDto others = await Runs(provider).MyWorkAsync();

        Assert.Empty(others.Queue);
        Assert.Empty(others.Todo);
    }

    // Two holders reaching at once. One wins; the other is told, rather than quietly
    // overwriting the first.
    [SkippableFact]
    public async Task TheSecondPersonToClaimIsToldSomebodyBeatThemToIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Joiner joiner = await JoinerAsync(provider, "ada");
        (_, Guid chidiUser) = await HolderAsync(provider, "chidi");
        (_, Guid dejiUser) = await HolderAsync(provider, "deji");

        Guid workflowId = await WorkflowAsync(
            provider, Step("Open their IT account", AssigneeKind.AccessLevel));

        RunDto run = await StartAsync(provider, workflowId, joiner);
        Guid taskId = Assert.Single(run.Tasks).Id;

        ActAs(provider, chidiUser);
        Assert.True((await Runs(provider).ClaimTaskAsync(run.Run.Id, taskId)).Succeeded);

        ActAs(provider, dejiUser);

        RunResult second = await Runs(provider).ClaimTaskAsync(run.Run.Id, taskId);

        Assert.Equal(WorkflowRefusal.AlreadyClaimed, second.Refusal);
        Assert.Contains("Chidi Okafor", second.Reason, StringComparison.Ordinal);
    }

    // Somebody who is not in the team cannot take its work.
    [SkippableFact]
    public async Task SomebodyWhoDoesNotHoldTheLevelCannotTakeTheTask()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Joiner joiner = await JoinerAsync(provider, "ada");
        await HolderAsync(provider, "chidi");

        Guid workflowId = await WorkflowAsync(
            provider, Step("Open their IT account", AssigneeKind.AccessLevel));

        RunDto run = await StartAsync(provider, workflowId, joiner);
        Guid taskId = Assert.Single(run.Tasks).Id;

        ActAs(provider, joiner.UserId);

        RunResult refused = await Runs(provider).ClaimTaskAsync(run.Run.Id, taskId);

        Assert.Equal(WorkflowRefusal.NotYours, refused.Refusal);
    }

    [SkippableFact]
    public async Task PuttingItBackMakesItAnybodysAgain()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Joiner joiner = await JoinerAsync(provider, "ada");
        (_, Guid chidiUser) = await HolderAsync(provider, "chidi");
        (_, Guid dejiUser) = await HolderAsync(provider, "deji");

        Guid workflowId = await WorkflowAsync(
            provider, Step("Open their IT account", AssigneeKind.AccessLevel));

        RunDto run = await StartAsync(provider, workflowId, joiner);
        Guid taskId = Assert.Single(run.Tasks).Id;

        ActAs(provider, chidiUser);

        Assert.True((await Runs(provider).StartTaskAsync(run.Run.Id, taskId)).Succeeded);

        RunResult released = await Runs(provider).ReleaseTaskAsync(run.Run.Id, taskId);

        Assert.True(released.Succeeded, $"{released.Outcome} / {released.Reason}");

        RunTaskDto back = Assert.Single(released.Run!.Tasks);

        Assert.Null(back.AssigneeEmployeeId);
        Assert.Equal(_itLevelId, back.QueueAccessLevelId);
        Assert.Equal("IT Support", back.AssigneeName);

        // Back to not started, so the next holder does not inherit something that reads
        // as though they began it.
        Assert.Equal(RunTaskState.NotStarted, back.State);
        Assert.Null(back.StartedAt);

        ActAs(provider, dejiUser);

        Assert.Equal(
            ["Open their IT account"],
            (await Runs(provider).MyWorkAsync()).Queue.Select(item => item.Title));
    }

    [SkippableFact]
    public async Task ItIsNotYoursToPutBackIfYouNeverTookIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Joiner joiner = await JoinerAsync(provider, "ada");
        (_, Guid chidiUser) = await HolderAsync(provider, "chidi");
        (_, Guid dejiUser) = await HolderAsync(provider, "deji");

        Guid workflowId = await WorkflowAsync(
            provider, Step("Open their IT account", AssigneeKind.AccessLevel));

        RunDto run = await StartAsync(provider, workflowId, joiner);
        Guid taskId = Assert.Single(run.Tasks).Id;

        ActAs(provider, chidiUser);
        Assert.True((await Runs(provider).ClaimTaskAsync(run.Run.Id, taskId)).Succeeded);

        ActAs(provider, dejiUser);

        Assert.Equal(
            WorkflowRefusal.NotYours,
            (await Runs(provider).ReleaseTaskAsync(run.Run.Id, taskId)).Refusal);
    }

    // Getting on with the work is a claim. Making somebody press claim and then press
    // start is two buttons for one decision, and a task handed in by a holder who never
    // claimed it would read as still anybody's.
    [SkippableFact]
    public async Task StartingQueuedWorkTakesItOutOfTheQueue()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Joiner joiner = await JoinerAsync(provider, "ada");
        (Guid chidi, Guid chidiUser) = await HolderAsync(provider, "chidi");

        Guid workflowId = await WorkflowAsync(
            provider, Step("Open their IT account", AssigneeKind.AccessLevel));

        RunDto run = await StartAsync(provider, workflowId, joiner);
        Guid taskId = Assert.Single(run.Tasks).Id;

        ActAs(provider, chidiUser);

        RunResult started = await Runs(provider).StartTaskAsync(run.Run.Id, taskId);

        Assert.True(started.Succeeded, $"{started.Outcome} / {started.Reason}");

        RunTaskDto task = Assert.Single(started.Run!.Tasks);

        Assert.Equal(chidi, task.AssigneeEmployeeId);
        Assert.NotNull(task.ClaimedAt);
        Assert.Equal(RunTaskState.InProgress, task.State);
    }

    // A reviewing access level is a queue too: any holder in scope can sign it off,
    // except the person who did it.
    [SkippableFact]
    public async Task AnyHolderCanSignOffQueuedReviewWorkExceptWhoeverDidIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Joiner joiner = await JoinerAsync(provider, "ada");
        (_, Guid chidiUser) = await HolderAsync(provider, "chidi");
        (_, Guid dejiUser) = await HolderAsync(provider, "deji");

        Guid workflowId = await WorkflowAsync(
            provider,
            Step("Open their IT account", AssigneeKind.AccessLevel) with
            {
                HasReviewer = true,
                ReviewerKind = ReviewerKind.AccessLevel,
                ReviewerAccessLevelId = _itLevelId,
            });

        RunDto run = await StartAsync(provider, workflowId, joiner);
        Guid taskId = Assert.Single(run.Tasks).Id;

        ActAs(provider, chidiUser);

        Assert.True((await Runs(provider).SubmitTaskAsync(run.Run.Id, taskId, null)).Succeeded);

        // Chidi did it, so it is not Chidi's to sign off even though they hold the level.
        MyWorkDto theirs = await Runs(provider).MyWorkAsync();

        Assert.Empty(theirs.Review);
        Assert.Equal(
            ["Open their IT account"], theirs.Others.Select(item => item.Title));

        RunResult own = await Runs(provider).ApproveTaskAsync(run.Run.Id, taskId, null);

        Assert.Equal(WorkflowRefusal.NotYours, own.Refusal);

        // Deji holds the same level and did not do the work, so it is theirs.
        ActAs(provider, dejiUser);

        Assert.Equal(
            ["Open their IT account"],
            (await Runs(provider).MyWorkAsync()).Review.Select(item => item.Title));

        Assert.True(
            (await Runs(provider).ApproveTaskAsync(run.Run.Id, taskId, "Checked.")).Succeeded);
    }

    // A department-scoped workflow's queue belongs to the holders in that department.
    // Offering it to the rest would undo the scope the workflow was given.
    [SkippableFact]
    public async Task ADepartmentScopedQueueStopsAtTheDepartment()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Joiner joiner = await JoinerAsync(provider, "ada");
        (_, Guid insideUser) = await HolderAsync(provider, "chidi");

        Guid salesId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Sales", Code = "SAL" }))
            .Department!.Id;

        (_, Guid outsideUser) = await HolderAsync(provider, "deji", departmentId: salesId);

        Guid workflowId = await WorkflowAsync(
            provider,
            Step("Open their IT account", AssigneeKind.AccessLevel),
            departmentId: _departmentId);

        RunDto run = await StartAsync(provider, workflowId, joiner);

        Assert.Single(run.Tasks);

        ActAs(provider, insideUser);

        Assert.Equal(
            ["Open their IT account"],
            (await Runs(provider).MyWorkAsync()).Queue.Select(item => item.Title));

        ActAs(provider, outsideUser);

        Assert.Empty((await Runs(provider).MyWorkAsync()).Queue);
    }

    // Reassigning is HR's control and overrides the queue: the task becomes one person's
    // and says who it was taken off.
    [SkippableFact]
    public async Task ReassigningAQueuedTaskGivesItToSomebodyOutright()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Joiner joiner = await JoinerAsync(provider, "ada");

        Guid workflowId = await WorkflowAsync(
            provider, Step("Open their IT account", AssigneeKind.AccessLevel));

        RunDto run = await StartAsync(provider, workflowId, joiner);
        Guid taskId = Assert.Single(run.Tasks).Id;

        RunResult moved = await Runs(provider).ReassignTaskAsync(run.Run.Id, taskId, _headId);

        Assert.True(moved.Succeeded, $"{moved.Outcome} / {moved.Reason}");

        RunTaskDto task = Assert.Single(moved.Run!.Tasks);

        Assert.Equal(_headId, task.AssigneeEmployeeId);
        Assert.Null(task.QueueAccessLevelId);
        Assert.Equal("IT Support", task.ReassignedFrom);
    }

    // ── applying a new workflow to records already open ─────────────────────

    // A company that writes its onboarding checklist in week two has joiners already
    // underway with no checklist at all. Nothing used to reach them.
    [SkippableFact]
    public async Task ApplyingAWorkflowToOpenRecordsStartsOneRunEach()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Joiner first = await JoinerAsync(provider, "ada");
        Joiner second = await JoinerAsync(provider, "bola");

        Assert.Empty((await Runs(provider).ListAsync(new RunQuery { PageSize = 50 })).Items);

        Guid workflowId = await WorkflowAsync(
            provider,
            Step("Fill in your starter form", AssigneeKind.Subject),
            trigger: WorkflowTriggerEvent.OnboardingInitiated);

        ApplyResult applied = await Workflows(provider).ApplyToOpenAsync(workflowId);

        Assert.True(applied.Succeeded, applied.Outcome.ToString());
        Assert.Equal(2, applied.Started);
        Assert.Equal(0, applied.Skipped);

        // One run each, and each one about its own joiner.
        IReadOnlyList<RunRowDto> runs =
            (await Runs(provider).ListAsync(new RunQuery { PageSize = 50 })).Items;

        Assert.Equal(2, runs.Count);

        foreach (Joiner joiner in (Joiner[])[first, second])
        {
            RunDto run = (await Runs(provider).GetAsync(
                runs.Single(row => row.SubjectId == joiner.RecordId).Id))!;

            Assert.Equal(joiner.EmployeeId, Assert.Single(run.Tasks).AssigneeEmployeeId);
        }

        // Safe to press twice: nothing new, and it says so.
        ApplyResult again = await Workflows(provider).ApplyToOpenAsync(workflowId);

        Assert.Equal(0, again.Started);
        Assert.Equal(2, again.Skipped);
        Assert.Equal(2, (await Runs(provider).ListAsync(new RunQuery { PageSize = 50 }))
            .TotalItems);
    }

    // ── arrangement ─────────────────────────────────────────────────────────

    private sealed record Joiner(Guid EmployeeId, Guid UserId, Guid RecordId);

    private async Task<ServiceProvider> ArrangeAsync()
    {
        await fixture.ResetAsync();

        RegisterTenantResult registration = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Owner",
            LastName = "Okafor",
            Email = "owner@acme.com",
            CompanyName = "Acme Corporation",
            Password = "correct-horse",
            CountryCode = "NG",
        });

        Assert.True(registration.Succeeded, string.Join("; ", registration.Errors));

        _tenantId = registration.TenantId;

        ServiceProvider provider = fixture.BuildProvider(
            services => services.AddSingleton<TimeProvider>(_clock));

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            registration.UserId.ToString();

        _departmentId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" }))
            .Department!.Id;

        // Somebody in post from the start: the company's first employee, who heads the
        // department and stands in wherever a test needs a real person.
        _headId = (await Resolve<IEmployeeService>(provider).CreateAsync(new EmployeeRequest
        {
            FirstName = "Cara",
            LastName = "Nwosu",
            Email = "cara@acme.com",
            Phone = "08012345678",
            JobTitle = "Head of Engineering",
            DepartmentId = _departmentId,
            EmploymentType = EmploymentType.FullTime,
            Status = EmployeeStatus.Active,
            StartDate = new DateOnly(2024, 1, 10),
        })).Employee!.Id;

        await AccountAsync(_headId, "cara", null);

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            Department department = await seed.Departments
                .FirstAsync(row => row.Id == _departmentId);

            department.HeadEmployeeId = _headId;

            await seed.SaveChangesAsync();
        }

        _itLevelId = await LevelAsync();

        // A new company is seeded with a standard onboarding checklist, whose own IT
        // tasks would queue to the same team these tests are watching. Every test here
        // is about the one workflow it writes itself.
        await DeactivateSeededOnboardingAsync();

        return provider;
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static IWorkflowRunService Runs(ServiceProvider provider) =>
        Resolve<IWorkflowRunService>(provider);

    private static IWorkflowService Workflows(ServiceProvider provider) =>
        Resolve<IWorkflowService>(provider);

    private static void ActAs(ServiceProvider provider, Guid userId) =>
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            userId.ToString();

    // A joiner: Pending, not in post, with an account of their own — which is the shape
    // no access level could ever resolve to.
    private async Task<Joiner> JoinerAsync(
        ServiceProvider provider,
        string handle,
        Guid? managerId = null)
    {
        EmployeeResult hired = await Resolve<IEmployeeService>(provider)
            .CreateAsync(new EmployeeRequest
            {
                FirstName = char.ToUpperInvariant(handle[0]) + handle[1..],
                LastName = "Okafor",
                Email = $"{handle}@acme.com",
                Phone = "08012345678",
                JobTitle = "Engineer",
                DepartmentId = _departmentId,
                EmploymentType = EmploymentType.FullTime,
                Status = EmployeeStatus.Pending,
                StartDate = Today.AddDays(14),
                ManagerId = managerId ?? _headId,
            });

        Assert.True(hired.Succeeded, hired.Outcome.ToString());

        // Only where the test asked for one: the point of several of these is a joiner
        // with nobody recorded above them.
        if (managerId is null)
        {
            await using MoteeDbContext clear = fixture.CreateContext(_tenantId);

            Employee employee = await clear.Employees
                .FirstAsync(row => row.Id == hired.Employee!.Id);

            employee.ManagerId = null;

            await clear.SaveChangesAsync();
        }

        Guid userId = await AccountAsync(hired.Employee!.Id, handle, null);

        OnboardingRecord record = await Resolve<IOnboardingService>(provider)
            .EnsureAsync(hired.Employee!.Id);

        return new Joiner(hired.Employee!.Id, userId, record.Id);
    }

    // Somebody in the IT team, in post, with an account that holds the level.
    private async Task<(Guid EmployeeId, Guid UserId)> HolderAsync(
        ServiceProvider provider,
        string handle,
        Guid? departmentId = null)
    {
        EmployeeResult hired = await Resolve<IEmployeeService>(provider)
            .CreateAsync(new EmployeeRequest
            {
                FirstName = char.ToUpperInvariant(handle[0]) + handle[1..],
                LastName = "Okafor",
                Email = $"{handle}@acme.com",
                Phone = "08012345678",
                JobTitle = "IT Support",
                DepartmentId = departmentId ?? _departmentId,
                EmploymentType = EmploymentType.FullTime,
                Status = EmployeeStatus.Active,
                StartDate = new DateOnly(2024, 6, 1),
                ManagerId = _headId,
            });

        Assert.True(hired.Succeeded, hired.Outcome.ToString());

        return (hired.Employee!.Id, await AccountAsync(hired.Employee!.Id, handle, _itLevelId));
    }

    private async Task<Guid> AccountAsync(Guid employeeId, string handle, Guid? accessLevelId)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        Guid userId = Guid.NewGuid();

        seed.Users.Add(new Motee.Infrastructure.Identity.ApplicationUser
        {
            Id = userId,
            FirstName = char.ToUpperInvariant(handle[0]) + handle[1..],
            LastName = "Okafor",
            Email = $"{handle}-login@acme.com",
            NormalizedEmail = $"{handle.ToUpperInvariant()}-LOGIN@ACME.COM",
            EmailConfirmed = true,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        // ICurrentEmployee reads the membership: without one, nobody is anybody.
        seed.TenantMemberships.Add(new Motee.Domain.Tenants.TenantMembership
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            TenantId = _tenantId,
            EmployeeId = employeeId,
            Status = Motee.Domain.Tenants.MembershipStatus.Active,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        if (accessLevelId is Guid levelId)
        {
            seed.UserAccessLevels.Add(new UserAccessLevel
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                UserId = userId,
                AccessLevelId = levelId,
                AssignedAt = DateTimeOffset.UtcNow,
            });
        }

        await seed.SaveChangesAsync();

        return userId;
    }

    private async Task<Guid> UserForAsync(Guid employeeId)
    {
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        return await read.TenantMemberships
            .Where(membership => membership.EmployeeId == employeeId
                && membership.TenantId == _tenantId)
            .Select(membership => membership.UserId)
            .FirstAsync();
    }

    // One level, renamed so the queue reads as a team rather than as a permission set.
    private async Task<Guid> LevelAsync()
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        AccessLevel level = await seed.AccessLevels
            .FirstAsync(row => row.TemplateSlug == Roles.ToSlug(Role.ItAdmin));

        level.Name = "IT Support";

        await seed.SaveChangesAsync();

        return level.Id;
    }

    private static WorkflowTaskRequest Step(string title, AssigneeKind kind) => new()
    {
        Title = title,
        AssigneeKind = kind,
        DueDayOffset = 1,
        Priority = WorkflowTaskPriority.Critical,
    };

    private async Task<Guid> WorkflowAsync(
        ServiceProvider provider,
        WorkflowTaskRequest task,
        Guid? departmentId = null,
        WorkflowTriggerEvent? trigger = null)
    {
        // An access-level task needs the level; a relative one deliberately needs
        // nothing, which is half of what these tests are about.
        WorkflowTaskRequest step = task.AssigneeKind == AssigneeKind.AccessLevel
            ? task with { AssigneeAccessLevelId = _itLevelId }
            : task;

        WorkflowResult created = await Workflows(provider).CreateAsync(new WorkflowRequest
        {
            Title = "Engineering onboarding",
            TriggerMode = trigger is null
                ? WorkflowTriggerMode.Manual
                : WorkflowTriggerMode.Automatic,
            ScheduleKind = trigger is null ? ScheduleKind.Fixed : ScheduleKind.Relative,
            TriggerEvent = trigger,
            OffsetValue = trigger is null ? null : 0,
            OffsetUnit = ScheduleOffsetUnit.Days,
            ScheduleOn = trigger is null ? Today : null,
            ScheduleAt = trigger is null ? new TimeOnly(9, 0) : null,
            ScopeKind = departmentId is null
                ? WorkflowScopeKind.All
                : WorkflowScopeKind.Department,
            ScopeDepartmentId = departmentId,
            Status = WorkflowStatus.Active,
            Tasks = [step],
        });

        Assert.True(created.Succeeded, $"{created.Outcome} / {created.Refusal}");

        return created.Workflow!.Workflow.Id;
    }

    private static async Task<RunDto> StartAsync(
        ServiceProvider provider,
        Guid workflowId,
        Joiner joiner)
    {
        RunResult started = await Runs(provider).StartAsync(new StartRunRequest
        {
            WorkflowId = workflowId,
            SubjectKind = RunSubjectKind.OnboardingRecord,
            SubjectId = joiner.RecordId,
        });

        Assert.True(started.Succeeded, $"{started.Outcome} / {started.Reason}");

        return started.Run!;
    }

    private async Task DeactivateSeededOnboardingAsync()
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        await seed.Workflows
            .Where(workflow => workflow.TriggerEvent == WorkflowTriggerEvent.OnboardingInitiated)
            .ExecuteUpdateAsync(
                update => update.SetProperty(workflow => workflow.Status, WorkflowStatus.Draft));
    }
}
