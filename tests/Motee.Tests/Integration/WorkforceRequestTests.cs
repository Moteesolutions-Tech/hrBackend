using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Approvals;
using Motee.Application.Auth;
using Motee.Application.Common;
using Motee.Application.Employees;
using Motee.Application.Headcount;
using Motee.Application.Organisation;
using Motee.Application.Recruitment;
using Motee.Application.Workforce;
using Motee.Domain.Approvals;
using Motee.Domain.Authorization;
using Motee.Domain.Identity;
using Motee.Domain.Employees;
using Motee.Domain.Headcount;
using Motee.Domain.Organisation;
using Motee.Domain.Recruitment;
using Motee.Domain.Workforce;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// Workforce requests, and the chain they complete.
//
// The last test here is the one this module was built for: a gap on the
// headcount plan, through a request, through the tenant's own approval
// chain, into a vacancy that the recruitment module can then run. Every link
// existed except the first, so the chain started at the vacancy and nobody
// could answer who authorised it.
//
// Written before the service.
[Collection(PostgresCollection.Name)]
public class WorkforceRequestTests(PostgresFixture fixture)
{
    private readonly MovableClock _clock = new(
        new DateTimeOffset(new DateOnly(2026, 11, 2).ToDateTime(new TimeOnly(8, 0)), TimeSpan.Zero));

    private Guid _tenantId;
    private Guid _engineeringId;

    private Guid _caraId;
    private Guid _bolaId;

    private Guid _caraUserId;
    private Guid _ownerUserId;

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
        _ownerUserId = registration.UserId;

        ServiceProvider provider = fixture.BuildProvider(
            services => services.AddSingleton<TimeProvider>(_clock));

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;

        _engineeringId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" }))
            .Department!.Id;

        // Cara manages Bola. Bola raises the requests; Cara is the line
        // manager the seeded chain resolves to.
        _caraId = await HireAsync(provider, "Cara");
        _bolaId = await HireAsync(provider, "Bola", managerId: _caraId);

        _caraUserId = await AccountAsync(_caraId, "cara");
        Guid bolaUserId = await AccountAsync(_bolaId, "bola");

        // The seeded headcount chain ends at whoever holds Payroll & Finance,
        // because a headcount request is a budget commitment. Cara wears that
        // hat too, so the chain has somebody to resolve its last step to.
        await HoldsFinanceAsync(_caraUserId);

        ActAs(provider, bolaUserId);

