using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Approvals;
using Motee.Application.Auth;
using Motee.Application.Employees;
using Motee.Application.Organisation;
using Motee.Application.Recruitment;
using Motee.Domain.Approvals;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Domain.Organisation;
using Motee.Domain.Recruitment;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// The second approval: signing off the role before the vacancy is advertised.
//
// PendingApproval has been on the status enum since the recruitment module shipped.
// HireTrackerService, DashboardService and HeadcountService all branch on it. Nothing
// has ever set it — so three services have been asking a question about a state no
// vacancy could reach, and the stage the status exists for had no way to happen.
//
// PublishAsync already refuses anything that is not Draft or Approved, which is half the
// gate. What was missing is the half that reaches PendingApproval, and the rule that
// stops the gate being skipped by never submitting at all.
//
// Modelled on leave throughout, including both of its edge cases: a company with no
// chain configured is not a company where hiring is impossible, and a chain that exists
// but cannot run leaves the draft alone rather than half-submitted.
//
// Written before the gate.
[Collection(PostgresCollection.Name)]
public class VacancyApprovalGateTests(PostgresFixture fixture)
{
    private static readonly DateOnly Today = new(2026, 6, 15);

    private readonly MovableClock _clock = new(
        new DateTimeOffset(Today.ToDateTime(new TimeOnly(9, 0)), TimeSpan.Zero));

    private Guid _tenantId;
    private Guid _departmentId;
    private Guid _managerId;
    private Guid _approverId;
    private Guid _approverUserId;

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

        ServiceProvider provider = fixture.BuildProvider(
            services => services.AddSingleton<TimeProvider>(_clock));

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;

        _departmentId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" }))
            .Department!.Id;

        _approverId = await HireAsync(provider, "Cara", "cara@acme.com");
        _managerId = await HireAsync(provider, "Bola", "bola@acme.com", managerId: _approverId);

        _approverUserId = await AccountAsync(_approverId);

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

    private async Task<Guid> AccountAsync(Guid employeeId)
    {
        Guid userId = Guid.NewGuid();

        await using Motee.Infrastructure.Persistence.MoteeDbContext seed =
            fixture.CreateContext(_tenantId);

        seed.Users.Add(new Motee.Infrastructure.Identity.ApplicationUser
        {
            Id = userId,
            FirstName = "Cara",
            LastName = "Okafor",
            Email = "cara-login@acme.com",
            NormalizedEmail = "CARA-LOGIN@ACME.COM",
            EmailConfirmed = true,
            CreatedAt = DateTimeOffset.UtcNow,
        });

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

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static IVacancyService Vacancies(ServiceProvider provider) =>
        Resolve<IVacancyService>(provider);

    // A chain for job vacancies, asking the line manager. Absent by default, which is
    // the state most of these start in.
    private static async Task ChainAsync(ServiceProvider provider)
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

    private VacancyRequest Role() => new()
    {
        PositionTitle = "Senior Engineer",
        DepartmentId = _departmentId,
        HiringManagerId = _managerId,
        EmploymentType = EmploymentType.FullTime,
        Location = "Lagos",
        JobDescription = "Build and run the platform.",
    };

    private async Task<Guid> DraftAsync(ServiceProvider provider)
    {
        VacancyResult created = await Vacancies(provider).CreateAsync(Role());

        Assert.True(created.Succeeded, created.Outcome.ToString());
        Assert.Equal(VacancyStatus.Draft, created.Vacancy!.Status);

        return created.Vacancy.Id;
    }

    // ── reaching the state nothing could reach ──────────────────────────────

    [SkippableFact]
    public async Task SubmittingADraftPutsItWithApprovers()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ChainAsync(provider);

        Guid id = await DraftAsync(provider);

        VacancyResult submitted = await Vacancies(provider).SubmitAsync(id);

        Assert.True(submitted.Succeeded, submitted.Outcome.ToString());
        Assert.Equal(VacancyStatus.PendingApproval, submitted.Vacancy!.Status);

        // The chain it is waiting on, so a screen does not have to search for it.
        Assert.NotNull(submitted.Vacancy.ApprovalInstanceId);
    }

    // A vacancy waiting on approval is not advertisable. This half of the gate was
    // already built — PublishAsync refuses anything but Draft or Approved — and had no
    // way of being reached.
    [SkippableFact]
    public async Task AVacancyWaitingOnApprovalCannotBePublished()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ChainAsync(provider);

        Guid id = await DraftAsync(provider);

        Assert.True((await Vacancies(provider).SubmitAsync(id)).Succeeded);

