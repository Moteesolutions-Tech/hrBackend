using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Approvals;
using Motee.Domain.Approvals;
using Motee.Domain.Authorization;
using Motee.Domain.Common;
using Motee.Domain.Employees;
using Motee.Domain.Leave;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Identity;
using Motee.Infrastructure.Persistence;

namespace Motee.Tests.Integration;

// "If the approver is unavailable" — the per-step fallback, and the chain-level signature
// rules beside it.
//
// The chain builder has had these controls for some time and the server had nowhere to
// save them, so a company that configured "escalate to HR when the manager is on leave"
// got a request that sat in the manager's queue until they came back from Lagos.
//
// Unavailable means approved leave covering today. It is deliberately not "has left" or
// "has no account" — those are vacancies, and a required step already falls to the owner
// while an optional one is skipped.
[Collection(PostgresCollection.Name)]
public class ApprovalFallbackTests(PostgresFixture fixture)
{
    private Guid _tenantId;
    private Guid _managerId;
    private Guid _managerUserId;
    private Guid _bossId;
    private Guid _bossUserId;
    private Guid _coverId;
    private Guid _coverUserId;
    private Guid _subjectId;
    private Guid _subjectUserId;
    private Guid _leaveTypeId;

    private async Task<ServiceProvider> ArrangeAsync()
    {
        await fixture.ResetAsync();

        _tenantId = Guid.NewGuid();
        _managerId = Guid.NewGuid();
        _managerUserId = Guid.NewGuid();
        _bossId = Guid.NewGuid();
        _bossUserId = Guid.NewGuid();
        _coverId = Guid.NewGuid();
        _coverUserId = Guid.NewGuid();
        _subjectId = Guid.NewGuid();
        _subjectUserId = Guid.NewGuid();
        _leaveTypeId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext())
        {
            seed.Tenants.Add(new Tenant
            {
                Id = _tenantId,
                Name = "Acme",
                Slug = $"acme-{_tenantId:N}",
                CountryCode = CountryCode.Nigeria,
            });

            await seed.SaveChangesAsync();
        }

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            // Ziggy is nobody's report, so the walk up the hierarchy has somewhere to
            // stop; Ada reports to Ziggy and Ben reports to Ada.
            Add(seed, _bossId, _bossUserId, "Ziggy", manager: null);
            Add(seed, _managerId, _managerUserId, "Ada", manager: _bossId);
            Add(seed, _coverId, _coverUserId, "Cara", manager: _bossId);
            Add(seed, _subjectId, _subjectUserId, "Ben", manager: _managerId);

            seed.LeaveTypes.Add(new LeaveType
            {
                Id = _leaveTypeId,
                TenantId = _tenantId,
                Name = "Annual Leave",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });

