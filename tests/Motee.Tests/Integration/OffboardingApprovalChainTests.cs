using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Approvals;
using Motee.Application.Auth;
using Motee.Application.Employees;
using Motee.Application.Offboarding;
using Motee.Application.Organisation;
using Motee.Domain.Approvals;
using Motee.Domain.Employees;
using Motee.Domain.Offboarding;
using Motee.Domain.Organisation;
using Motee.Infrastructure.Persistence;

namespace Motee.Tests.Integration;

// The chain that decides an exit.
//
// offboarding_clearance has been a document type since the approval engine shipped, and
// the workflows screen has offered a chain for it the whole time. Nothing ever started
// one: an exit was approved by a single HR click, so the chain a company configured was a
// screen full of settings that nothing read.
//
// Modelled on sickness rather than on salary, deliberately. A company with no chain is not
// a company where nobody can resign — the single approval stays, because a resignation has
// already happened and refusing to record it helps nobody.
//
// Written before the chain.
[Collection(PostgresCollection.Name)]
public class OffboardingApprovalChainTests(PostgresFixture fixture)
{
    private Guid _tenantId;
    private Guid _departmentId;
    private Guid _managerId;
    private Guid _leaverId;
    private Guid _managerUserId;

    private async Task<ServiceProvider> ArrangeAsync()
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

        ServiceProvider provider = fixture.BuildProvider();
        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;

        _departmentId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" }))
            .Department!.Id;

        _managerId = await HireAsync(provider, "Cara", "cara@acme.com");
        _leaverId = await HireAsync(provider, "Bola", "bola@acme.com", managerId: _managerId);

        _managerUserId = await AccountAsync(provider, _managerId);

