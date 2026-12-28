using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Approvals;
using Motee.Application.Auth;
using Motee.Application.Common;
using Motee.Application.Employees;
using Motee.Application.Offboarding;
using Motee.Application.Onboarding;
using Motee.Application.Organisation;
using Motee.Application.Recruitment;
using Motee.Application.Workflows;
using Motee.Domain.Approvals;
using Motee.Domain.Employees;
using Motee.Domain.Offboarding;
using Motee.Domain.Organisation;
using Motee.Domain.Recruitment;
using Motee.Domain.Workflows;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// Lifecycle events starting the work they imply.
//
// This is the gap the onboarding incident exposed. A company completed setup, invited
// its first employee, watched them open the join link and finish the wizard — and ended
// with an onboarding record at PreBoarding, no tasks, and nothing on the server that
// would ever move it. Workflows carried a trigger event, the four seeded flows set one,
// and nothing read it: StartAsync had a single caller, the controller behind
// POST /workflow-runs. The client's own listener stands aside while signed in on the
// understanding that the server does this.
//
// Written before the trigger.
[Collection(PostgresCollection.Name)]
public class WorkflowTriggerTests(PostgresFixture fixture)
{
    private static readonly DateOnly Today = new(2026, 6, 15);

    private readonly MovableClock _clock = new(
        new DateTimeOffset(Today.ToDateTime(new TimeOnly(9, 0)), TimeSpan.Zero));

    private Guid _tenantId;
    private Guid _engineeringId;

    // ── onboarding: a hire gets their tasks ─────────────────────────────────

    // The acceptance criterion, exactly: creating an onboarding record for a new hire
    // creates a run with its tasks, without any client call.
    [SkippableFact]
    public async Task HiringSomebodyStartsTheirOnboardingTasks()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid employeeId = await HireAsync(provider, "Bola");

        OnboardingDto record = await PackAsync(provider, employeeId);

        Assert.NotNull(record.RunId);
        Assert.Null(record.WorkflowUnavailableReason);

        RunDto run = (await Runs(provider).GetAsync(record.RunId!.Value))!;