            await seed.SaveChangesAsync();
        }

        ServiceProvider provider = fixture.BuildProvider();
        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;

        return provider;
    }

    private void Add(MoteeDbContext seed, Guid employeeId, Guid userId, string first, Guid? manager)
    {
        seed.Employees.Add(new Employee
        {
            Id = employeeId,
            TenantId = _tenantId,
            FirstName = first,
            LastName = "Okafor",
            Email = $"{first.ToLowerInvariant()}@acme.com",
            ManagerId = manager,
            Status = EmployeeStatus.Active,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

        seed.Users.Add(new ApplicationUser
        {
            Id = userId,
            FirstName = first,
            LastName = "Okafor",
            Email = $"{first.ToLowerInvariant()}@acme.com",
            NormalizedEmail = $"{first.ToUpperInvariant()}@ACME.COM",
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

    private static T As<T>(ServiceProvider provider, Guid userId) where T : notnull
    {
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId = userId.ToString();

        return provider.CreateScope().ServiceProvider.GetRequiredService<T>();
    }

    private static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow);

    // Written straight in rather than booked through the leave module: what the resolver
    // reads is an approved row covering today, and driving the whole request-and-approve
    // path to get one would be testing leave rather than this.
    private async Task AwayAsync(Guid employeeId, int from = -1, int to = 5)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.LeaveRequests.Add(new LeaveRequest
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            EmployeeId = employeeId,
            LeaveTypeId = _leaveTypeId,
            StartDate = Today.AddDays(from),
            EndDate = Today.AddDays(to),
            TotalDays = to - from + 1,
            LeaveYearStart = new DateOnly(Today.Year, 1, 1),
            Status = LeaveRequestStatus.Approved,
            SubmittedAt = DateTimeOffset.UtcNow,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();
    }

    private async Task<Guid> LevelAsync(ServiceProvider provider, Guid holderUserId)
    {
        Guid levelId = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.AccessLevels.Add(new AccessLevel
        {
            Id = levelId,
            TenantId = _tenantId,
            Name = "Finance",
            Kind = AccessLevelKind.Custom,
            Status = AccessLevelStatus.Active,
            Scope = DataScope.Everything,
            Permissions = [],
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

        seed.UserAccessLevels.Add(new UserAccessLevel
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            UserId = holderUserId,
            AccessLevelId = levelId,
            AssignedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();

        return levelId;
    }

    private async Task<ApprovalTemplateResult> TemplateAsync(
        ServiceProvider provider,
        UnavailableAction onUnavailable = UnavailableAction.Wait,
        Guid? fallbackRoleId = null,
        IReadOnlyList<EscalationRung>? escalation = null,
        SignatureRules? signatures = null,
        bool required = true) =>
        await provider.CreateScope().ServiceProvider
            .GetRequiredService<IApprovalTemplateService>()
            .CreateAsync(new ApprovalTemplateRequest
            {
                DocumentType = ApprovalDocumentTypes.LeaveRequest,
                Name = "Leave approval",
                IsDefault = true,
                Signatures = signatures ?? SignatureRules.None,
                Steps =
                [
                    new ApprovalTemplateStepRequest
                    {
                        Label = "Line manager approval",
                        Approver = ApproverResolver.LineManager,
                        Required = required,
                        OnUnavailable = onUnavailable,
                        FallbackRoleId = fallbackRoleId,
                        Escalation = escalation ?? [],
                    },
                ],
            });

    private async Task<Guid> ChainAsync(
        ServiceProvider provider,
        UnavailableAction onUnavailable = UnavailableAction.Wait,
        Guid? fallbackRoleId = null,
        IReadOnlyList<EscalationRung>? escalation = null,
        SignatureRules? signatures = null,
        bool required = true)
    {
        ApprovalTemplateResult created = await TemplateAsync(
            provider, onUnavailable, fallbackRoleId, escalation, signatures, required);

        Assert.True(created.Succeeded, created.Outcome.ToString());

        return created.Template!.Id;
    }

    private Task<ApprovalResult> StartAsync(
        ServiceProvider provider,
        Guid? signatureFileId = null) =>
        As<IApprovalService>(provider, _coverUserId).StartAsync(new StartApprovalRequest
        {
            DocumentType = ApprovalDocumentTypes.LeaveRequest,
            SubjectType = "LeaveRequest",
            SubjectId = Guid.NewGuid(),
            SubjectEmployeeId = _subjectId,
            SignatureFileId = signatureFileId,
        });

    // The default, and what every chain did before the rule existed. A company that has
    // said nothing keeps the behaviour it had.
    [SkippableFact]
    public async Task WaitingIsTheDefaultEvenWhenTheApproverIsAway()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();
        await ChainAsync(provider);
        await AwayAsync(_managerId);

        ApprovalStepDto step = Assert.Single((await StartAsync(provider)).Approval!.Steps);

        Assert.Equal(_managerId, step.ResolvedEmployeeId);
        Assert.Null(step.Delegation);
    }

    // And a manager at their desk keeps the step whatever the fallback says.
    [SkippableFact]
    public async Task AnApproverWhoIsAtWorkKeepsTheStep()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();
        await ChainAsync(provider, UnavailableAction.ReassignToManager);

        ApprovalStepDto step = Assert.Single((await StartAsync(provider)).Approval!.Steps);

        Assert.Equal(_managerId, step.ResolvedEmployeeId);
        Assert.Null(step.Delegation);
    }

    // Leave that ended yesterday is not being away today.
    [SkippableFact]
    public async Task NorDoesLeaveThatIsAlreadyOver()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();
        await ChainAsync(provider, UnavailableAction.ReassignToManager);
        await AwayAsync(_managerId, from: -10, to: -1);

        ApprovalStepDto step = Assert.Single((await StartAsync(provider)).Approval!.Steps);

        Assert.Equal(_managerId, step.ResolvedEmployeeId);
    }

    [SkippableFact]
    public async Task ReassignToManagerSendsItUpOneLevel()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();
        await ChainAsync(provider, UnavailableAction.ReassignToManager);
        await AwayAsync(_managerId);

        ApprovalStepDto step = Assert.Single((await StartAsync(provider)).Approval!.Steps);

        Assert.Equal(_bossId, step.ResolvedEmployeeId);
    }

    // The redirect has to explain itself afterwards, the same way a delegation does:
    // "approved by Ziggy" on a step whose rule says "line manager" reads as a bug.
    [SkippableFact]
    public async Task AndSaysWhoItWouldHaveGoneToAndWhy()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();
        await ChainAsync(provider, UnavailableAction.ReassignToManager);
        await AwayAsync(_managerId);

        ApprovalStepDto step = Assert.Single((await StartAsync(provider)).Approval!.Steps);

        Assert.NotNull(step.Delegation);
        Assert.Equal(_managerId, step.Delegation!.FromEmployeeId);
        Assert.Equal("Ada Okafor", step.Delegation.FromName);
        Assert.Equal("Ada Okafor is on leave.", step.Delegation.Reason);
        Assert.Equal(Today.AddDays(-1), step.Delegation.PeriodStart);
    }

    [SkippableFact]
    public async Task SkipPassesOverAStepWhoseApproverIsAway()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        // Optional, so the chain can settle on its own once the step is passed over. A
        // required step that skips is the next test.
        await ChainAsync(provider, UnavailableAction.Skip, required: false);
        await AwayAsync(_managerId);

        ApprovalResult started = await StartAsync(provider);

        // The chain's only step was passed over and none was required, so the whole thing
        // is skippable and settles at submission. That is the existing rule for a step
        // with nobody behind it, and being away is now one of the ways a step gets there.
        Assert.True(started.Succeeded, started.Outcome.ToString());
        Assert.Equal(ApprovalStatus.Approved, started.Approval!.Status);

        ApprovalStepDto step = Assert.Single(started.Approval.Steps);

        Assert.Equal(ApprovalStepStatus.Skipped, step.Status);
        Assert.Equal("Ada Okafor is on leave.", step.SkippedReason);
    }

    // Honoured even on a required step, which is the one place this differs from a
    // vacancy: a required step with nobody in the position falls to the owner, and a
    // required step the company told us to skip is skipped.
    [SkippableFact]
    public async Task AndIsHonouredOnARequiredStepToo()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();
        await ChainAsync(provider, UnavailableAction.Skip);
        await AwayAsync(_managerId);

        ApprovalResult started = await StartAsync(provider);

        Assert.Equal(ApprovalOutcome.Unstartable, started.Outcome);
        Assert.Equal("Ada Okafor is on leave.", started.Reason);
    }

    // "Auto-assign to HR" is this: HR is an access level here, not a special case.
    [SkippableFact]
    public async Task ReassignToRoleSendsItToAQueue()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid levelId = await LevelAsync(provider, _bossUserId);

        await ChainAsync(provider, UnavailableAction.ReassignToRole, fallbackRoleId: levelId);
        await AwayAsync(_managerId);

        ApprovalStepDto step = Assert.Single((await StartAsync(provider)).Approval!.Steps);

        Assert.Equal(levelId, step.ResolvedRoleId);
        Assert.Null(step.ResolvedEmployeeId);
    }

    // The ordered walk. Delegate is always tried first whatever the order says — a live
    // delegation redirects the step before anybody asks whether its owner is available —
    // so with none set, this lands on the manager's manager.
    [SkippableFact]
    public async Task EscalatingWalksTheOrderUntilSomebodyAnswers()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ChainAsync(
            provider,
            UnavailableAction.EscalateHierarchy,
            escalation: [EscalationRung.Delegate, EscalationRung.ManagersManager, EscalationRung.Hr]);

        await AwayAsync(_managerId);

        ApprovalStepDto step = Assert.Single((await StartAsync(provider)).Approval!.Steps);

        Assert.Equal(_bossId, step.ResolvedEmployeeId);
    }

    // A delegation is the company's own arrangement for this person being away, so it
    // beats anything configured on the step.
    [SkippableFact]
    public async Task ADelegationBeatsTheStepsFallback()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();
        await ChainAsync(provider, UnavailableAction.ReassignToManager);
        await AwayAsync(_managerId);

        Assert.True(
            (await As<IApprovalDelegationService>(provider, _managerUserId).CreateAsync(
                new ApprovalDelegationRequest
                {
                    DelegateEmployeeId = _coverId,
                    StartDate = Today,
                    EndDate = Today.AddDays(5),
                    Reason = "Annual leave",
                })).Succeeded);

        ApprovalStepDto step = Assert.Single((await StartAsync(provider)).Approval!.Steps);

        Assert.Equal(_coverId, step.ResolvedEmployeeId);
    }

    [SkippableFact]
    public async Task TheChainRemembersItsFallback()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid templateId = await ChainAsync(
            provider,
            UnavailableAction.EscalateHierarchy,
            escalation: [EscalationRung.ManagersManager, EscalationRung.Hr]);

        ApprovalTemplateDto? read = await provider.CreateScope().ServiceProvider
            .GetRequiredService<IApprovalTemplateService>()
            .GetAsync(templateId);

        ApprovalTemplateStepDto step = Assert.Single(read!.Steps);

        Assert.Equal(UnavailableAction.EscalateHierarchy, step.OnUnavailable);
        Assert.Equal(
            [EscalationRung.ManagersManager, EscalationRung.Hr],
            step.Escalation);
    }

    // A control somebody set that would do nothing is worse than one they did not set:
    // it reads as configured and behaves as Wait.
    [SkippableFact]
    public async Task AFallbackToARoleThatNamesNoneIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ApprovalTemplateResult created = await TemplateAsync(
            provider, UnavailableAction.ReassignToRole);

        Assert.Equal(ApprovalTemplateOutcome.RoleMissing, created.Outcome);
    }

    [SkippableFact]
    public async Task AndAnEscalationWithNoOrderIsRefusedToo()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ApprovalTemplateResult created = await TemplateAsync(
            provider, UnavailableAction.EscalateHierarchy);

        Assert.Equal(ApprovalTemplateOutcome.RoleMissing, created.Outcome);
    }

    // The submitter's declaration. A chain that asks for one refuses the request rather
    // than letting it through unsigned — at submission, which is the one moment the
    // person who can sign is still at the keyboard.
    [SkippableFact]
    public async Task AChainThatAsksTheSubmitterToSignRefusesAnUnsignedRequest()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ChainAsync(provider, signatures: new SignatureRules { SubmitterSigns = true });

        ApprovalResult started = await StartAsync(provider);

        Assert.Equal(ApprovalOutcome.SubmitterSignatureRequired, started.Outcome);
    }

    // And a chain that does not ask lets it through, which is every chain that existed
    // before the rule.
    [SkippableFact]
    public async Task ButAChainThatDoesNotAskLetsItThrough()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();
        await ChainAsync(provider);

        ApprovalDto started = (await StartAsync(provider)).Approval!;

        Assert.False(started.RequiresSubmitterSignature);
        Assert.Null(started.SubmitterSignatureFileId);
    }

    // "Every reviewer must sign" is the template-level way of saying what a step can say
    // one at a time, and it is folded onto each step at submission so the decision path
    // reads one flag rather than reconciling two.
    [SkippableFact]
    public async Task EveryReviewerMustSignReachesEachStep()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ChainAsync(provider, signatures: new SignatureRules { ReviewerSigns = true });

        ApprovalStepDto step = Assert.Single((await StartAsync(provider)).Approval!.Steps);

        Assert.True(step.RequiresSignature);
    }

    // The rules travel to the form that has to collect them, beside the attachment rules
    // and for the same reason: a declaration somebody is told about after their
    // submission was refused is a declaration they have to make twice.
    [SkippableFact]
    public async Task TheSignatureRulesAreOnTheTemplateItReadsBack()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid templateId = await ChainAsync(
            provider,
            signatures: new SignatureRules
            {
                SubmitterSigns = true,
                ReviewerSigns = true,
                PlaceOnDocument = true,
            });

        ApprovalTemplateDto? read = await provider.CreateScope().ServiceProvider
            .GetRequiredService<IApprovalTemplateService>()
            .GetAsync(templateId);

        Assert.True(read!.Signatures.SubmitterSigns);
        Assert.True(read.Signatures.ReviewerSigns);
        Assert.True(read.Signatures.PlaceOnDocument);
    }
}