        return provider;
    }

    private async Task HoldsFinanceAsync(Guid userId)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        Guid financeLevelId = await seed.AccessLevels
            .Where(level => level.TemplateSlug == Roles.ToSlug(Role.Finance))
            .Select(level => level.Id)
            .FirstAsync();

        seed.UserAccessLevels.Add(new UserAccessLevel
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            UserId = userId,
            AccessLevelId = financeLevelId,
            AssignedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();
    }

    private async Task<Guid> HireAsync(
        ServiceProvider provider,
        string first,
        Guid? managerId = null) =>
        (await Resolve<IEmployeeService>(provider).CreateAsync(new EmployeeRequest
        {
            FirstName = first,
            LastName = "Okafor",
            Email = $"{first.ToLowerInvariant()}@acme.com",
            Phone = "08012345678",
            JobTitle = "Engineer",
            DepartmentId = _engineeringId,
            ManagerId = managerId,
            EmploymentType = EmploymentType.FullTime,
            Status = EmployeeStatus.Active,
            StartDate = new DateOnly(2024, 1, 10),
        })).Employee!.Id;

    private async Task<Guid> AccountAsync(Guid employeeId, string handle)
    {
        Guid userId = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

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

        // Ties this account to the company: ICurrentEmployee reads the membership.
        seed.TenantMemberships.Add(new Motee.Domain.Tenants.TenantMembership
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            TenantId = _tenantId,
            EmployeeId = employeeId,
            Status = Motee.Domain.Tenants.MembershipStatus.Active,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();

        return userId;
    }

    private static void ActAs(ServiceProvider provider, Guid userId) =>
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            userId.ToString();

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static IWorkforceRequestService Workforce(ServiceProvider provider) =>
        Resolve<IWorkforceRequestService>(provider);

    private WorkforceRequestRequest Asking(
        string position = "Backend engineer",
        int hires = 1,
        string? costCentre = "ENG-01",
        Guid? departmentId = null,
        string justification = "Two leavers and a roadmap we have committed to.") => new()
        {
            DepartmentId = departmentId ?? _engineeringId,
            Position = position,
            NumberOfHires = hires,
            Justification = justification,
            CostCentreCode = costCentre,
            BudgetEstimate = 120_000m,
            Currency = "NGN",
            Urgency = WorkforceUrgency.High,
            ExpectedStartDate = new DateOnly(2027, 1, 11),
        };

    private static async Task<WorkforceRequestDto> DraftAsync(
        ServiceProvider provider,
        WorkforceRequestRequest request)
    {
        WorkforceRequestResult result = await Workforce(provider).CreateAsync(request);

        Assert.True(result.Succeeded, result.Outcome.ToString());

        return result.Request!;
    }

    // Walks the seeded chain to approved by deciding every outstanding step as
    // whoever it resolved to. Written as a loop because the chain's length
    // depends on what the tenant has configured.
    private async Task ApproveChainAsync(ServiceProvider provider, Guid requestId)
    {
        for (int round = 0; round < 6; round++)
        {
            WorkforceRequestDto current = (await Workforce(provider).GetAsync(requestId))!;

            if (current.Status != WorkforceRequestStatus.PendingApproval)
            {
                return;
            }

            ApprovalDto chain = (await Resolve<IApprovalService>(provider)
                .GetAsync(current.ApprovalInstanceId!.Value, Viewer.Everything))!;

            ApprovalStepDto step = chain.CurrentStep
                ?? throw new InvalidOperationException("Nothing to decide.");

            // Act as whoever the step resolved to, which is what the engine
            // checks before accepting a decision. A positional step names a
            // person; a role step names a level, and anybody holding it can
            // decide.
            if (step.ResolvedEmployeeId is Guid approver)
            {
                ActAs(provider, await UserForAsync(approver));
            }
            else if (step.ResolvedRoleId is Guid roleId)
            {
                ActAs(provider, await UserHoldingAsync(roleId));
            }

            ApprovalResult decided = await Resolve<IApprovalService>(provider).DecideAsync(
                chain.Id, ApprovalStepStatus.Approved, "Agreed.");

            Assert.True(decided.Succeeded, decided.Outcome.ToString());
        }
    }

    private async Task<Guid> UserHoldingAsync(Guid accessLevelId)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        return await seed.UserAccessLevels
            .Where(assignment => assignment.AccessLevelId == accessLevelId)
            .Select(assignment => assignment.UserId)
            .FirstAsync();
    }

    private async Task<Guid> UserForAsync(Guid employeeId)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        return await seed.TenantMemberships
            .Where(membership => membership.EmployeeId == employeeId
                && membership.TenantId == _tenantId)
            .Select(membership => membership.UserId)
            .FirstAsync();
    }

    // ── drafting ────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task ANewRequestIsADraftWithNoReferenceYet()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        WorkforceRequestDto draft = await DraftAsync(provider, Asking());

        Assert.Equal(WorkforceRequestStatus.Draft, draft.Status);
        Assert.Null(draft.Reference);
        Assert.Null(draft.ApprovalInstanceId);
        Assert.Equal("Engineering", draft.DepartmentName);
        Assert.Equal("Bola Okafor", draft.RequestedByName);
    }

    [SkippableFact]
    public async Task ADraftIsEditedFreely()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        WorkforceRequestDto draft = await DraftAsync(provider, Asking());

        WorkforceRequestResult updated = await Workforce(provider).UpdateAsync(
            draft.Id, Asking(position: "Staff engineer", hires: 2));

        Assert.True(updated.Succeeded, updated.Outcome.ToString());
        Assert.Equal("Staff engineer", updated.Request!.Position);
        Assert.Equal(2, updated.Request.NumberOfHires);
    }

    [SkippableFact]
    public async Task ADraftIsDeleted()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        WorkforceRequestDto draft = await DraftAsync(provider, Asking());

        Assert.Equal(
            WorkforceRequestOutcome.Succeeded,
            await Workforce(provider).DeleteAsync(draft.Id));

        Assert.Null(await Workforce(provider).GetAsync(draft.Id));
    }

    [SkippableFact]
    public async Task ARequestForADepartmentThatDoesNotExistIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            WorkforceRequestOutcome.DepartmentNotFound,
            (await Workforce(provider).CreateAsync(
                Asking(departmentId: Guid.NewGuid()))).Outcome);
    }

    // ── submitting ──────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task SubmittingStartsTheTenantsOwnChainAndIssuesAReference()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        WorkforceRequestDto draft = await DraftAsync(provider, Asking());
        WorkforceRequestResult sent = await Workforce(provider).SubmitAsync(draft.Id);

        Assert.True(sent.Succeeded, sent.Outcome.ToString());
        Assert.Equal(WorkforceRequestStatus.PendingApproval, sent.Request!.Status);
        Assert.Equal("WFR-2026-00001", sent.Request.Reference);
        Assert.NotNull(sent.Request.ApprovalInstanceId);

        // The first step of the seeded chain is the line manager, so the
        // request can say who it is sitting with.
        Assert.Equal("Cara Okafor", sent.Request.WaitingOn);
    }

    [SkippableFact]
    public async Task ReferencesRunInSequence()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        WorkforceRequestDto first = await DraftAsync(provider, Asking());
        WorkforceRequestDto second = await DraftAsync(provider, Asking(position: "SRE"));

        Assert.Equal(
            "WFR-2026-00001", (await Workforce(provider).SubmitAsync(first.Id)).Request!.Reference);
        Assert.Equal(
            "WFR-2026-00002", (await Workforce(provider).SubmitAsync(second.Id)).Request!.Reference);
    }

    [SkippableFact]
    public async Task ARequestWithNothingToChargeIsNotSubmitted()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        WorkforceRequestDto draft = await DraftAsync(provider, Asking(costCentre: null));
        WorkforceRequestResult sent = await Workforce(provider).SubmitAsync(draft.Id);

        Assert.Equal(WorkforceRequestOutcome.Refused, sent.Outcome);
        Assert.Equal(WorkforceRefusal.CostCentreRequired, sent.Refusal);
    }

    [SkippableFact]
    public async Task ARequestWithNoCaseIsNotSubmitted()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        WorkforceRequestDto draft = await DraftAsync(provider, Asking(justification: "  "));

        Assert.Equal(
            WorkforceRefusal.JustificationRequired,
            (await Workforce(provider).SubmitAsync(draft.Id)).Refusal);
    }

    [SkippableFact]
    public async Task ARequestAlreadyWithApproversIsNotSubmittedTwice()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        WorkforceRequestDto draft = await DraftAsync(provider, Asking());
        await Workforce(provider).SubmitAsync(draft.Id);

        Assert.Equal(
            WorkforceRefusal.AlreadySubmitted,
            (await Workforce(provider).SubmitAsync(draft.Id)).Refusal);
    }

    // An approver reading a request that changes under them is approving
    // something nobody saw.
    [SkippableFact]
    public async Task ARequestWithApproversCannotBeEdited()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        WorkforceRequestDto draft = await DraftAsync(provider, Asking());
        await Workforce(provider).SubmitAsync(draft.Id);

        Assert.Equal(
            WorkforceRefusal.AlreadySubmitted,
            (await Workforce(provider).UpdateAsync(draft.Id, Asking(hires: 9))).Refusal);
    }

    // Once it has been in front of an approver it is part of the
    // authorisation record.
    [SkippableFact]
    public async Task ASubmittedRequestCannotBeDeleted()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        WorkforceRequestDto draft = await DraftAsync(provider, Asking());
        await Workforce(provider).SubmitAsync(draft.Id);

        Assert.Equal(
            WorkforceRequestOutcome.Refused,
            await Workforce(provider).DeleteAsync(draft.Id));
    }

    // The chain's first step asks for the line manager, and plenty of people have
    // none — anybody at the top of their own reporting line, and every employee of
    // a company on its first week. The request used to start, strand on that step,
    // and sit there undecidable by anyone including the person who raised it.
    //
    // The owner stands in now, so it goes to somebody who can actually clear it.
    [SkippableFact]
    public async Task ARequestFromSomebodyWithNoLineManagerGoesToTheOwner()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        // Bola raises it, with nobody above them.
        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            Employee bola = await seed.Employees.FirstAsync(row => row.Id == _bolaId);
            bola.ManagerId = null;
            await seed.SaveChangesAsync();
        }

        WorkforceRequestDto draft = await DraftAsync(provider, Asking());
        WorkforceRequestResult sent = await Workforce(provider).SubmitAsync(draft.Id);

        Assert.True(sent.Succeeded, $"{sent.Outcome}: {sent.Reason}");

        WorkforceRequestDto submitted = (await Workforce(provider).GetAsync(draft.Id))!;

        Assert.Equal(WorkforceRequestStatus.PendingApproval, submitted.Status);
        Assert.NotNull(submitted.ApprovalInstanceId);

        ApprovalDto chain = (await Resolve<IApprovalService>(provider)
            .GetAsync(submitted.ApprovalInstanceId!.Value, Viewer.Everything))!;

        // Waiting on the owner's account, and not reading as stuck.
        Assert.False(chain.IsBlocked);
        Assert.Equal(_ownerUserId, chain.CurrentStep!.ResolvedUserId);
    }

    // The refusal that remains: no route at all. Somebody deactivated the chain, so
    // there is nothing to route to and nothing to stand in on — refused at
    // submission, with the draft left exactly as it was.
    [SkippableFact]
    public async Task ARequestWithNoApprovalRouteIsRefusedRatherThanStranded()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            List<ApprovalTemplate> routes = await seed.ApprovalTemplates
                .Where(template =>
                    template.DocumentType == ApprovalDocumentTypes.WorkforceRequest)
                .ToListAsync();

            foreach (ApprovalTemplate route in routes)
            {
                route.IsActive = false;
            }

            await seed.SaveChangesAsync();
        }

        WorkforceRequestDto draft = await DraftAsync(provider, Asking());
        WorkforceRequestResult sent = await Workforce(provider).SubmitAsync(draft.Id);

        Assert.Equal(WorkforceRequestOutcome.CouldNotStartApproval, sent.Outcome);

        // Still a draft, with no reference burned and no chain behind it.
        WorkforceRequestDto after = (await Workforce(provider).GetAsync(draft.Id))!;

        Assert.Equal(WorkforceRequestStatus.Draft, after.Status);
        Assert.Null(after.Reference);
        Assert.Null(after.ApprovalInstanceId);
    }

    // ── the chain decides the status ────────────────────────────────────────

    [SkippableFact]
    public async Task ApprovingTheChainMakesTheRequestApproved()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        WorkforceRequestDto draft = await DraftAsync(provider, Asking());
        await Workforce(provider).SubmitAsync(draft.Id);

        await ApproveChainAsync(provider, draft.Id);

        WorkforceRequestDto approved = (await Workforce(provider).GetAsync(draft.Id))!;

        Assert.Equal(WorkforceRequestStatus.Approved, approved.Status);

        // Nothing is waiting any more, so nothing is named.
        Assert.Null(approved.WaitingOn);
    }

    [SkippableFact]
    public async Task RejectingTheChainMakesTheRequestRejected()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        WorkforceRequestDto draft = await DraftAsync(provider, Asking());
        WorkforceRequestDto sent = (await Workforce(provider).SubmitAsync(draft.Id)).Request!;

        ApprovalDto chain = (await Resolve<IApprovalService>(provider)
            .GetAsync(sent.ApprovalInstanceId!.Value, Viewer.Everything))!;

        ActAs(provider, _caraUserId);

        Assert.True((await Resolve<IApprovalService>(provider).DecideAsync(
            chain.Id, ApprovalStepStatus.Rejected, "No budget this quarter.")).Succeeded);

        Assert.Equal(
            WorkforceRequestStatus.Rejected,
            (await Workforce(provider).GetAsync(draft.Id))!.Status);
    }

    // A rejected request is the requester's again: they rework the case and
    // send it back, keeping the reference Finance already has.
    [SkippableFact]
    public async Task ARejectedRequestIsRewordedAndSentAgainKeepingItsReference()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        WorkforceRequestDto draft = await DraftAsync(provider, Asking());
        WorkforceRequestDto sent = (await Workforce(provider).SubmitAsync(draft.Id)).Request!;

        ApprovalDto chain = (await Resolve<IApprovalService>(provider)
            .GetAsync(sent.ApprovalInstanceId!.Value, Viewer.Everything))!;

        ActAs(provider, _caraUserId);
        await Resolve<IApprovalService>(provider).DecideAsync(
            chain.Id, ApprovalStepStatus.Rejected, "Make the case.");

        WorkforceRequestResult reworked = await Workforce(provider).UpdateAsync(
            draft.Id, Asking(justification: "Revenue is up 40% and support is drowning."));

        Assert.True(reworked.Succeeded, reworked.Outcome.ToString());

        WorkforceRequestResult again = await Workforce(provider).SubmitAsync(draft.Id);

        Assert.True(again.Succeeded, again.Outcome.ToString());
        Assert.Equal("WFR-2026-00001", again.Request!.Reference);
        Assert.Equal(WorkforceRequestStatus.PendingApproval, again.Request.Status);
    }

    // ── withdrawing ─────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task WithdrawingARequestTakesItsChainOutOfEverybodysQueue()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        WorkforceRequestDto draft = await DraftAsync(provider, Asking());
        WorkforceRequestDto sent = (await Workforce(provider).SubmitAsync(draft.Id)).Request!;

        WorkforceRequestResult withdrawn = await Workforce(provider).CancelAsync(
            draft.Id, "Reorganised the team instead.");

        Assert.True(withdrawn.Succeeded, withdrawn.Outcome.ToString());
        Assert.Equal(WorkforceRequestStatus.Cancelled, withdrawn.Request!.Status);

        ApprovalDto chain = (await Resolve<IApprovalService>(provider)
            .GetAsync(sent.ApprovalInstanceId!.Value, Viewer.Everything))!;

        Assert.Equal(ApprovalStatus.Cancelled, chain.Status);
    }

    [SkippableFact]
    public async Task WithdrawingNeedsAReason()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        WorkforceRequestDto draft = await DraftAsync(provider, Asking());

        Assert.Equal(
            WorkforceRequestOutcome.ReasonRequired,
            (await Workforce(provider).CancelAsync(draft.Id, " ")).Outcome);
    }

    // ── becoming a vacancy ──────────────────────────────────────────────────

    [SkippableFact]
    public async Task AnUnapprovedRequestDoesNotBecomeAVacancy()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        WorkforceRequestDto draft = await DraftAsync(provider, Asking());
        await Workforce(provider).SubmitAsync(draft.Id);

        Assert.Equal(
            WorkforceRefusal.NotApproved,
            (await Workforce(provider).ConvertToVacancyAsync(draft.Id)).Refusal);
    }

    [SkippableFact]
    public async Task ARequestOnlyBecomesAVacancyOnce()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        WorkforceRequestDto draft = await DraftAsync(provider, Asking());
        await Workforce(provider).SubmitAsync(draft.Id);
        await ApproveChainAsync(provider, draft.Id);

        Assert.True((await Workforce(provider).ConvertToVacancyAsync(draft.Id)).Succeeded);

        Assert.Equal(
            WorkforceRefusal.AlreadyConverted,
            (await Workforce(provider).ConvertToVacancyAsync(draft.Id)).Refusal);
    }

    // The test this module exists for: headcount gap → request → the
    // tenant's own approval chain → vacancy the recruitment module can run.
    [SkippableFact]
    public async Task AGapBecomesARequestBecomesAnApprovalBecomesAVacancy()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        // A gap: two people in Engineering, a target of four.
        await Resolve<IHeadcountService>(provider).SetTargetAsync(new HeadcountPlanRequest
        {
            DepartmentId = _engineeringId,
            Period = "Q4 2026",
            Target = 4,
        });

        HeadcountPlanRowDto gap = Assert.Single(
            (await Resolve<IHeadcountService>(provider).BoardAsync("Q4 2026")).Rows,
            row => row.DepartmentId == _engineeringId);

        Assert.Equal(-2, gap.Gap);

        // The gap report's own advice, with nothing raised against it yet.
        Assert.Equal("Create Workforce Request", gap.RecommendedAction);

        // So somebody raises one.
        WorkforceRequestDto draft = await DraftAsync(provider, Asking(hires: 2));
        await Workforce(provider).SubmitAsync(draft.Id);
        await ApproveChainAsync(provider, draft.Id);

        WorkforceRequestResult converted =
            await Workforce(provider).ConvertToVacancyAsync(draft.Id);

        Assert.True(converted.Succeeded, converted.Outcome.ToString());
        Assert.Equal(WorkforceRequestStatus.Converted, converted.Request!.Status);
        Assert.NotNull(converted.Request.VacancyId);

        // The vacancy is a real one, carrying what was authorised.
        VacancyDto vacancy = (await Resolve<IVacancyService>(provider)
            .GetAsync(converted.Request.VacancyId!.Value))!;

        Assert.Equal("Backend engineer", vacancy.PositionTitle);
        Assert.Equal(_engineeringId, vacancy.DepartmentId);
        Assert.Equal(2, vacancy.Openings);
        Assert.Equal(new DateOnly(2027, 1, 11), vacancy.TargetStartDate);
        Assert.Equal(_bolaId, vacancy.HiringManagerId);

        // And the headcount board now says hiring is under way rather than
        // telling somebody to raise a request that already exists.
        HeadcountPlanRowDto after = Assert.Single(
            (await Resolve<IHeadcountService>(provider).BoardAsync("Q4 2026")).Rows,
            row => row.DepartmentId == _engineeringId);

        Assert.Equal(RecruitmentPipelineStage.RequestRaised, after.RecruitmentStage);
    }

    // ── what the vacancy inherits ───────────────────────────────────────────
    //
    // The conversion used to carry the position, the department and the
    // openings and drop everything else, so the vacancy could not answer what
    // it had been authorised to spend or against which cost centre — the two
    // things the chain had actually decided.

    private async Task<VacancyDto> ApprovedVacancyAsync(
        ServiceProvider provider,
        WorkforceRequestRequest? asking = null,
        Guid? hiringManagerId = null)
    {
        WorkforceRequestDto draft = await DraftAsync(provider, asking ?? Asking());

        await Workforce(provider).SubmitAsync(draft.Id);
        await ApproveChainAsync(provider, draft.Id);

        WorkforceRequestResult converted =
            await Workforce(provider).ConvertToVacancyAsync(draft.Id, hiringManagerId);

        Assert.True(converted.Succeeded, converted.Outcome.ToString());

        return (await Resolve<IVacancyService>(provider)
            .GetAsync(converted.Request!.VacancyId!.Value))!;
    }

    [SkippableFact]
    public async Task TheVacancyCarriesWhatTheChainSignedOff()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid unitId = (await Resolve<IBusinessUnitService>(provider)
            .CreateAsync(new BusinessUnitRequest { Name = "Product", Code = "PRD" }))
            .BusinessUnit!.Id;

        VacancyDto vacancy = await ApprovedVacancyAsync(provider, Asking() with
        {
            Grade = "L5",
            BusinessUnitId = unitId,
            HiringReason = HiringReason.Replacement,
        });

        Assert.Equal(120_000m, vacancy.BudgetEstimate);
        Assert.Equal("NGN", vacancy.Currency);
        Assert.Equal("ENG-01", vacancy.CostCentreCode);
        Assert.Equal("L5", vacancy.Grade);
        Assert.Equal(unitId, vacancy.BusinessUnitId);
        Assert.Equal(HiringReason.Replacement, vacancy.HiringReason);
    }

    // The link back, so a vacancy can say which authorisation it came from
    // rather than leaving the request as the only end that knows.
    [SkippableFact]
    public async Task TheVacancyNamesTheRequestItCameFrom()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        WorkforceRequestDto draft = await DraftAsync(provider, Asking());

        await Workforce(provider).SubmitAsync(draft.Id);
        await ApproveChainAsync(provider, draft.Id);

        WorkforceRequestResult converted =
            await Workforce(provider).ConvertToVacancyAsync(draft.Id);

        VacancyDto vacancy = (await Resolve<IVacancyService>(provider)
            .GetAsync(converted.Request!.VacancyId!.Value))!;

        Assert.Equal(draft.Id, vacancy.WorkforceRequestId);
    }

    // The justification is the case for hiring somebody, not the advert. It
    // was being published to candidates as the description of the job.
    [SkippableFact]
    public async Task TheCaseForHiringIsAnInternalNoteAndNotTheAdvert()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        VacancyDto vacancy = await ApprovedVacancyAsync(provider);

        Assert.Equal("Two leavers and a roadmap we have committed to.", vacancy.InternalNote);
        Assert.Null(vacancy.JobDescription);
    }

    // ── authorised once ─────────────────────────────────────────────────────

    // A chain for job vacancies, asking the line manager. Absent by default,
    // which is why only the companies who had configured their approvals most
    // carefully ever hit the double sign-off.
    private static async Task VacancyChainAsync(ServiceProvider provider)
    {
        ApprovalTemplateResult created = await Resolve<IApprovalTemplateService>(provider)
            .CreateAsync(new ApprovalTemplateRequest
            {
                DocumentType = ApprovalDocumentTypes.JobRequisition,
                Name = "Role sign-off",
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

        Assert.True(created.Succeeded, created.Outcome.ToString());
    }

    [SkippableFact]
    public async Task AConvertedVacancyIsNotSentRoundTheSameApproversAgain()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await VacancyChainAsync(provider);

        VacancyDto vacancy = await ApprovedVacancyAsync(provider);

        VacancyResult submitted = await Resolve<IVacancyService>(provider)
            .SubmitAsync(vacancy.Id);

        Assert.True(submitted.Succeeded, submitted.Outcome.ToString());
        Assert.Equal(VacancyStatus.Approved, submitted.Vacancy!.Status);

        // No second chain was started, so nothing is sitting in anybody's queue
        // waiting to agree to a decision that has already been made.
        Assert.Null(submitted.Vacancy.ApprovalInstanceId);
    }

    // Without the exemption this is refused as unapproved — at exactly the
    // companies that have a chain configured.
    [SkippableFact]
    public async Task AConvertedVacancyIsAdvertisedWithoutASecondSignOff()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await VacancyChainAsync(provider);

        VacancyDto vacancy = await ApprovedVacancyAsync(provider);

        // HR writes the advert the conversion deliberately left empty.
        VacancyResult written = await Resolve<IVacancyService>(provider).UpdateAsync(
            vacancy.Id,
            Advertising(vacancy));

        Assert.True(written.Succeeded, written.Outcome.ToString());
        Assert.Equal(VacancyStatus.Draft, written.Vacancy!.Status);

        VacancyResult published = await Resolve<IVacancyService>(provider)
            .PublishAsync(vacancy.Id);

        Assert.True(published.Succeeded, published.Outcome.ToString());
        Assert.Equal(VacancyStatus.Open, published.Vacancy!.Status);
    }

    // Writing the advert must not quietly drop what Finance authorised: the
    // edit screen does not show the budget, so it posts the fields it knows.
    [SkippableFact]
    public async Task WritingTheAdvertDoesNotDiscardTheAuthorisedBudget()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        VacancyDto vacancy = await ApprovedVacancyAsync(provider);

        await Resolve<IVacancyService>(provider).UpdateAsync(vacancy.Id, Advertising(vacancy));

        VacancyDto after = (await Resolve<IVacancyService>(provider).GetAsync(vacancy.Id))!;

        Assert.Equal(120_000m, after.BudgetEstimate);
        Assert.Equal("ENG-01", after.CostCentreCode);
        Assert.Equal(vacancy.WorkforceRequestId, after.WorkforceRequestId);
    }

    // And must not let the figures be edited away either. The chain decided
    // them; an edit here would make the authorisation a formality.
    [SkippableFact]
    public async Task TheAuthorisedBudgetIsNotEditedOnTheVacancy()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        VacancyDto vacancy = await ApprovedVacancyAsync(provider);

        await Resolve<IVacancyService>(provider).UpdateAsync(
            vacancy.Id,
            Advertising(vacancy) with
            {
                BudgetEstimate = 900_000m,
                CostCentreCode = "SOMEBODY-ELSES",
            });

        VacancyDto after = (await Resolve<IVacancyService>(provider).GetAsync(vacancy.Id))!;

        Assert.Equal(120_000m, after.BudgetEstimate);
        Assert.Equal("ENG-01", after.CostCentreCode);
    }

    // A vacancy nobody authorised has no such record to protect, so its own
    // figures stay editable.
    [SkippableFact]
    public async Task AVacancyRaisedDirectlyKeepsItsFiguresEditable()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        VacancyRequest role = new()
        {
            PositionTitle = "Backend engineer",
            DepartmentId = _engineeringId,
            HiringManagerId = _bolaId,
            EmploymentType = EmploymentType.FullTime,
            Location = "Lagos",
            JobDescription = "Build and run the platform.",
            BudgetEstimate = 50_000m,
            CostCentreCode = "ENG-01",
        };

        VacancyResult created = await Resolve<IVacancyService>(provider).CreateAsync(role);

        Assert.True(created.Succeeded, created.Outcome.ToString());

        await Resolve<IVacancyService>(provider).UpdateAsync(
            created.Vacancy!.Id,
            role with { BudgetEstimate = 75_000m, CostCentreCode = "ENG-02" });

        VacancyDto after = (await Resolve<IVacancyService>(provider)
            .GetAsync(created.Vacancy.Id))!;

        Assert.Equal(75_000m, after.BudgetEstimate);
        Assert.Equal("ENG-02", after.CostCentreCode);
    }

    // What the edit screen posts: the advert, and the fields it can see.
    private static VacancyRequest Advertising(VacancyDto vacancy) => new()
    {
        PositionTitle = vacancy.PositionTitle,
        DepartmentId = vacancy.DepartmentId,
        HiringManagerId = vacancy.HiringManagerId,
        EmploymentType = vacancy.EmploymentType,
        Location = vacancy.Location,
        Openings = vacancy.Openings,
        TargetStartDate = vacancy.TargetStartDate,
        JobDescription = "Build and run the platform.",
    };

    // ── who runs the hiring ─────────────────────────────────────────────────
    //
    // It was always whoever raised the request, which made an administrator
    // raising headcount on another team's behalf the hiring manager for it.

    [SkippableFact]
    public async Task TheHiringManagerIsTheDepartmentsHeadWhenThereIsOne()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await Resolve<IDepartmentService>(provider).UpdateAsync(
            _engineeringId,
            new DepartmentRequest { Name = "Engineering", Code = "ENG", HeadEmployeeId = _caraId });

        VacancyDto vacancy = await ApprovedVacancyAsync(provider);

        Assert.Equal(_caraId, vacancy.HiringManagerId);
    }

    [SkippableFact]
    public async Task TheHiringManagerIsNamedAtConversionWhenItIsSomebodyElse()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await Resolve<IDepartmentService>(provider).UpdateAsync(
            _engineeringId,
            new DepartmentRequest { Name = "Engineering", Code = "ENG", HeadEmployeeId = _caraId });

        VacancyDto vacancy = await ApprovedVacancyAsync(provider, hiringManagerId: _bolaId);

        Assert.Equal(_bolaId, vacancy.HiringManagerId);
    }

    // ── the queue ───────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task TheQueueNarrowsByStatusEvenThoughStatusIsDerived()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        WorkforceRequestDto pending = await DraftAsync(provider, Asking());
        await Workforce(provider).SubmitAsync(pending.Id);

        await DraftAsync(provider, Asking(position: "SRE"));

        PagedResult<WorkforceRequestDto> waiting = await Workforce(provider).ListAsync(
            new WorkforceRequestQuery { Status = WorkforceRequestStatus.PendingApproval });

        Assert.Equal(pending.Id, Assert.Single(waiting.Items).Id);

        PagedResult<WorkforceRequestDto> drafts = await Workforce(provider).ListAsync(
            new WorkforceRequestQuery { Status = WorkforceRequestStatus.Draft });

        Assert.Equal("SRE", Assert.Single(drafts.Items).Position);
    }

    [SkippableFact]
    public async Task TheQueueSearchesByPositionAndReference()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        WorkforceRequestDto draft = await DraftAsync(provider, Asking(position: "Data engineer"));
        await Workforce(provider).SubmitAsync(draft.Id);
        await DraftAsync(provider, Asking(position: "Recruiter"));

        Assert.Equal(
            "Data engineer",
            Assert.Single((await Workforce(provider).ListAsync(
                new WorkforceRequestQuery { Search = "data" })).Items).Position);

        Assert.Equal(
            "Data engineer",
            Assert.Single((await Workforce(provider).ListAsync(
                new WorkforceRequestQuery { Search = "WFR-2026-00001" })).Items).Position);
    }

    [SkippableFact]
    public async Task TheQueueNarrowsToOneDepartment()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid sales = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Sales", Code = "SAL" }))
            .Department!.Id;

        await DraftAsync(provider, Asking());
        await DraftAsync(provider, Asking(position: "AE", departmentId: sales));

        Assert.Equal(
            "AE",
            Assert.Single((await Workforce(provider).ListAsync(
                new WorkforceRequestQuery { DepartmentId = sales })).Items).Position);
    }
}
