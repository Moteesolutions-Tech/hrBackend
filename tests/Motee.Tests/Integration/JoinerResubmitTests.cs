using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Approvals;
using Motee.Application.Auth;
using Motee.Application.Common;
using Motee.Application.Employees;
using Motee.Application.Onboarding;
using Motee.Application.Organisation;
using Motee.Domain.Approvals;
using Motee.Domain.Employees;
using Motee.Domain.Onboarding;
using Motee.Domain.Organisation;
using Motee.Domain.Workflows;
using Motee.Infrastructure.Persistence;

namespace Motee.Tests.Integration;

// The correction round trip, end to end.
//
// HR sends a pack back, the joiner fixes it and signs again — and the record stayed at
// InProgress for ever. The observer reopened the submission on a return and nothing
// anywhere closed it again: DeclareAsync wrote the declaration and stopped, and the only
// other route to Submitted was OnboardingService.SubmitAsync, reached from accepting an
// invitation that had already been consumed. So every gate but the submission passed and
// there was no way at all to pass that one. Onboarding could not be completed.
//
// Found on the hosted API, not by this suite: nothing here had ever walked a pack all
// the way round.
[Collection(PostgresCollection.Name)]
public class JoinerResubmitTests(PostgresFixture fixture)
{
    private static readonly DateOnly Today = new(2027, 3, 1);

    private Guid _tenantId;
    private Guid _departmentId;

    // The fault itself. Everything up to the second declaration already worked.
    [SkippableFact]
    public async Task ReDeclaringAReturnedPackHandsItBackIn()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid employeeId = await InviteAsync(provider, "bola");
        Guid recordId = await FillInAsync(provider, employeeId);

        Assert.True((await Resolve<IOnboardingService>(provider)
            .SubmitAsync(employeeId)).Succeeded);

        OnboardingDto submitted = await RecordAsync(provider, employeeId);
        Guid reviewId = submitted.Review!.Id;

        Assert.Equal(OnboardingSubmission.Submitted, submitted.Submission);

        // HR wants something changed.
        Assert.True((await Resolve<IApprovalService>(provider).DecideAsync(
            reviewId, ApprovalStepStatus.Returned, "Your tax declaration is blank."))
            .Succeeded);

        OnboardingDto returned = await RecordAsync(provider, employeeId);

        Assert.Equal(OnboardingSubmission.InProgress, returned.Submission);
        Assert.False(returned.Gates.PackSubmitted);

        // The declaration went back with it — a signature standing over edits made
        // afterwards is not a declaration anybody made.
        Assert.Null((await Resolve<IJoinerPackService>(provider).GetAsync(recordId))!.Declaration);

        // The joiner signs again, which is the whole of what they can do.
        JoinerPackResult declared = await Resolve<IJoinerPackService>(provider)
            .DeclareAsync(recordId, "Bola Okafor");

        Assert.True(declared.Succeeded, string.Join("; ", declared.Outstanding));
        Assert.Equal("Bola Okafor", declared.Pack!.Declaration!.SignedName);

        OnboardingDto after = await RecordAsync(provider, employeeId);