        Assert.Equal(WorkflowTriggerEvent.OnboardingInitiated, run.Run.Trigger);
        Assert.Equal(RunSubjectKind.OnboardingRecord, run.Run.SubjectKind);
        Assert.Equal(record.Id, run.Run.SubjectId);
        Assert.Equal("Bola Okafor", run.Run.SubjectName);
        Assert.NotEmpty(run.Tasks);
    }

    // Day one, not the day HR typed them in. The seeded offsets are written against the
    // start date — "ship equipment by day 16" is sixteen days from when they start — so
    // a hire entered three months early would otherwise arrive to a checklist that has
    // been overdue since before they were offered the job.
    [SkippableFact]
    public async Task TheTasksAreCountedFromTheDayTheyStart()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        DateOnly starts = Today.AddMonths(2);

        Guid employeeId = await HireAsync(provider, "Bola", startDate: starts);

        RunDto run = await RunForAsync(provider, employeeId);

        Assert.Equal(starts, run.Run.AnchorOn);
    }

    // The second acceptance criterion: firing the same event twice yields one run.
    [SkippableFact]
    public async Task TheSameHireIsNotGivenTwoSetsOfTasks()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid employeeId = await HireAsync(provider, "Bola");

        Guid first = (await PackAsync(provider, employeeId)).RunId!.Value;

        // The event again, as a retry or a second code path would fire it.
        await Resolve<IOnboardingService>(provider).StartTasksAsync(employeeId);

        Assert.Equal(first, (await PackAsync(provider, employeeId)).RunId);

        Assert.Equal(
            1,
            await CountRunsAsync(RunSubjectKind.OnboardingRecord));
    }

    // The third: if no workflow matches, the record says so and nothing fails.
    //
    // Archived rather than deleted, because that is what a company that does not use
    // the seeded flow actually does — and the symptom either way is a joiner with an
    // empty checklist, which is the thing that must not look like a bug.
    [SkippableFact]
    public async Task AHireWithNoWorkflowToRunIsStillHiredAndSaysWhy()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ArchiveAsync(WorkflowTriggerEvent.OnboardingInitiated);

        Guid employeeId = await HireAsync(provider, "Bola");

        OnboardingDto record = await PackAsync(provider, employeeId);

        Assert.Null(record.RunId);
        Assert.NotNull(record.WorkflowUnavailableReason);
        Assert.Contains("onboarding", record.WorkflowUnavailableReason!, StringComparison.OrdinalIgnoreCase);
    }

    // ── which workflow ──────────────────────────────────────────────────────

    // R2's acceptance criterion, through the real path rather than against the rule:
    // an Engineering hire runs Engineering's workflow where one exists.
    [SkippableFact]
    public async Task ADepartmentsOwnWorkflowIsTheOneThatRuns()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid engineeringFlow = await DepartmentWorkflowAsync(provider, _engineeringId);

        Guid employeeId = await HireAsync(provider, "Bola");

        Assert.Equal(engineeringFlow, (await RunForAsync(provider, employeeId)).Run.WorkflowId);
    }

    // And the same question asked without hiring anybody, which is what the screen does
    // to say "this hire will run X" before anybody commits.
    [SkippableFact]
    public async Task TheSameChoiceCanBePreviewedWithoutStartingAnything()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid engineeringFlow = await DepartmentWorkflowAsync(provider, _engineeringId);

        WorkflowMatchDto match = await Resolve<IWorkflowTrigger>(provider).MatchAsync(
            WorkflowTriggerEvent.OnboardingInitiated, _engineeringId, EmploymentType.FullTime);

        Assert.Equal(engineeringFlow, match.WorkflowId);
        Assert.Null(match.Reason);

        // Nothing ran.
        Assert.Equal(0, await CountRunsAsync(RunSubjectKind.OnboardingRecord));
    }

    // Conditional work is judged against the hire's own facts. The seeded flow enrols
    // everybody in benefits *except* contractors, so a run started with no facts at all
    // enrols contractors in benefits — which is the kind of wrong nobody notices until
    // the invoice.
    [SkippableFact]
    public async Task AContractorsRunKnowsTheyAreAContractor()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid employeeId = await HireAsync(
            provider, "Bola", employmentType: EmploymentType.Contract);

        RunDto run = await RunForAsync(provider, employeeId);

        Assert.Contains(WorkflowCondition.Contractor, run.Run.Context);

        // And the benefits task, which applies unless they are one, is settled from the
        // start rather than left looking unfinished.
        RunTaskDto? benefits = run.Tasks
            .FirstOrDefault(task => task.Title.Contains(
                "Benefits", StringComparison.OrdinalIgnoreCase));

        Assert.NotNull(benefits);
        Assert.Equal(RunTaskStatus.Skipped, benefits!.Status);
    }

    // A company can write a workflow that starts some time after the event rather than
    // with it. Every seeded flow uses nought — the per-task day offsets carry the
    // timing — so this is the only place the offset is read.
    //
    // The queue is replaced here because the one the container registers outside the
    // API runs the job inline, which is what makes the rest of the suite exercise the
    // flow end to end and also what hides this branch.
    [SkippableFact]
    public async Task AWorkflowWithAnOffsetIsHeldRatherThanStartedNow()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        RecordingQueue held = new();

        await using ServiceProvider provider = await ArrangeAsync(
            services => services.AddScoped<IWorkflowStartQueue>(_ => held));

        await ArchiveAsync(WorkflowTriggerEvent.OnboardingInitiated);
        await DepartmentWorkflowAsync(provider, _engineeringId, offsetDays: 3);

        Guid employeeId = await HireAsync(provider, "Bola");

        OnboardingDto record = await PackAsync(provider, employeeId);

        // Nothing has run, and the pack says so rather than looking like a company with
        // no workflow at all.
        Assert.Null(record.RunId);
        Assert.NotNull(record.WorkflowUnavailableReason);
        Assert.Contains("3 days", record.WorkflowUnavailableReason!, StringComparison.Ordinal);

        (DeferredRunStart start, TimeSpan delay) = Assert.Single(held.Scheduled);

        Assert.Equal(TimeSpan.FromDays(3), delay);
        Assert.Equal(record.Id, start.SubjectId);
        Assert.Equal(WorkflowTriggerEvent.OnboardingInitiated, start.Trigger);
        Assert.Equal(_tenantId, start.TenantId);
    }

    // And when the job wakes up, the record stops claiming it has no tasks. Derived
    // rather than stored for exactly this: the job knows nothing of onboarding records,
    // so nothing would come back to clear a column.
    [SkippableFact]
    public async Task ThePackStopsSayingItHasNoTasksOnceTheHeldRunStarts()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        RecordingQueue held = new();

        await using ServiceProvider provider = await ArrangeAsync(
            services => services.AddScoped<IWorkflowStartQueue>(_ => held));

        await ArchiveAsync(WorkflowTriggerEvent.OnboardingInitiated);
        await DepartmentWorkflowAsync(provider, _engineeringId, offsetDays: 3);

        Guid employeeId = await HireAsync(provider, "Bola");

        (DeferredRunStart start, _) = Assert.Single(held.Scheduled);

        // The job, three days later.
        await Resolve<IWorkflowStarter>(provider).StartAsync(start);

        OnboardingDto record = await PackAsync(provider, employeeId);

        Assert.NotNull(record.RunId);
        Assert.Null(record.WorkflowUnavailableReason);
    }

    private sealed class RecordingQueue : IWorkflowStartQueue
    {
        public List<(DeferredRunStart Start, TimeSpan Delay)> Scheduled { get; } = [];

        public void Schedule(DeferredRunStart start, TimeSpan delay) =>
            Scheduled.Add((start, delay));
    }

    // ── recruitment: an approved vacancy starts the hiring work ─────────────

    // RF4's acceptance criterion. This company has no vacancy chain — the seeder writes
    // the workforce-request one and not a vacancy one — so submitting approves outright,
    // and that is the moment the hiring work begins for them.
    [SkippableFact]
    public async Task ApprovingAVacancyStartsTheRecruitmentTasks()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        VacancyDto vacancy = await VacancyAsync(provider);

        VacancyResult submitted = await Resolve<IVacancyService>(provider)
            .SubmitAsync(vacancy.Id);

        Assert.True(submitted.Succeeded, submitted.Outcome.ToString());
        Assert.Equal(VacancyStatus.Approved, submitted.Vacancy!.Status);

        RunDto run = await RunBySubjectAsync(provider, RunSubjectKind.Vacancy, vacancy.Id);

        Assert.Equal(WorkflowTriggerEvent.RecruitmentInitiated, run.Run.Trigger);
        Assert.Equal("Backend Engineer", run.Run.SubjectName);
        Assert.NotEmpty(run.Tasks);

        // Today, not the target start date. This is work that begins now — agree the
        // job description, write the advert — unlike preboarding, which is counted from
        // day one.
        Assert.Equal(Today, run.Run.AnchorOn);
    }

    [SkippableFact]
    public async Task TheSameVacancyIsNotGivenTwoSetsOfTasks()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        VacancyDto vacancy = await VacancyAsync(provider);

        await Resolve<IVacancyService>(provider).SubmitAsync(vacancy.Id);
        await Resolve<IWorkflowTrigger>(provider).FireAsync(new FireWorkflowRequest
        {
            On = WorkflowTriggerEvent.RecruitmentInitiated,
            SubjectKind = RunSubjectKind.Vacancy,
            SubjectId = vacancy.Id,
            DepartmentId = _engineeringId,
            EmploymentType = EmploymentType.FullTime,
        });

        Assert.Equal(1, await CountRunsAsync(RunSubjectKind.Vacancy));
    }

    // ── preboarding: a signed acceptance starts pre-employment ──────────────

    // The other RF4 criterion. Fired on acceptance rather than at send-to-onboarding so
    // it happens whether or not the company has asked for onboarding to follow
    // automatically — the contract still has to go out either way.
    [SkippableFact]
    public async Task AcceptingAnOfferStartsThePreboardingTasks()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        (Guid candidateId, DateOnly starts) = await HiredCandidateAsync(provider);

        RunDto run = await RunBySubjectAsync(provider, RunSubjectKind.Candidate, candidateId);

        Assert.Equal(WorkflowTriggerEvent.PreboardingInitiated, run.Run.Trigger);
        Assert.Equal("Chidi Eze", run.Run.SubjectName);
        Assert.NotEmpty(run.Tasks);

        // Preboarding offsets are written against day one, so the vacancy's target start
        // date is the anchor.
        Assert.Equal(starts, run.Run.AnchorOn);
    }

    // The handover after an automatic start must not open a second run, which is the
    // shape RF2 made reachable: acceptance starts onboarding, and the drawer still
    // offers "send to onboarding".
    [SkippableFact]
    public async Task TheHandoverAfterAcceptanceDoesNotStartASecondRun()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        (Guid candidateId, _) = await HiredCandidateAsync(provider);

        await Resolve<ICandidateService>(provider).SendToOnboardingAsync(candidateId);

        Assert.Equal(1, await CountRunsAsync(RunSubjectKind.Candidate));
    }

    // ── offboarding: an approved exit starts the exit work ──────────────────

    // Approval, not notice. It used to fire the moment a resignation was recorded, which
    // left a trail of clearance tasks behind every exit later refused or withdrawn — for
    // somebody who was staying. The due dates are unaffected: every offboarding offset is
    // counted from the last working day, not from when the run began.
    [SkippableFact]
    public async Task AnApprovedExitStartsTheOffboardingTasks()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid employeeId = await HireAsync(provider, "Bola");
        DateOnly leaving = Today.AddMonths(1);

        OffboardingResult leaver = await Resolve<IOffboardingService>(provider)
            .InitiateAsync(new InitiateOffboardingRequest
            {
                EmployeeId = employeeId,
                ExitReason = ExitReason.Resignation,
                LastWorkingDate = leaving,
            });

        Assert.True(leaver.Succeeded, leaver.Outcome.ToString());

        // Nothing yet. A new company is seeded with an exit chain, so the record is
        // waiting on it rather than approved.
        Assert.Equal(0, await CountRunsAsync(RunSubjectKind.OffboardingRecord));

        // The owner catches the HR step, as they do for any level nobody holds yet.
        Assert.True((await Resolve<IApprovalService>(provider).DecideAsync(
            leaver.Record!.ApprovalInstanceId!.Value,
            ApprovalStepStatus.Approved)).Succeeded);

        RunDto run = await RunBySubjectAsync(
            provider, RunSubjectKind.OffboardingRecord, leaver.Record!.Id);

        Assert.Equal(WorkflowTriggerEvent.OffboardingInitiated, run.Run.Trigger);
        Assert.Equal("Bola Okafor", run.Run.SubjectName);
        Assert.NotEmpty(run.Tasks);

        // Counted from their last day, which is what every offboarding offset is written
        // against: revoke access on the day, final pay within five.
        Assert.Equal(leaving, run.Run.AnchorOn);
    }

    // ── arrangement ─────────────────────────────────────────────────────────

    private async Task<ServiceProvider> ArrangeAsync(
        Action<IServiceCollection>? configure = null)
    {
        await fixture.ResetAsync();

        RegisterTenantResult registration = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Ada",
            LastName = "Okafor",
            Email = "ada@acme.com",
            CompanyName = "Acme Corporation",
            Password = "correct-horse",
            CountryCode = "NG",
        });

        Assert.True(registration.Succeeded, string.Join("; ", registration.Errors));

        _tenantId = registration.TenantId;

        ServiceProvider provider = fixture.BuildProvider(services =>
        {
            services.AddSingleton<TimeProvider>(_clock);
            configure?.Invoke(services);
        });

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            registration.UserId.ToString();

        _engineeringId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" }))
            .Department!.Id;

        return provider;
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static IWorkflowRunService Runs(ServiceProvider provider) =>
        Resolve<IWorkflowRunService>(provider);

    private async Task<Guid> HireAsync(
        ServiceProvider provider,
        string first,
        DateOnly? startDate = null,
        EmploymentType employmentType = EmploymentType.FullTime)
    {
        EmployeeResult hired = await Resolve<IEmployeeService>(provider)
            .CreateAsync(new EmployeeRequest
            {
                FirstName = first,
                LastName = "Okafor",
                Email = $"{first.ToLowerInvariant()}@acme.com",
                Phone = "08012345678",
                JobTitle = "Engineer",
                DepartmentId = _engineeringId,
                EmploymentType = employmentType,
                Status = EmployeeStatus.Pending,
                StartDate = startDate ?? Today.AddDays(7),
            });

        Assert.True(hired.Succeeded, hired.Outcome.ToString());

        return hired.Employee!.Id;
    }

    private static async Task<OnboardingDto> PackAsync(
        ServiceProvider provider,
        Guid employeeId)
    {
        OnboardingDto? found = await Resolve<IOnboardingService>(provider).MineAsync();

        // MineAsync reads the caller's own record, which is not this; the pipeline list
        // is how HR sees somebody else's.
        PagedResult<OnboardingDto> page = await Resolve<IOnboardingService>(provider)
            .ListAsync(new OnboardingQuery { PageSize = 100 });

        return found?.EmployeeId == employeeId
            ? found
            : page.Items.Single(record => record.EmployeeId == employeeId);
    }

    private static async Task<RunDto> RunForAsync(ServiceProvider provider, Guid employeeId)
    {
        OnboardingDto record = await PackAsync(provider, employeeId);

        Assert.NotNull(record.RunId);

        return (await Runs(provider).GetAsync(record.RunId!.Value))!;
    }

    private static async Task<RunDto> RunBySubjectAsync(
        ServiceProvider provider,
        RunSubjectKind kind,
        Guid subjectId)
    {
        PagedResult<RunRowDto> page = await Runs(provider).ListAsync(new RunQuery
        {
            SubjectKind = kind,
            SubjectId = subjectId,
            PageSize = 50,
        });

        RunRowDto row = Assert.Single(page.Items);

        return (await Runs(provider).GetAsync(row.Id))!;
    }

    private async Task<int> CountRunsAsync(RunSubjectKind kind)
    {
        await using MoteeDbContext context = fixture.CreateContext(_tenantId);

        return await context.WorkflowRuns.CountAsync(run => run.SubjectKind == kind);
    }

    // The company's own workflow for one department, written the way the builder writes
    // one: active, automatic, relative, firing as the event lands.
    private async Task<Guid> DepartmentWorkflowAsync(
        ServiceProvider provider,
        Guid departmentId,
        int offsetDays = 0)
    {
        WorkflowResult created = await Resolve<IWorkflowService>(provider)
            .CreateAsync(new WorkflowRequest
            {
                Title = "Engineering Onboarding",
                TriggerMode = WorkflowTriggerMode.Automatic,
                ScheduleKind = ScheduleKind.Relative,
                TriggerEvent = WorkflowTriggerEvent.OnboardingInitiated,
                OffsetValue = offsetDays,
                OffsetUnit = ScheduleOffsetUnit.Days,
                ScopeKind = WorkflowScopeKind.Department,
                ScopeDepartmentId = departmentId,
                Tasks =
                [
                    new WorkflowTaskRequest
                    {
                        Title = "Pair them with a mentor",
                        AssigneeKind = AssigneeKind.AccessLevel,
                        AssigneeAccessLevelId = await LevelAsync(),
                        DueDayOffset = 1,
                    },
                ],
            });

        Assert.True(created.Succeeded, $"{created.Outcome} / {created.Refusal}");

        WorkflowResult live = await Resolve<IWorkflowService>(provider)
            .SetStatusAsync(created.Workflow!.Workflow.Id, WorkflowStatus.Active);

        Assert.True(live.Succeeded, $"{live.Outcome} / {live.Refusal}");

        return created.Workflow.Workflow.Id;
    }

    private async Task<Guid> LevelAsync()
    {
        await using MoteeDbContext context = fixture.CreateContext(_tenantId);

        return await context.AccessLevels.Select(level => level.Id).FirstAsync();
    }

    private async Task ArchiveAsync(WorkflowTriggerEvent on)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        await seed.Workflows
            .Where(workflow => workflow.TriggerEvent == on)
            .ExecuteUpdateAsync(update => update.SetProperty(
                workflow => workflow.Status, WorkflowStatus.Archived));
    }

    private async Task<VacancyDto> VacancyAsync(
        ServiceProvider provider,
        Guid? hiringManagerId = null)
    {
        VacancyResult created = await Resolve<IVacancyService>(provider)
            .CreateAsync(new VacancyRequest
            {
                PositionTitle = "Backend Engineer",
                DepartmentId = _engineeringId,
                EmploymentType = EmploymentType.FullTime,
                Openings = 1,
                TargetStartDate = Today.AddMonths(2),
                HiringManagerId = hiringManagerId,
            });

        Assert.True(created.Succeeded, created.Outcome.ToString());

        return created.Vacancy!;
    }

    // A candidate taken all the way to a signed acceptance, which is the event
    // preboarding hangs on.
    private async Task<(Guid CandidateId, DateOnly Starts)> HiredCandidateAsync(
        ServiceProvider provider)
    {
        // Publishing insists on a hiring manager, which is the right insistence: a
        // preboarding run resolves "their manager" from the vacancy.
        Guid hiringManagerId = await HireAsync(provider, "Ada");

        VacancyDto vacancy = await VacancyAsync(provider, hiringManagerId);

        // The advert, which publishing also insists on. Written after creation, as the
        // edit screen does it.
        Assert.True((await Resolve<IVacancyService>(provider).UpdateAsync(
            vacancy.Id,
            new VacancyRequest
            {
                PositionTitle = vacancy.PositionTitle,
                DepartmentId = _engineeringId,
                EmploymentType = EmploymentType.FullTime,
                Openings = 1,
                TargetStartDate = vacancy.TargetStartDate,
                HiringManagerId = hiringManagerId,
                JobDescription = "Build and run the services behind the product.",
            })).Succeeded);

        Assert.True((await Resolve<IVacancyService>(provider).SubmitAsync(vacancy.Id)).Succeeded);

        VacancyResult published = await Resolve<IVacancyService>(provider)
            .PublishAsync(vacancy.Id);

        Assert.True(published.Succeeded, published.Outcome.ToString());

        ICandidateService candidates = Resolve<ICandidateService>(provider);

        CandidateResult applied = await candidates.CreateAsync(new CandidateRequest
        {
            VacancyId = vacancy.Id,
            FirstName = "Chidi",
            LastName = "Eze",
            Email = "chidi@example.com",
        });

        Assert.True(applied.Succeeded, applied.Outcome.ToString());

        Guid candidateId = applied.Candidate!.Id;

        CandidateResult offered = await candidates.SendOfferAsync(candidateId, new OfferRequest
        {
            Salary = 8_400_000m,
            Currency = "NGN",
            StartDate = vacancy.TargetStartDate,
        });

        Assert.True(offered.Succeeded, offered.Outcome.ToString());

        CandidateResult accepted = await candidates.RespondToOfferAsync(
            candidateId,
            offered.Candidate!.Offers[^1].Id,
            new OfferResponseRequest { Status = OfferStatus.Accepted });

        Assert.True(accepted.Succeeded, accepted.Outcome.ToString());

        return (candidateId, vacancy.TargetStartDate!.Value);
    }
}
