using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Approvals;
using Motee.Application.Auth;
using Motee.Application.Common;
using Motee.Application.Employees;
using Motee.Application.Onboarding;
using Motee.Application.Organisation;
using Motee.Application.Workflows;
using Motee.Domain.Approvals;
using Motee.Domain.Audit;
using Motee.Domain.Employees;
using Motee.Domain.Onboarding;
using Motee.Domain.Organisation;
using Motee.Domain.Workflows;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// Onboarding finishes when three things are true, and finishes itself.
//
// Completion used to ask two questions and ignore the third: submission and review, with
// nothing at all about the work. A joiner could be signed off with their IT account
// unopened and their right-to-work check never done, because the checklist lived in
// another table and nobody joined the two. And it was manual — somebody had to notice,
// open the record and press a button, so a joiner who had finished everything stayed on
// the pipeline until a human swept it.
//
// Written before the gates.
[Collection(PostgresCollection.Name)]
public class OnboardingGatesTests(PostgresFixture fixture)
{
    private static readonly DateOnly Today = new(2027, 3, 1);

    private readonly MovableClock _clock = new(
        new DateTimeOffset(Today.ToDateTime(new TimeOnly(9, 0)), TimeSpan.Zero));

    private Guid _tenantId;
    private Guid _departmentId;

    // The acceptance criterion. Nobody presses anything.
    [SkippableFact]
    public async Task SettlingTheLastRequiredTaskCompletesTheOnboarding()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();
        await WorkflowAsync(provider);

        Guid employeeId = await HireAsync(provider, "ada");

        OnboardingDto pack = await PackAsync(provider, employeeId);

        // HR entered this record, so the pack and the review are passed from the start
        // and the checklist is the whole of what is left.
        Assert.True(pack.Gates.PackSubmitted);
        Assert.True(pack.Gates.ReviewApproved);
        Assert.False(pack.Gates.TasksDone);
        Assert.Equal(OnboardingStage.PreBoarding, pack.Stage);

        RunDto run = await RunAsync(provider, pack.RunId!.Value);

        foreach (RunTaskDto task in run.Tasks)
        {
            RunResult done = await Resolve<IWorkflowRunService>(provider)
                .SubmitTaskAsync(run.Run.Id, task.Id, null);

            Assert.True(done.Succeeded, $"{done.Outcome} / {done.Refusal}");
        }

        OnboardingDto after = await PackAsync(provider, employeeId);