        Assert.Equal(OnboardingSubmission.Submitted, after.Submission);
        Assert.True(after.Gates.PackSubmitted);
        Assert.NotNull(after.SubmittedAt);
    }

    // And goes back to the same approvers. A fresh chain would ask a new set of people to
    // read work the first set asked for, and leave the returned one open for ever.
    [SkippableFact]
    public async Task AndDoesNotStartASecondReview()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid employeeId = await InviteAsync(provider, "bola");
        Guid recordId = await FillInAsync(provider, employeeId);

        await Resolve<IOnboardingService>(provider).SubmitAsync(employeeId);

        Guid reviewId = (await RecordAsync(provider, employeeId)).Review!.Id;

        await Resolve<IApprovalService>(provider).DecideAsync(
            reviewId, ApprovalStepStatus.Returned, "Fix the tax form.");

        await Resolve<IJoinerPackService>(provider).DeclareAsync(recordId, "Bola Okafor");

        Assert.Equal(reviewId, (await RecordAsync(provider, employeeId)).Review!.Id);

        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        Assert.Equal(
            1,
            await read.ApprovalInstances
                .CountAsync(instance => instance.SubjectId == recordId));
    }

    // Sending the chain round again is the joiner's other half of the same act, and the
    // two are independent: whichever order they arrive in, the record ends up submitted
    // with one chain waiting on HR.
    [SkippableFact]
    public async Task ResubmittingTheChainAndSigningAgainFitTogether()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid employeeId = await InviteAsync(provider, "bola");
        Guid recordId = await FillInAsync(provider, employeeId);

        await Resolve<IOnboardingService>(provider).SubmitAsync(employeeId);

        Guid reviewId = (await RecordAsync(provider, employeeId)).Review!.Id;

        await Resolve<IApprovalService>(provider).DecideAsync(
            reviewId, ApprovalStepStatus.Returned, "Fix the tax form.");

        Assert.True((await Resolve<IJoinerPackService>(provider)
            .DeclareAsync(recordId, "Bola Okafor")).Succeeded);

        ApprovalResult resubmitted = await Resolve<IApprovalService>(provider)
            .ResubmitAsync(reviewId);

        Assert.True(resubmitted.Succeeded, resubmitted.Outcome.ToString());
        Assert.Equal(ApprovalStatus.InProgress, resubmitted.Approval!.Status);

        OnboardingDto after = await RecordAsync(provider, employeeId);

        Assert.Equal(OnboardingSubmission.Submitted, after.Submission);
        Assert.True(after.Gates.PackSubmitted);
        Assert.False(after.Gates.ReviewApproved);
    }

    // The stuck state one step further on: the approver has already said yes, so the
    // observer fired completion while the submission gate was still open and nothing
    // retried it. Signing is the last thing, and it finishes the record itself.
    [SkippableFact]
    public async Task SigningLastCompletesTheRecordWithoutAnybodyPressingAnything()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();
        await DeactivateOnboardingWorkflowsAsync();

        Guid employeeId = await InviteAsync(provider, "bola");
        Guid recordId = await FillInAsync(provider, employeeId);

        await Resolve<IOnboardingService>(provider).SubmitAsync(employeeId);

        Guid reviewId = (await RecordAsync(provider, employeeId)).Review!.Id;

        await Resolve<IApprovalService>(provider).DecideAsync(
            reviewId, ApprovalStepStatus.Returned, "Fix the tax form.");

        Assert.True((await Resolve<IApprovalService>(provider).ResubmitAsync(reviewId)).Succeeded);

        await ApproveEverythingAsync(provider, employeeId);

        OnboardingDto approved = await RecordAsync(provider, employeeId);

        // Read first, because this is the state the fault left people in: reviewed,
        // nothing outstanding, and held open by a gate with no route to it.
        Assert.True(approved.Gates.ReviewApproved);
        Assert.True(approved.Gates.TasksDone);
        Assert.False(approved.Gates.PackSubmitted);
        Assert.NotEqual(OnboardingStage.Completed, approved.Stage);

        await Resolve<IJoinerPackService>(provider).DeclareAsync(recordId, "Bola Okafor");

        OnboardingDto after = await RecordAsync(provider, employeeId);

        Assert.True(after.Gates.AllPassed);
        Assert.Equal(OnboardingStage.Completed, after.Stage);
        Assert.NotNull(after.CompletedAt);
    }

    // The first declaration is a different act and must stay one. Accepting the
    // invitation is what commits the record and what starts the review, so marking the
    // submission here would make CanSubmit refuse that call and the pack would reach no
    // reviewer at all.
    [SkippableFact]
    public async Task TheFirstDeclarationLeavesHandingInToAccepting()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid employeeId = await InviteAsync(provider, "bola");
        Guid recordId = await FillInAsync(provider, employeeId);

        Assert.True((await Resolve<IJoinerPackService>(provider)
            .DeclareAsync(recordId, "Bola Okafor")).Succeeded);

        OnboardingDto signed = await RecordAsync(provider, employeeId);

        // Still NotStarted, because only saving a draft moves it to InProgress and this
        // joiner filled the form in without parking it. Either way nothing has been
        // handed in, and no review exists.
        Assert.Equal(OnboardingSubmission.NotStarted, signed.Submission);
        Assert.Null(signed.Review);

        // And the route that does commit it still works, review and all.
        OnboardingResult submitted = await Resolve<IOnboardingService>(provider)
            .SubmitAsync(employeeId);

        Assert.True(submitted.Succeeded, submitted.Outcome.ToString());

        OnboardingDto after = await RecordAsync(provider, employeeId);

        Assert.Equal(OnboardingSubmission.Submitted, after.Submission);
        Assert.NotNull(after.Review);
    }

    private async Task<ServiceProvider> ArrangeAsync()
    {
        await fixture.ResetAsync();

        // The UK, because a complete pack there is the tax declaration and nothing else.
        // Nigeria would need two guarantors and their ID scans to get past Incomplete,
        // which is four more calls and tests nothing this file is about.
        RegisterTenantResult registration = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Ada",
            LastName = "Okafor",
            Email = "ada@acme.com",
            CompanyName = "Acme Corporation",
            Password = "correct-horse",
            CountryCode = "GB",
        });

        Assert.True(registration.Succeeded, string.Join("; ", registration.Errors));

        _tenantId = registration.TenantId;

        ServiceProvider provider = fixture.BuildProvider();
        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;

        // The owner acts throughout, which is also who an invited joiner with no manager
        // resolves to as their approver — so the same session both returns the pack and
        // approves it, as a one-person company genuinely would.
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            registration.UserId.ToString();

        _departmentId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" }))
            .Department!.Id;

        return provider;
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    // The joiner's own route. Only this one gets a review, which is what the whole round
    // trip depends on.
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

    // Enough of the pack that declaring is not refused as incomplete. Declaring neither
    // tax form is a valid answer in the UK and completes that step.
    private static async Task<Guid> FillInAsync(ServiceProvider provider, Guid employeeId)
    {
        Guid recordId = (await Resolve<IOnboardingService>(provider)
            .EnsureAsync(employeeId)).Id;

        IJoinerPackService pack = Resolve<IJoinerPackService>(provider);

        Assert.True((await pack.AcceptPrivacyNoticeAsync(recordId)).Succeeded);

        Assert.True((await pack.SaveStarterTaxAsync(
            recordId, new StarterTaxRequest { Source = StarterTaxSource.None })).Succeeded);

        return recordId;
    }

    private static async Task<OnboardingDto> RecordAsync(
        ServiceProvider provider,
        Guid employeeId)
    {
        PagedResult<OnboardingDto> page = await Resolve<IOnboardingService>(provider)
            .ListAsync(new OnboardingQuery { PageSize = 50 });

        return page.Items.Single(record => record.EmployeeId == employeeId);
    }

    // Every step of the chain, decided. The acting user is the owner, which is also who
    // an invited joiner with no manager resolves to.
    private static async Task ApproveEverythingAsync(ServiceProvider provider, Guid employeeId)
    {
        for (int step = 0; step < 5; step++)
        {
            OnboardingDto record = await RecordAsync(provider, employeeId);

            if (record.Review is not ApprovalDto review
                || review.Status != ApprovalStatus.InProgress)
            {
                return;
            }

            ApprovalResult decided = await Resolve<IApprovalService>(provider)
                .DecideAsync(review.Id, ApprovalStepStatus.Approved, "Checked.");

            Assert.True(decided.Succeeded, decided.Outcome.ToString());
        }
    }

    // Registration seeds a standard onboarding workflow, so a joiner with nothing left to
    // do is a state that has to be arranged.
    private async Task DeactivateOnboardingWorkflowsAsync()
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        await seed.Workflows
            .Where(workflow => workflow.TriggerEvent == WorkflowTriggerEvent.OnboardingInitiated)
            .ExecuteUpdateAsync(update => update.SetProperty(
                workflow => workflow.Status, WorkflowStatus.Draft));
    }
}
