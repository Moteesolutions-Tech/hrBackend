using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Checklists;
using Motee.Application.Common;
using Motee.Application.Employees;
using Motee.Application.Organisation;
using Motee.Application.Relations;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Domain.Organisation;
using Motee.Domain.Relations;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// The five by-employee routes that took an id from the URL and narrowed nothing.
//
// A permission is not a scope. Holding employee.grievances says the caller may read
// grievances; it does not say whose. These five asked only the first question, so a
// manager posted to Lagos could read a London employee's grievance file, and with
// checklist Edit could tick off somebody else's onboarding — by putting their id in the
// URL. Ids are not secrets: they travel in links, logs and other endpoints' responses.
//
// Out of reach answers as not found rather than forbidden, matching how a restricted
// case already answers: that a case or a record exists about somebody is itself the
// part worth keeping back.
//
// The other half is here on purpose. Narrowing these routes must not take away an
// employee's access to their own record, which is what a Self scope reaching exactly
// one person is for. That is a test rather than a comment, because it is the thing a
// later tightening would break first.
//
// Written before the service.
[Collection(PostgresCollection.Name)]
public class EmployeeRecordReachTests(PostgresFixture fixture)
{
    private readonly MovableClock _clock = new(
        new DateTimeOffset(2026, 6, 15, 9, 0, 0, TimeSpan.Zero));

    private Guid _tenantId;
    private Guid _departmentId;

    // Two sites, so a branch-scoped caller has somewhere to not reach.
    private Guid _lagosId;
    private Guid _londonId;

    // Ada manages Lagos. Bola is posted there with her; Chidi is in London.
    private Guid _adaId;
    private Guid _bolaId;
    private Guid _chidiId;
    private Guid _adaUserId;

    // What Ada's access level resolves to: the one site she is posted to.
    private Viewer Lagos => Viewer.Of(DataScope.Branches(_lagosId), _adaId);

    // ── grievances and disciplinaries ───────────────────────────────────────

    [SkippableFact]
    public async Task ASiteScopedCallerReadsAGrievanceOnTheirOwnSite()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await RaiseAsync(provider, _bolaId, CaseComplaintType.Grievance);

        PagedResult<CaseRowDto>? rows = await Cases(provider)
            .ForEmployeeAsync(Lagos, _bolaId, Grievances());