        Assert.Equal(OnboardingStage.Completed, after.Stage);
        Assert.NotNull(after.CompletedAt);
        Assert.True(after.Gates.AllPassed);
        Assert.Null(after.ClosedEarlyReason);
        Assert.Equal(WaitingOnKind.None, after.WaitingOn!.Kind);
    }

    // Only the required ones hold it open. A welcome lunch is worth tracking and is not
    // worth keeping somebody's onboarding open for.
    [SkippableFact]
    public async Task WorkNobodyCalledRequiredDoesNotHoldItOpen()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();
        await WorkflowAsync(provider, extraPriority: WorkflowTaskPriority.Normal);

        Guid employeeId = await HireAsync(provider, "ada");
        OnboardingDto pack = await PackAsync(provider, employeeId);
        RunDto run = await RunAsync(provider, pack.RunId!.Value);

        // Two tasks, one of them required.
        Assert.Equal(2, run.Tasks.Count);
        Assert.Equal(1, pack.RequiredTasksOutstanding);

        RunTaskDto required = run.Tasks.Single(task =>
            task.Priority == WorkflowTaskPriority.Critical);

        Assert.True((await Resolve<IWorkflowRunService>(provider)
            .SubmitTaskAsync(run.Run.Id, required.Id, null)).Succeeded);

        OnboardingDto after = await PackAsync(provider, employeeId);

        Assert.Equal(OnboardingStage.Completed, after.Stage);

        // And the optional one is still open, which is the honest state: it was never a
        // gate, and closing the record does not pretend it was done.
        Assert.Equal(2, after.TasksTotal);
        Assert.Equal(1, after.TasksDone);
    }

    // A pack the joiner handed in with no chain behind it is one nobody has read. That
    // used to count as approved.
    [SkippableFact]
    public async Task APackNobodyCouldReviewCannotComplete()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid employeeId = await InviteAsync(provider, "bola");
        await DeactivateOnboardingTemplatesAsync();

        OnboardingResult submitted = await Resolve<IOnboardingService>(provider)
            .SubmitAsync(employeeId);

        // The submission stands; it is the review that did not begin.
        Assert.Equal(OnboardingOutcome.ReviewUnstartable, submitted.Outcome);

        OnboardingDto pack = await PackAsync(provider, employeeId);

        Assert.True(pack.Gates.PackSubmitted);
        Assert.False(pack.Gates.ReviewApproved);
        Assert.NotNull(pack.ReviewUnavailableReason);
        Assert.Equal(WaitingOnKind.Reviewer, pack.WaitingOn!.Kind);

        OnboardingResult refused = await Resolve<IOnboardingService>(provider)
            .CompleteAsync(pack.Id);

        Assert.Equal(OnboardingOutcome.ReviewIncomplete, refused.Outcome);
        Assert.NotEqual(OnboardingStage.Completed, (await PackAsync(provider, employeeId)).Stage);
    }

    // Sending a pack back has to reopen it. The observer said it did and did nothing:
    // the record stayed Submitted, CanSubmit refused it, and the only route to the form
    // was the one-time invitation link that accepting had already consumed - so the
    // joiner got a 409 and could do nothing but ring HR.
    [SkippableFact]
    public async Task ReturningAPackPutsItBackInTheJoinersHands()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid employeeId = await InviteAsync(provider, "bola");

        OnboardingResult submitted = await Resolve<IOnboardingService>(provider)
            .SubmitAsync(employeeId);

        Assert.True(submitted.Succeeded, submitted.Outcome.ToString());

        OnboardingDto pack = await PackAsync(provider, employeeId);

        Assert.Equal(OnboardingSubmission.Submitted, pack.Submission);

        ApprovalResult returned = await Resolve<IApprovalService>(provider)
            .DecideAsync(
                pack.Review!.Id, ApprovalStepStatus.Returned, "Your passport scan is cut off.");

        Assert.True(returned.Succeeded, returned.Outcome.ToString());

        OnboardingDto after = await PackAsync(provider, employeeId);

        Assert.Equal(OnboardingSubmission.InProgress, after.Submission);

        // And it can be sent in again, which is the whole point.
        Assert.True(
            (await Resolve<IOnboardingService>(provider).SubmitAsync(employeeId)).Succeeded);
    }

    // A rejection is a decision not to take somebody on, not a request for corrections.
    // Reopening the form there would invite them to fill it in again.
    [SkippableFact]
    public async Task ButRejectingOneDoesNot()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid employeeId = await InviteAsync(provider, "bola");

        await Resolve<IOnboardingService>(provider).SubmitAsync(employeeId);

        OnboardingDto pack = await PackAsync(provider, employeeId);

        await Resolve<IApprovalService>(provider).DecideAsync(
            pack.Review!.Id, ApprovalStepStatus.Rejected, "Offer withdrawn.");

        Assert.Equal(
            OnboardingSubmission.Submitted,
            (await PackAsync(provider, employeeId)).Submission);
    }

    // And closing early is the way out of it, with the reason recorded.
    [SkippableFact]
    public async Task ClosingEarlyFinishesItAndSaysWhy()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid employeeId = await InviteAsync(provider, "bola");
        await DeactivateOnboardingTemplatesAsync();
        await Resolve<IOnboardingService>(provider).SubmitAsync(employeeId);

        OnboardingDto pack = await PackAsync(provider, employeeId);

        OnboardingResult closed = await Resolve<IOnboardingService>(provider)
            .CloseAsync(pack.Id, "No approval route is configured yet.");

        Assert.True(closed.Succeeded, closed.Outcome.ToString());
        Assert.Equal(OnboardingStage.Completed, closed.Record!.Stage);
        Assert.Equal("No approval route is configured yet.", closed.Record.ClosedEarlyReason);
        Assert.NotNull(closed.Record.CompletedAt);

        // Named in the trail, which is the difference between this and an ordinary
        // completion afterwards.
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        AuditEntry entry = await read.AuditEntries
            .AsNoTracking()
            .SingleAsync(row => row.EntityId == pack.Id && row.Action == AuditAction.Approve);

        Assert.Equal("onboarding", entry.Module);
        Assert.Contains("closed early", entry.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("No approval route", entry.Description, StringComparison.Ordinal);
    }

    [SkippableFact]
    public async Task ClosingEarlyWithNothingSaidIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid employeeId = await HireAsync(provider, "ada");
        OnboardingDto pack = await PackAsync(provider, employeeId);

        Assert.Equal(
            OnboardingOutcome.ReasonRequired,
            (await Resolve<IOnboardingService>(provider).CloseAsync(pack.Id, "   ")).Outcome);
    }

    // What the pipeline column prints, for each kind of blocker, from one list call.
    [SkippableFact]
    public async Task TheListSaysWhoEachRecordIsWaitingOn()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();
        await WorkflowAsync(provider);

        // One waiting on its own joiner, one waiting on work.
        Guid invited = await InviteAsync(provider, "bola");
        Guid entered = await HireAsync(provider, "ada");

        PagedResult<OnboardingDto> page = await Resolve<IOnboardingService>(provider)
            .ListAsync(new OnboardingQuery { PageSize = 50 });

        OnboardingDto joiner = page.Items.Single(record => record.EmployeeId == invited);
        OnboardingDto work = page.Items.Single(record => record.EmployeeId == entered);

        Assert.Equal(WaitingOnKind.Joiner, joiner.WaitingOn!.Kind);
        Assert.Contains("Bola Okafor", joiner.WaitingOn.Label, StringComparison.Ordinal);
        Assert.Equal(invited, joiner.WaitingOn.EmployeeId);

        Assert.Equal(WaitingOnKind.Task, work.WaitingOn!.Kind);
        Assert.Contains("Open their IT account", work.WaitingOn.Label, StringComparison.Ordinal);
        Assert.Equal("Engineering Onboarding", work.WorkflowTitle);
        Assert.NotNull(work.RunId);
    }

    // The records that will not finish on their own, which is a different list from the
    // joiners who are late.
    [SkippableFact]
    public async Task NeedsAttentionFindsWhatWillNotFinishOnItsOwn()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        // No workflow at all for this one, so it has no checklist and says so.
        await DeactivateOnboardingWorkflowsAsync();

        Guid stranded = await HireAsync(provider, "ada");

        // And one with a review nobody could start.
        Guid unreviewable = await InviteAsync(provider, "bola");
        await DeactivateOnboardingTemplatesAsync();
        await Resolve<IOnboardingService>(provider).SubmitAsync(unreviewable);

        PagedResult<OnboardingDto> flagged = await Resolve<IOnboardingService>(provider)
            .ListAsync(new OnboardingQuery { NeedsAttention = true, PageSize = 50 });

        Assert.Equal(
            new[] { stranded, unreviewable }.Order(),
            flagged.Items.Select(record => record.EmployeeId).Order());

        // The unfiltered list still shows everybody.
        Assert.Equal(
            2,
            (await Resolve<IOnboardingService>(provider)
                .ListAsync(new OnboardingQuery { PageSize = 50 })).TotalItems);
    }

    // Approving the chain is the last gate for an invited joiner with no checklist, and
    // the approver's click is the only one there should be.
    [SkippableFact]
    public async Task ApprovingThePackReviewCompletesItWhenNothingElseIsOpen()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        // A new company is seeded with a standard onboarding checklist, and this test is
        // about the record with nothing else in its way.
        await DeactivateOnboardingWorkflowsAsync();

        Guid employeeId = await InviteAsync(provider, "bola");

        OnboardingResult submitted = await Resolve<IOnboardingService>(provider)
            .SubmitAsync(employeeId);

        Assert.True(submitted.Succeeded, submitted.Outcome.ToString());

        OnboardingDto pack = await PackAsync(provider, employeeId);

        Assert.False(pack.Gates.ReviewApproved);
        Assert.Equal(WaitingOnKind.Reviewer, pack.WaitingOn!.Kind);
        Assert.NotNull(pack.Review);

        await ApproveEverythingAsync(provider, employeeId);

        OnboardingDto after = await PackAsync(provider, employeeId);

        Assert.Equal(ApprovalStatus.Approved, after.Review!.Status);
        Assert.True(after.Gates.ReviewApproved, after.Gates.ToString());
        Assert.Equal(OnboardingStage.Completed, after.Stage);
        Assert.True(after.Gates.AllPassed);
    }

    // ── arrangement ─────────────────────────────────────────────────────────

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

        return provider;
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    // HR typing somebody in: pack and review both passed from the start.
    private async Task<Guid> HireAsync(ServiceProvider provider, string handle)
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
                StartDate = Today.AddDays(7),
            });

        Assert.True(hired.Succeeded, hired.Outcome.ToString());

        return hired.Employee!.Id;
    }

    // The joiner's own route: they fill the pack in, and somebody reviews it.
    private async Task<Guid> InviteAsync(ServiceProvider provider, string handle)
    {
        InviteResult invited = await Resolve<IEmployeeInvitationService>(provider)
            .InviteAsync(new InviteRequest
            {
                FirstName = char.ToUpperInvariant(handle[0]) + handle[1..],
                LastName = "Okafor",
                Email = $"{handle}@acme.com",
                JobTitle = "Engineer",
                DepartmentId = _departmentId,
                EmploymentType = EmploymentType.FullTime,
                StartDate = Today.AddDays(7),
            });

        Assert.True(invited.Succeeded, invited.Outcome.ToString());

        return invited.Employee!.Id;
    }

    private static async Task<OnboardingDto> PackAsync(
        ServiceProvider provider,
        Guid employeeId)
    {
        PagedResult<OnboardingDto> page = await Resolve<IOnboardingService>(provider)
            .ListAsync(new OnboardingQuery { PageSize = 50 });

        return page.Items.Single(record => record.EmployeeId == employeeId);
    }

    private static async Task<RunDto> RunAsync(ServiceProvider provider, Guid runId) =>
        (await Resolve<IWorkflowRunService>(provider).GetAsync(runId))!;

    // Every step of the chain, decided. One approval rather than a loop would leave a
    // two-step chain unfinished and the test asserting the wrong thing.
    //
    // The acting user is the owner, which is also who an invited joiner with no manager
    // resolves to — the stand-in.
    private static async Task ApproveEverythingAsync(ServiceProvider provider, Guid employeeId)
    {
        for (int step = 0; step < 5; step++)
        {
            OnboardingDto pack = await PackAsync(provider, employeeId);

            if (pack.Review is not ApprovalDto review
                || review.Status != ApprovalStatus.InProgress)
            {
                return;
            }

            ApprovalResult decided = await Resolve<IApprovalService>(provider)
                .DecideAsync(review.Id, ApprovalStepStatus.Approved, "Checked.");

            Assert.True(decided.Succeeded, decided.Outcome.ToString());
        }
    }

    // A company workflow with one required task, so the checklist gate has something in
    // it. Critical rather than Normal: required is read from the priority, which is the
    // rule the builder and the joiner's own screen already use.
    private async Task WorkflowAsync(
        ServiceProvider provider,
        WorkflowTaskPriority? extraPriority = null)
    {
        List<WorkflowTaskRequest> tasks =
        [
            new WorkflowTaskRequest
            {
                Title = "Open their IT account",
                AssigneeKind = AssigneeKind.AccessLevel,
                AssigneeAccessLevelId = await LevelAsync(),
                DueDayOffset = 1,
                Priority = WorkflowTaskPriority.Critical,
            },
        ];

        if (extraPriority is WorkflowTaskPriority optional)
        {
            tasks.Add(new WorkflowTaskRequest
            {
                Title = "Welcome lunch",
                AssigneeKind = AssigneeKind.AccessLevel,
                AssigneeAccessLevelId = await LevelAsync(),
                DueDayOffset = 5,
                Priority = optional,
            });
        }

        WorkflowResult created = await Resolve<IWorkflowService>(provider)
            .CreateAsync(new WorkflowRequest
            {
                Title = "Engineering Onboarding",
                TriggerMode = WorkflowTriggerMode.Automatic,
                ScheduleKind = ScheduleKind.Relative,
                TriggerEvent = WorkflowTriggerEvent.OnboardingInitiated,
                OffsetValue = 0,
                OffsetUnit = ScheduleOffsetUnit.Days,
                ScopeKind = WorkflowScopeKind.All,
                Tasks = tasks,
            });

        Assert.True(created.Succeeded, $"{created.Outcome} / {created.Refusal}");

        WorkflowResult live = await Resolve<IWorkflowService>(provider)
            .SetStatusAsync(created.Workflow!.Workflow.Id, WorkflowStatus.Active);

        Assert.True(live.Succeeded, $"{live.Outcome} / {live.Refusal}");
    }

    private async Task<Guid> LevelAsync()
    {
        await using MoteeDbContext context = fixture.CreateContext(_tenantId);

        return await context.AccessLevels.Select(level => level.Id).FirstAsync();
    }

    // Leaves the company with no route to review a joiner's pack, which is the state a
    // company that has not configured approvals is in.
    private async Task DeactivateOnboardingTemplatesAsync()
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        await seed.ApprovalTemplates
            .Where(template => template.DocumentType == ApprovalDocumentTypes.Onboarding)
            .ExecuteUpdateAsync(update => update.SetProperty(
                template => template.IsActive, false));
    }

    // And no checklist either. Registration seeds a standard onboarding workflow, so a
    // company with nothing for a joiner to do is a state that has to be arranged.
    private async Task DeactivateOnboardingWorkflowsAsync()
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        await seed.Workflows
            .Where(workflow => workflow.TriggerEvent == WorkflowTriggerEvent.OnboardingInitiated)
            .ExecuteUpdateAsync(update => update.SetProperty(
                workflow => workflow.Status, WorkflowStatus.Draft));
    }
}