        VacancyResult refused = await Vacancies(provider).PublishAsync(id);

        Assert.Equal(VacancyOutcome.NotInThatState, refused.Outcome);
    }

    // The rule that stops the gate being skipped: with a chain configured, a draft has
    // to go through it. Without this, publishing straight from Draft bypasses the whole
    // thing by never submitting.
    [SkippableFact]
    public async Task WithAChainConfiguredADraftCannotBePublishedUnsubmitted()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ChainAsync(provider);

        Guid id = await DraftAsync(provider);

        VacancyResult refused = await Vacancies(provider).PublishAsync(id);

        Assert.Equal(VacancyOutcome.NotApproved, refused.Outcome);
    }

    [SkippableFact]
    public async Task ApprovingTheChainMakesItPublishable()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ChainAsync(provider);

        Guid id = await DraftAsync(provider);

        VacancyResult submitted = await Vacancies(provider).SubmitAsync(id);

        Assert.True(submitted.Succeeded, submitted.Outcome.ToString());

        await DecideAsync(provider, submitted.Vacancy!.ApprovalInstanceId!.Value,
            ApprovalStepStatus.Approved);

        VacancyDto? approved = await Vacancies(provider).GetAsync(id);

        Assert.Equal(VacancyStatus.Approved, approved!.Status);

        VacancyResult published = await Vacancies(provider).PublishAsync(id);

        Assert.True(published.Succeeded, published.Outcome.ToString());
        Assert.Equal(VacancyStatus.Open, published.Vacancy!.Status);
    }

    // Refused goes back to Draft rather than to a dead end: the point of a refusal here
    // is that somebody rewrites the role and tries again.
    [SkippableFact]
    public async Task ARefusedRoleGoesBackToTheDraftingStage()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ChainAsync(provider);

        Guid id = await DraftAsync(provider);

        VacancyResult submitted = await Vacancies(provider).SubmitAsync(id);

        await DecideAsync(provider, submitted.Vacancy!.ApprovalInstanceId!.Value,
            ApprovalStepStatus.Rejected);

        VacancyDto? refused = await Vacancies(provider).GetAsync(id);

        Assert.Equal(VacancyStatus.Draft, refused!.Status);
    }

    // ── the company that configured nothing ─────────────────────────────────

    // The leave precedent: a company with no chain is not a company where hiring is
    // impossible. Submitting approves it outright rather than parking it in a queue
    // nobody owns.
    [SkippableFact]
    public async Task WithNoChainSubmittingApprovesItOutright()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await DraftAsync(provider);

        VacancyResult submitted = await Vacancies(provider).SubmitAsync(id);

        Assert.True(submitted.Succeeded, submitted.Outcome.ToString());
        Assert.Equal(VacancyStatus.Approved, submitted.Vacancy!.Status);
        Assert.Null(submitted.Vacancy.ApprovalInstanceId);
    }

    // And the behaviour every existing tenant relies on: with no chain, a draft is still
    // publishable without submitting at all. Every vacancy ever published on this
    // product took this path.
    [SkippableFact]
    public async Task WithNoChainADraftIsStillPublishableDirectly()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await DraftAsync(provider);

        VacancyResult published = await Vacancies(provider).PublishAsync(id);

        Assert.True(published.Succeeded, published.Outcome.ToString());
        Assert.Equal(VacancyStatus.Open, published.Vacancy!.Status);
    }

    // ── submitting the wrong thing ──────────────────────────────────────────

    [SkippableFact]
    public async Task OnlyADraftCanBeSubmitted()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ChainAsync(provider);

        Guid id = await DraftAsync(provider);

        Assert.True((await Vacancies(provider).SubmitAsync(id)).Succeeded);

        // Already with approvers.
        Assert.Equal(
            VacancyOutcome.NotInThatState,
            (await Vacancies(provider).SubmitAsync(id)).Outcome);
    }

    [SkippableFact]
    public async Task SubmittingSomethingThatIsNotThereIsNotFound()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            VacancyOutcome.NotFound,
            (await Vacancies(provider).SubmitAsync(Guid.NewGuid())).Outcome);
    }

    private async Task DecideAsync(
        ServiceProvider provider,
        Guid instanceId,
        ApprovalStepStatus decision)
    {
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            _approverUserId.ToString();

        ApprovalResult decided = await Resolve<IApprovalService>(provider)
            .DecideAsync(instanceId, decision, decision == ApprovalStepStatus.Rejected
                ? "The band is wrong for this level."
                : null);

        Assert.True(decided.Succeeded, $"{decided.Outcome} / {decided.Reason}");
    }
}