        Assert.NotNull(rows);
        Assert.Equal(_bolaId, Assert.Single(rows.Items).SubjectEmployeeId);
    }

    // The defect, stated as plainly as it can be: Chidi is in London and Ada is not.
    [SkippableFact]
    public async Task ASiteScopedCallerCannotReadAGrievanceOnAnotherSite()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await RaiseAsync(provider, _chidiId, CaseComplaintType.Grievance);

        Assert.Null(await Cases(provider).ForEmployeeAsync(Lagos, _chidiId, Grievances()));
    }

    // Null rather than an empty page. An empty list says "this person has no
    // grievances", which is itself an answer about them, and a wrong one.
    [SkippableFact]
    public async Task OutOfReachIsNotTheSameAsNothingOnFile()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        PagedResult<CaseRowDto>? clean = await Cases(provider)
            .ForEmployeeAsync(Lagos, _bolaId, Grievances());

        Assert.NotNull(clean);
        Assert.Empty(clean.Items);

        Assert.Null(await Cases(provider).ForEmployeeAsync(Lagos, _chidiId, Grievances()));
    }

    [SkippableFact]
    public async Task ASiteScopedCallerCannotReadADisciplinaryOnAnotherSite()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await RaiseAsync(provider, _chidiId, CaseComplaintType.Misconduct);

        Assert.Null(await Cases(provider).ForEmployeeAsync(Lagos, _chidiId, Disciplinaries()));
    }

    [SkippableFact]
    public async Task ASiteScopedCallerReadsADisciplinaryOnTheirOwnSite()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await RaiseAsync(provider, _bolaId, CaseComplaintType.Misconduct);

        PagedResult<CaseRowDto>? rows = await Cases(provider)
            .ForEmployeeAsync(Lagos, _bolaId, Disciplinaries());

        Assert.NotNull(rows);
        Assert.Single(rows.Items);
    }

    // The tabs stay separate: narrowing by reach must not merge them.
    [SkippableFact]
    public async Task TheTwoTabsStillShowDifferentCases()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await RaiseAsync(provider, _bolaId, CaseComplaintType.Grievance);
        await RaiseAsync(provider, _bolaId, CaseComplaintType.Misconduct);

        PagedResult<CaseRowDto>? raised = await Cases(provider)
            .ForEmployeeAsync(Lagos, _bolaId, Grievances());

        PagedResult<CaseRowDto>? put = await Cases(provider)
            .ForEmployeeAsync(Lagos, _bolaId, Disciplinaries());

        Assert.Equal(
            CaseComplaintType.Grievance,
            Assert.Single(raised!.Items).ComplaintType);

        Assert.Equal(
            CaseComplaintType.Misconduct,
            Assert.Single(put!.Items).ComplaintType);
    }

    // A caller cannot widen the route by naming somebody else in the query: the id in
    // the URL is the one that is checked, so the service pins it rather than trusting
    // what arrived alongside it.
    [SkippableFact]
    public async Task TheSubjectInTheQueryCannotOverrideTheOneChecked()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await RaiseAsync(provider, _chidiId, CaseComplaintType.Grievance);

        PagedResult<CaseRowDto>? rows = await Cases(provider).ForEmployeeAsync(
            Lagos,
            _bolaId,
            Grievances() with { SubjectEmployeeId = _chidiId });

        Assert.NotNull(rows);
        Assert.Empty(rows.Items);
    }

    [SkippableFact]
    public async Task ABackgroundCallerReachesEveryone()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await RaiseAsync(provider, _chidiId, CaseComplaintType.Grievance);

        PagedResult<CaseRowDto>? rows = await Cases(provider)
            .ForEmployeeAsync(Viewer.Everything, _chidiId, Grievances());

        Assert.NotNull(rows);
        Assert.Single(rows.Items);
    }

    [SkippableFact]
    public async Task AViewerWithNoScopeReachesNobody()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await RaiseAsync(provider, _bolaId, CaseComplaintType.Grievance);

        Assert.Null(await Cases(provider).ForEmployeeAsync(Viewer.Nobody, _bolaId, Grievances()));
    }

    // Reach is added to confidentiality, not swapped for it. Ada reaches Chidi here,
    // and still may not read a restricted case she is not named on.
    [SkippableFact]
    public async Task ReachDoesNotUnlockARestrictedCase()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await RaiseAsync(
            provider,
            _bolaId,
            CaseComplaintType.Grievance,
            ConfidentialityLevel.Restricted);

        PagedResult<CaseRowDto>? rows = await Cases(provider)
            .ForEmployeeAsync(Lagos, _bolaId, Grievances());

        Assert.NotNull(rows);
        Assert.Empty(rows.Items);
    }

    // ── the onboarding checklist ────────────────────────────────────────────

    [SkippableFact]
    public async Task ASiteScopedCallerReadsAChecklistOnTheirOwnSite()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        EmployeeChecklistDto? held =
            await Checklist(provider).ForEmployeeAsync(Lagos, _bolaId);

        Assert.NotNull(held);
        Assert.Equal(_bolaId, held.Hire.EmployeeId);
    }

    [SkippableFact]
    public async Task ASiteScopedCallerCannotReadAChecklistOnAnotherSite()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Null(await Checklist(provider).ForEmployeeAsync(Lagos, _chidiId));
    }

    [SkippableFact]
    public async Task CannotTickOffATaskForSomebodyOutOfReach()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        ChecklistItemDto task = await FirstTaskAsync(provider);

        ChecklistResult result = await Checklist(provider).CompleteAsync(
            Lagos,
            _chidiId,
            task.Id,
            new ChecklistCompletionRequest());

        Assert.Equal(ChecklistOutcome.EmployeeNotFound, result.Outcome);

        // And nothing was written. A refusal that still saves the row is the worse
        // half of this bug, because the screen says no and the database says yes.
        Assert.Equal(0, await CompletionsAsync(_chidiId));
    }

    [SkippableFact]
    public async Task TicksOffATaskForSomebodyInReach()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        ChecklistItemDto task = await FirstTaskAsync(provider);

        ChecklistResult result = await Checklist(provider).CompleteAsync(
            Lagos,
            _bolaId,
            task.Id,
            new ChecklistCompletionRequest());

        Assert.True(result.Succeeded, $"{result.Outcome} / {result.Refusal}");
        Assert.Equal(1, await CompletionsAsync(_bolaId));
    }

    [SkippableFact]
    public async Task CannotUntickATaskForSomebodyOutOfReach()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        ChecklistItemDto task = await FirstTaskAsync(provider);

        // Ticked by somebody who may: HR for the whole company.
        Assert.True((await Checklist(provider).CompleteAsync(
            Viewer.Everything,
            _chidiId,
            task.Id,
            new ChecklistCompletionRequest())).Succeeded);

        ChecklistResult result =
            await Checklist(provider).ClearAsync(Lagos, _chidiId, task.Id);

        Assert.Equal(ChecklistOutcome.EmployeeNotFound, result.Outcome);

        // The completion survives the refusal.
        Assert.Equal(1, await CompletionsAsync(_chidiId));
    }

    [SkippableFact]
    public async Task UnticksATaskForSomebodyInReach()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        ChecklistItemDto task = await FirstTaskAsync(provider);

        Assert.True((await Checklist(provider).CompleteAsync(
            Lagos,
            _bolaId,
            task.Id,
            new ChecklistCompletionRequest())).Succeeded);

        ChecklistResult result =
            await Checklist(provider).ClearAsync(Lagos, _bolaId, task.Id);

        Assert.True(result.Succeeded, $"{result.Outcome} / {result.Refusal}");
        Assert.Equal(0, await CompletionsAsync(_bolaId));
    }

    // ── what narrowing must not take away ───────────────────────────────────

    // The whole reason this is a test. Chidi is in London and reaches nobody but
    // himself — and his own checklist is still his to read.
    [SkippableFact]
    public async Task AnEmployeeStillReadsTheirOwnChecklist()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        EmployeeChecklistDto? held = await Checklist(provider)
            .ForEmployeeAsync(Viewer.Themselves(_chidiId), _chidiId);

        Assert.NotNull(held);
        Assert.Equal(_chidiId, held.Hire.EmployeeId);
    }

    // And not anybody else's.
    [SkippableFact]
    public async Task AnEmployeeReadsNobodyElsesChecklist()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Null(await Checklist(provider)
            .ForEmployeeAsync(Viewer.Themselves(_chidiId), _bolaId));
    }

    // The /me route resolves the id from the session, so it never had this hole and
    // must not acquire one: it asks for no scope at all.
    [SkippableFact]
    public async Task TheMineRouteStillAnswersWithoutAScope()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        ActAs(provider, await AccountAsync(_chidiId, "chidi"));

        EmployeeChecklistDto? held = await Checklist(provider).MineAsync();

        Assert.NotNull(held);
        Assert.Equal(_chidiId, held.Hire.EmployeeId);
    }

    // An employee's own grievance file, through the same narrowed route.
    [SkippableFact]
    public async Task AnEmployeeStillReadsTheirOwnGrievances()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await RaiseAsync(provider, _chidiId, CaseComplaintType.Grievance);

        PagedResult<CaseRowDto>? rows = await Cases(provider)
            .ForEmployeeAsync(Viewer.Themselves(_chidiId), _chidiId, Grievances());

        Assert.NotNull(rows);
        Assert.Single(rows.Items);
    }

    // ── other axes ──────────────────────────────────────────────────────────

    // Branch is not the only scope that has to hold. Ada's people are all in
    // Engineering, so a department-scoped caller from elsewhere reaches none of them.
    [SkippableFact]
    public async Task ADepartmentScopedCallerIsNarrowedTheSameWay()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid sales = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Sales", Code = "SAL" }))
            .Department!.Id;

        Viewer elsewhere = Viewer.Of(DataScope.Departments(sales), _adaId);

        Assert.Null(await Checklist(provider).ForEmployeeAsync(elsewhere, _bolaId));
        Assert.Null(await Cases(provider).ForEmployeeAsync(elsewhere, _bolaId, Grievances()));
    }

    // A manager reaches their reports and themselves, which is how a line manager gets
    // at the onboarding list they are actually working from.
    [SkippableFact]
    public async Task AManagerReachesTheirOwnReports()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await ReportsToAsync(_bolaId, _adaId);

        Viewer manager = Viewer.Of(
            new DataScope { Kind = DataScopeKind.DirectReports },
            _adaId);

        Assert.NotNull(await Checklist(provider).ForEmployeeAsync(manager, _bolaId));
        Assert.Null(await Checklist(provider).ForEmployeeAsync(manager, _chidiId));
    }

    // ── arrange ─────────────────────────────────────────────────────────────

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

        _departmentId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" }))
            .Department!.Id;

        _lagosId = await SiteAsync(provider, "Lagos", "LAG");
        _londonId = await SiteAsync(provider, "London", "LDN");

        _adaId = await HireAsync(provider, "Ada", _lagosId);
        _bolaId = await HireAsync(provider, "Bola", _lagosId);
        _chidiId = await HireAsync(provider, "Chidi", _londonId);

        _adaUserId = await AccountAsync(_adaId, "ada");

        ActAs(provider, _adaUserId);

        return provider;
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static IErCaseService Cases(ServiceProvider provider) =>
        Resolve<IErCaseService>(provider);

    private static IChecklistService Checklist(ServiceProvider provider) =>
        Resolve<IChecklistService>(provider);

    private static void ActAs(ServiceProvider provider, Guid userId) =>
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            userId.ToString();

    private static CaseQuery Grievances() => new() { Group = CaseGroup.Grievance };

    private static CaseQuery Disciplinaries() => new() { Group = CaseGroup.Disciplinary };

    private static async Task<Guid> SiteAsync(
        ServiceProvider provider,
        string name,
        string code)
    {
        BranchResult result = await Resolve<IBranchService>(provider)
            .CreateAsync(new BranchRequest { Name = name, Code = code, City = name });

        Assert.True(result.Succeeded, $"{result.Outcome}");

        return result.Branch!.Id;
    }

    private async Task<Guid> HireAsync(ServiceProvider provider, string first, Guid branchId) =>
        (await Resolve<IEmployeeService>(provider).CreateAsync(new EmployeeRequest
        {
            FirstName = first,
            LastName = "Okafor",
            Email = $"{first.ToLowerInvariant()}@acme.com",
            Phone = "08012345678",
            JobTitle = "Engineer",
            DepartmentId = _departmentId,
            BranchId = branchId,
            EmploymentType = EmploymentType.FullTime,
            Status = EmployeeStatus.Active,
            StartDate = new DateOnly(2026, 6, 1),
        })).Employee!.Id;

    private async Task ReportsToAsync(Guid employeeId, Guid managerId)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        Employee row = await seed.Employees.FirstAsync(found => found.Id == employeeId);

        row.ManagerId = managerId;

        await seed.SaveChangesAsync();
    }

    private async Task<Guid> AccountAsync(Guid employeeId, string handle)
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

        // Ties this account to the company: ICurrentEmployee reads the membership.
        seed.TenantMemberships.Add(new TenantMembership
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            TenantId = _tenantId,
            EmployeeId = employeeId,
            Status = MembershipStatus.Active,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();

        return userId;
    }

    private async Task<ChecklistItemDto> FirstTaskAsync(ServiceProvider provider) =>
        (await Checklist(provider).ListItemsAsync()).First();

    private async Task<int> CompletionsAsync(Guid employeeId)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        return await seed.ChecklistCompletions
            .CountAsync(row => row.EmployeeId == employeeId);
    }

    private async Task RaiseAsync(
        ServiceProvider provider,
        Guid subjectId,
        CaseComplaintType type,
        ConfidentialityLevel confidentiality = ConfidentialityLevel.Standard)
    {
        CaseResult result = await Cases(provider).RaiseAsync(new CaseRequest
        {
            ComplaintType = type,
            SubjectEmployeeId = subjectId,
            Description = "Raised for the reach tests.",
            ConfidentialityLevel = confidentiality,
        });

        Assert.True(result.Succeeded, $"{result.Outcome} / {result.Refusal}");
    }
}