        return provider;
    }

    private async Task<Guid> HireAsync(
        ServiceProvider provider,
        string first,
        string email,
        Guid? managerId = null) =>
        (await Resolve<IEmployeeService>(provider).CreateAsync(new EmployeeRequest
        {
            FirstName = first,
            LastName = "Okafor",
            Email = email,
            Phone = "08012345678",
            JobTitle = "Engineer",
            DepartmentId = _departmentId,
            ManagerId = managerId,
            EmploymentType = EmploymentType.FullTime,
            Status = EmployeeStatus.Active,
        })).Employee!.Id;

    private async Task<Guid> AccountAsync(ServiceProvider provider, Guid employeeId)
    {
        Guid userId = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.Users.Add(new Infrastructure.Identity.ApplicationUser
        {
            Id = userId,
            FirstName = "Cara",
            LastName = "Okafor",
            Email = $"cara-{userId:N}@acme.com",
            NormalizedEmail = $"CARA-{userId:N}@ACME.COM",
            EmailConfirmed = true,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        seed.TenantMemberships.Add(new Domain.Tenants.TenantMembership
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            TenantId = _tenantId,
            EmployeeId = employeeId,
            Status = Domain.Tenants.MembershipStatus.Active,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();

        return userId;
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static IOffboardingService Exits(ServiceProvider provider) =>
        Resolve<IOffboardingService>(provider);

    // Registration seeds a two-step chain, and its second step waits on whoever holds the
    // HR Admin level — which in a company this young is nobody, so the chain would block
    // before it finished. Rewritten here to the one step these tests are about, which is
    // also what a real company does with a seeded default: edit it.
    private static async Task<Guid> ChainOfOneAsync(ServiceProvider provider)
    {
        IApprovalTemplateService templates = Resolve<IApprovalTemplateService>(provider);

        ApprovalTemplateDto seeded =
            (await templates.ListAsync(ApprovalDocumentTypes.OffboardingClearance)).Single();

        ApprovalTemplateResult updated = await templates.UpdateAsync(
            seeded.Id,
            new ApprovalTemplateRequest
            {
                DocumentType = ApprovalDocumentTypes.OffboardingClearance,
                Name = "Exit sign-off",
                IsDefault = true,
                Steps =
                [
                    new ApprovalTemplateStepRequest
                    {
                        Label = "Line manager",
                        Approver = ApproverResolver.LineManager,
                        Required = true,
                    },
                ],
            });

        Assert.True(updated.Succeeded, updated.Outcome.ToString());

        return seeded.Id;
    }

    // The company that configured nothing. Deleting the seeded default is the only way to
    // produce it on a tenant registered today, and it is the state every company that
    // registered before the chain existed is in until the backfill runs.
    private static async Task NoChainAsync(ServiceProvider provider)
    {
        IApprovalTemplateService templates = Resolve<IApprovalTemplateService>(provider);

        ApprovalTemplateDto seeded =
            (await templates.ListAsync(ApprovalDocumentTypes.OffboardingClearance)).Single();

        Assert.Equal(
            ApprovalTemplateOutcome.Succeeded, await templates.DeleteAsync(seeded.Id));
    }

    private Task<OffboardingResult> InitiateAsync(ServiceProvider provider) =>
        Exits(provider).InitiateAsync(new InitiateOffboardingRequest
        {
            EmployeeId = _leaverId,
            ExitReason = ExitReason.Resignation,
            LastWorkingDate = new DateOnly(2026, 9, 30),
            Notes = "Moving abroad",
        });

    private async Task DecideAsync(
        ServiceProvider provider,
        Guid instanceId,
        ApprovalStepStatus decision,
        string? note = null)
    {
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            _managerUserId.ToString();

        ApprovalResult decided = await Resolve<IApprovalService>(provider)
            .DecideAsync(instanceId, decision, note);

        Assert.True(decided.Succeeded, $"{decided.Outcome} / {decided.Reason}");
    }

    private async Task<int> ExitRunsAsync(Guid recordId)
    {
        await using MoteeDbContext context = fixture.CreateContext(_tenantId);

        return await context.WorkflowRuns
            .CountAsync(run => run.SubjectId == recordId);
    }

    private async Task<ApprovalStatus?> ChainStatusAsync(Guid instanceId)
    {
        await using MoteeDbContext context = fixture.CreateContext(_tenantId);

        return await context.ApprovalInstances
            .Where(instance => instance.Id == instanceId)
            .Select(instance => (ApprovalStatus?)instance.Status)
            .FirstOrDefaultAsync();
    }

    // ── the chain that nothing started ──────────────────────────────────────

    [SkippableFact]
    public async Task RecordingAnExitStartsTheCompanysChain()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ChainOfOneAsync(provider);

        OffboardingResult created = await InitiateAsync(provider);

        Assert.True(created.Succeeded, created.Outcome.ToString());

        // Pending while the chain runs: recording a resignation is not deciding it.
        Assert.Equal(OffboardingStatus.Pending, created.Record!.Status);

        // Both on the record, so a screen can show the steps and hide the direct buttons
        // without a second call per row.
        Assert.NotNull(created.Record.ApprovalInstanceId);
        Assert.Equal(ApprovalStatus.InProgress, created.Record.ApprovalStatus);
    }

    // One click past a chain the company deliberately built is the same as not having
    // built it — and it was how somebody approved an exit they had raised themselves.
    [SkippableTheory]
    [InlineData(OffboardingAction.Approve)]
    [InlineData(OffboardingAction.Disapprove)]
    public async Task WhileAChainIsRunningTheExitCannotBeDecidedDirectly(
        OffboardingAction action)
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ChainOfOneAsync(provider);

        Guid id = (await InitiateAsync(provider)).Record!.Id;

        OffboardingResult refused = await Exits(provider)
            .ApplyAsync(id, action, "Because I say so.");

        Assert.Equal(OffboardingOutcome.AwaitingApproval, refused.Outcome);
    }

    // The refusal above is only half of it. AvailableActions exists so the client never
    // keeps its own copy of the rules, and a list still offering Approve on a row the
    // service refuses is exactly the enabled-then-refused button it was written to stop.
    [SkippableFact]
    public async Task AnExitWithAChainRunningOffersNeitherDecision()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ChainOfOneAsync(provider);

        OffboardingDto created = (await InitiateAsync(provider)).Record!;

        Assert.DoesNotContain(OffboardingAction.Approve, created.AvailableActions);
        Assert.DoesNotContain(OffboardingAction.Disapprove, created.AvailableActions);

        // Withdrawing is still the module's own work and stays on offer.
        Assert.Contains(OffboardingAction.Reactivate, created.AvailableActions);

        // And the same on the list, which is where the buttons actually are.
        OffboardingListItemDto row = (await Exits(provider)
            .ListAsync(new OffboardingQuery())).Items.Single();

        Assert.Equal(created.ApprovalInstanceId, row.ApprovalInstanceId);
        Assert.Equal(ApprovalStatus.InProgress, row.ApprovalStatus);
        Assert.DoesNotContain(OffboardingAction.Approve, row.AvailableActions);
    }

    // With no chain the decision is the module's, so both buttons stay.
    [SkippableFact]
    public async Task WithNoChainTheExitStillOffersBothDecisions()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await NoChainAsync(provider);

        OffboardingDto created = (await InitiateAsync(provider)).Record!;

        Assert.Contains(OffboardingAction.Approve, created.AvailableActions);
        Assert.Contains(OffboardingAction.Disapprove, created.AvailableActions);
    }

    // The decision arriving through the chain has to leave the same state the direct
    // button leaves, or a company with a chain gets an exit nobody can finish.
    [SkippableFact]
    public async Task TheChainApprovingApprovesTheExit()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ChainOfOneAsync(provider);

        OffboardingDto created = (await InitiateAsync(provider)).Record!;

        await DecideAsync(
            provider, created.ApprovalInstanceId!.Value, ApprovalStepStatus.Approved);

        OffboardingDto? approved = await Exits(provider).GetAsync(created.Id);

        Assert.Equal(OffboardingStatus.Approved, approved!.Status);
        Assert.Equal(ApprovalStatus.Approved, approved.ApprovalStatus);

        // Who actually answered, not whoever was making the request that settled it.
        Assert.Equal(_managerUserId, approved.DecidedByUserId);
        Assert.NotNull(approved.DecidedAt);
    }

    // The leaver is entitled to know why, and the words are the approver's own rather
    // than anything invented here.
    [SkippableFact]
    public async Task TheChainRefusingDisapprovesTheExitWithTheApproversReason()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ChainOfOneAsync(provider);

        OffboardingDto created = (await InitiateAsync(provider)).Record!;

        await DecideAsync(
            provider,
            created.ApprovalInstanceId!.Value,
            ApprovalStepStatus.Rejected,
            "Notice period has not been served.");

        OffboardingDto? refused = await Exits(provider).GetAsync(created.Id);

        Assert.Equal(OffboardingStatus.Disapproved, refused!.Status);
        Assert.Equal("Notice period has not been served.", refused.DecisionReason);
    }

    // Withdrawing notice while the line manager still has it in their queue would leave
    // somebody deciding an exit that is no longer happening, and a decision arriving
    // afterwards would reopen a closed matter.
    [SkippableFact]
    public async Task WithdrawingAnExitCancelsTheChain()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ChainOfOneAsync(provider);

        OffboardingDto created = (await InitiateAsync(provider)).Record!;
        Guid instanceId = created.ApprovalInstanceId!.Value;

        Assert.True((await Exits(provider)
            .ApplyAsync(created.Id, OffboardingAction.Reactivate)).Succeeded);

        Assert.Equal(ApprovalStatus.Cancelled, await ChainStatusAsync(instanceId));

        // And the link goes, or the direct buttons stay refused for ever against a chain
        // nobody is deciding.
        OffboardingDto? withdrawn = await Exits(provider).GetAsync(created.Id);

        Assert.Null(withdrawn!.ApprovalInstanceId);
    }

    [SkippableFact]
    public async Task DeletingAnExitCancelsTheChain()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ChainOfOneAsync(provider);

        OffboardingDto created = (await InitiateAsync(provider)).Record!;
        Guid instanceId = created.ApprovalInstanceId!.Value;

        Assert.Equal(
            OffboardingOutcome.Succeeded, await Exits(provider).DeleteAsync(created.Id));

        Assert.Equal(ApprovalStatus.Cancelled, await ChainStatusAsync(instanceId));
    }

    // ── when the exit work begins ───────────────────────────────────────────

    // The workflow used to fire the moment a resignation was recorded, which left a trail
    // of clearance tasks behind every exit that was later refused or withdrawn — for
    // somebody who was staying.
    [SkippableFact]
    public async Task NoExitWorkStartsWhileTheChainIsStillDeciding()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ChainOfOneAsync(provider);

        OffboardingDto created = (await InitiateAsync(provider)).Record!;

        Assert.Equal(0, await ExitRunsAsync(created.Id));

        await DecideAsync(
            provider, created.ApprovalInstanceId!.Value, ApprovalStepStatus.Approved);

        Assert.Equal(1, await ExitRunsAsync(created.Id));
    }

    // A refused exit leaves nothing behind at all.
    [SkippableFact]
    public async Task ARefusedExitStartsNoWork()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ChainOfOneAsync(provider);

        OffboardingDto created = (await InitiateAsync(provider)).Record!;

        await DecideAsync(
            provider,
            created.ApprovalInstanceId!.Value,
            ApprovalStepStatus.Rejected,
            "Notice period has not been served.");

        Assert.Equal(0, await ExitRunsAsync(created.Id));
    }

    // ── the company that configured nothing ─────────────────────────────────

    // The single approval the module has always had. Deliberately not the salary rule,
    // which refuses the change outright: a resignation has already happened, and a
    // company that never built a chain must still be able to record one.
    [SkippableFact]
    public async Task WithNoChainTheExitKeepsItsSingleApproval()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await NoChainAsync(provider);

        OffboardingDto created = (await InitiateAsync(provider)).Record!;

        Assert.Null(created.ApprovalInstanceId);
        Assert.Null(created.ApprovalStatus);

        OffboardingResult approved = await Exits(provider)
            .ApplyAsync(created.Id, OffboardingAction.Approve);

        Assert.True(approved.Succeeded, approved.Outcome.ToString());
        Assert.Equal(OffboardingStatus.Approved, approved.Record!.Status);
    }

    // The same move of the workflow, on the route that has no chain: both ways of
    // deciding an exit have to leave the same state behind.
    [SkippableFact]
    public async Task WithNoChainTheExitWorkStartsOnTheSingleApproval()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await NoChainAsync(provider);

        OffboardingDto created = (await InitiateAsync(provider)).Record!;

        Assert.Equal(0, await ExitRunsAsync(created.Id));

        Assert.True((await Exits(provider)
            .ApplyAsync(created.Id, OffboardingAction.Approve)).Succeeded);

        Assert.Equal(1, await ExitRunsAsync(created.Id));
    }

    // ── what registration gives a new company ───────────────────────────────

    // Line manager, then HR Admin. Optional first, because a leaver who reports to nobody
    // is ordinary and a required step would leave their exit waiting on a person who does
    // not exist while their last day arrives anyway.
    [SkippableFact]
    public async Task ANewCompanyStartsWithAnExitChain()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ApprovalTemplateDto seeded = (await Resolve<IApprovalTemplateService>(provider)
            .ListAsync(ApprovalDocumentTypes.OffboardingClearance)).Single();

        Assert.True(seeded.IsDefault);
        Assert.True(seeded.IsActive);
        Assert.Equal(2, seeded.Steps.Count);

        Assert.Equal(ApproverResolver.LineManager, seeded.Steps[0].Approver);
        Assert.False(seeded.Steps[0].Required);

        Assert.Equal(ApproverResolver.Role, seeded.Steps[1].Approver);
        Assert.True(seeded.Steps[1].Required);
        Assert.NotNull(seeded.Steps[1].RoleId);
    }
}
