using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Approvals;
using Motee.Domain.Approvals;
using Motee.Domain.Authorization;
using Motee.Domain.Common;
using Motee.Domain.Employees;
using Motee.Domain.Identity;
using Motee.Domain.Notifications;
using Motee.Domain.Organisation;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Identity;
using Motee.Infrastructure.Persistence;

namespace Motee.Tests.Integration;

// Telling an approver that something is waiting on them.
//
// Raised by the engine rather than by each module, because every way a step starts
// waiting on somebody is the engine's doing: a submission, a decision moving the chain
// on, a resubmission, a re-resolution finding a person for a step that had nobody. A
// module-by-module notice covers the first of those and misses the rest, which is how
// an approval ages in a queue nobody knew they had.
[Collection(PostgresCollection.Name)]
public class ApprovalNoticeTests(PostgresFixture fixture)
{
    private Guid _tenantId;

    private async Task<ServiceProvider> ArrangeAsync()
    {
        await fixture.ResetAsync();

        _tenantId = Guid.NewGuid();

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

        ServiceProvider provider = fixture.BuildProvider();
        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;

        return provider;
    }

    // ── what a submission tells whom ────────────────────────────────────

    [SkippableFact]
    public async Task SubmittingARequestTellsTheApproverItIsWaitingOnThem()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid managerId = await AddEmployeeAsync("Ada");
        Guid subjectId = await AddEmployeeAsync("Ben", managerId: managerId);

        await LineManagerChainAsync(provider);

        ApprovalDto approval = await StartAsync(provider, subjectId);

        Notification notice = Assert.Single(
            await NoticesAsync(await AccountOfAsync(managerId)));

        Assert.Equal(NotificationKind.ApprovalRequested, notice.Kind);
        Assert.Equal(approval.Id, notice.SubjectId);
        Assert.Equal(ApprovalNotice.Subject, notice.SubjectType);

        // The request type, so a bell with four rows in it says what each one is.
        Assert.Contains("Training request", notice.Title, StringComparison.OrdinalIgnoreCase);

        // Somewhere to go. Without one it is an observation rather than a queue.
        Assert.NotNull(notice.Href);
        Assert.Contains(approval.Id.ToString(), notice.Href);
    }

    // The person a request is about is not the person being asked. Telling them their own
    // request needs their approval is the notification that makes people stop reading
    // them.
    [SkippableFact]
    public async Task ThePersonTheRequestIsAboutIsNotTold()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid managerId = await AddEmployeeAsync("Ada");
        Guid subjectId = await AddEmployeeAsync("Ben", managerId: managerId);

        await LineManagerChainAsync(provider);
        await StartAsync(provider, subjectId);

        Assert.Empty(await NoticesAsync(await AccountOfAsync(subjectId)));
        Assert.Single(await NoticesAsync(await AccountOfAsync(managerId)));
    }

    // A role step is a queue, so everybody who can clear it hears. Going by one of them
    // would be picking an approver the engine deliberately did not pick.
    [SkippableFact]
    public async Task AStepHandedToAnAccessLevelTellsEveryoneWhoCanActOnIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid levelId = await AddLevelAsync("Payroll");

        Guid first = await AddEmployeeAsync("Ada");
        Guid second = await AddEmployeeAsync("Cara");
        Guid subjectId = await AddEmployeeAsync("Ben");

        await HoldsAsync(await AccountOfAsync(first), levelId);
        await HoldsAsync(await AccountOfAsync(second), levelId);

        await RoleChainAsync(provider, levelId);
        await StartAsync(provider, subjectId);

        Assert.Single(await NoticesAsync(await AccountOfAsync(first)));
        Assert.Single(await NoticesAsync(await AccountOfAsync(second)));
    }

    // The person it is about holding the level that answers the step. Everybody else on
    // the queue hears; they do not.
    [SkippableFact]
    public async Task TheSubjectIsLeftOutEvenWhenTheyHoldTheLevelTheStepAsks()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid levelId = await AddLevelAsync("Payroll");

        Guid other = await AddEmployeeAsync("Ada");
        Guid subjectId = await AddEmployeeAsync("Ben");

        await HoldsAsync(await AccountOfAsync(other), levelId);
        await HoldsAsync(await AccountOfAsync(subjectId), levelId);

        await RoleChainAsync(provider, levelId);
        await StartAsync(provider, subjectId);

        Assert.Single(await NoticesAsync(await AccountOfAsync(other)));
        Assert.Empty(await NoticesAsync(await AccountOfAsync(subjectId)));
    }

    // ── as the chain moves ──────────────────────────────────────────────

    // The second approver hears when the chain reaches them, and not before. A notice at
    // submission for every step in the chain is four people told about work three of them
    // cannot do yet.
    [SkippableFact]
    public async Task TheNextApproverHearsOnlyWhenTheChainReachesThem()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid levelId = await AddLevelAsync("HR");

        Guid managerId = await AddEmployeeAsync("Ada");
        Guid reviewerId = await AddEmployeeAsync("Cara");
        Guid subjectId = await AddEmployeeAsync("Ben", managerId: managerId);

        await HoldsAsync(await AccountOfAsync(reviewerId), levelId);

        await TwoStepChainAsync(provider, levelId);

        ApprovalDto approval = await StartAsync(provider, subjectId);

        Assert.Single(await NoticesAsync(await AccountOfAsync(managerId)));
        Assert.Empty(await NoticesAsync(await AccountOfAsync(reviewerId)));

        await DecideAsync(provider, approval.Id, managerId, ApprovalStepStatus.Approved);

        Assert.Single(await NoticesAsync(await AccountOfAsync(reviewerId)));
    }

    // Having decided, the ask is spent. Leaving it in their bell is a queue that says
    // there is work in it after the work was done.
    [SkippableFact]
    public async Task DecidingClearsItFromTheDecidersBell()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid managerId = await AddEmployeeAsync("Ada");
        Guid subjectId = await AddEmployeeAsync("Ben", managerId: managerId);

        await LineManagerChainAsync(provider);

        ApprovalDto approval = await StartAsync(provider, subjectId);
        Assert.Single(await NoticesAsync(await AccountOfAsync(managerId)));

        await DecideAsync(provider, approval.Id, managerId, ApprovalStepStatus.Approved);

        Assert.Empty(await NoticesAsync(await AccountOfAsync(managerId)));
    }

    // One holder answers for the queue, so the rest are no longer being waited on.
    [SkippableFact]
    public async Task OneHolderDecidingClearsItFromTheRestOfTheQueue()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid levelId = await AddLevelAsync("Payroll");

        Guid first = await AddEmployeeAsync("Ada");
        Guid second = await AddEmployeeAsync("Cara");
        Guid subjectId = await AddEmployeeAsync("Ben");

        await HoldsAsync(await AccountOfAsync(first), levelId);
        await HoldsAsync(await AccountOfAsync(second), levelId);

        await RoleChainAsync(provider, levelId);

        ApprovalDto approval = await StartAsync(provider, subjectId);
        Assert.Single(await NoticesAsync(await AccountOfAsync(second)));

        await DecideAsync(provider, approval.Id, first, ApprovalStepStatus.Approved);

        Assert.Empty(await NoticesAsync(await AccountOfAsync(second)));
    }

    // Sent back and sent round again. The same approver is being asked a second time, and
    // a bell they already read is not a way of asking.
    [SkippableFact]
    public async Task ResubmittingAsksTheSameApproverAgain()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid managerId = await AddEmployeeAsync("Ada");
        Guid subjectId = await AddEmployeeAsync("Ben", managerId: managerId);

        await LineManagerChainAsync(provider);

        ApprovalDto approval = await StartAsync(provider, subjectId);
        Guid approverUserId = await AccountOfAsync(managerId);

        await DecideAsync(provider, approval.Id, managerId, ApprovalStepStatus.Returned);
        Assert.Empty(await NoticesAsync(approverUserId));

        Assert.True((await Resolve<IApprovalService>(provider)
            .ResubmitAsync(approval.Id)).Succeeded);

        Notification again = Assert.Single(await NoticesAsync(approverUserId));
        Assert.Null(again.ReadAt);
    }

    // ── the ones nobody should hear ─────────────────────────────────────

    // A required step with nobody behind it. There is nobody to tell, and a notice to the
    // submitter saying so would be the wrong bell on the wrong screen — the chain already
    // reports itself as blocked.
    //
    // Reached by a chain moving onto the gap rather than opening on one: an approval
    // whose first step has nobody is refused at submission, so this is the only shape in
    // which a running chain waits on nobody.
    [SkippableFact]
    public async Task AStepWaitingOnNobodyTellsNobody()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid managerId = await AddEmployeeAsync("Ada");

        // A department with no head, which is what the second step asks for.
        Guid departmentId = await AddDepartmentAsync();
        Guid subjectId = await AddEmployeeAsync(
            "Ben", managerId: managerId, departmentId: departmentId);

        await ManagerThenHeadChainAsync(provider);

        ApprovalDto approval = await StartAsync(provider, subjectId);
        await DecideAsync(provider, approval.Id, managerId, ApprovalStepStatus.Approved);

        Assert.True((await Resolve<IApprovalService>(provider)
            .GetAsync(approval.Id, Viewer.Everything))!.IsBlocked);

        Assert.Empty(await AllNoticesAsync());
    }

    // Settled is settled. Nothing is waiting on anybody, so nothing should say it is.
    [SkippableFact]
    public async Task NobodyIsLeftHoldingANoticeForASettledRequest()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid managerId = await AddEmployeeAsync("Ada");
        Guid subjectId = await AddEmployeeAsync("Ben", managerId: managerId);

        await LineManagerChainAsync(provider);

        ApprovalDto approval = await StartAsync(provider, subjectId);

        await DecideAsync(provider, approval.Id, managerId, ApprovalStepStatus.Rejected);

        Assert.Empty(await AllNoticesAsync());
    }

    // Asking the chain to look again, when nothing about it has changed, is not news.
    [SkippableFact]
    public async Task AskingTheChainToLookAgainDoesNotRingTheBellTwice()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid managerId = await AddEmployeeAsync("Ada");
        Guid subjectId = await AddEmployeeAsync("Ben", managerId: managerId);

        await LineManagerChainAsync(provider);

        ApprovalDto approval = await StartAsync(provider, subjectId);
        Guid approverUserId = await AccountOfAsync(managerId);

        await MarkReadAsync(approverUserId);

        Assert.True((await Resolve<IApprovalService>(provider)
            .ReresolveAsync(approval.Id)).Succeeded);

        // Still one, and still the one they read: a re-resolution that found the same
        // person has told them nothing new.
        Notification notice = Assert.Single(await NoticesAsync(approverUserId));
        Assert.NotNull(notice.ReadAt);
    }

    // A chain stuck on nobody, unstuck by appointing somebody. The engine's own
    // re-resolution is what finds them, and it is the only thing that could — so it is
    // also the only thing that can tell them.
    [SkippableFact]
    public async Task SomebodyFoundByAReresolutionIsTold()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid managerId = await AddEmployeeAsync("Ada");
        Guid departmentId = await AddDepartmentAsync();
        Guid subjectId = await AddEmployeeAsync(
            "Ben", managerId: managerId, departmentId: departmentId);

        await ManagerThenHeadChainAsync(provider);

        ApprovalDto approval = await StartAsync(provider, subjectId);
        await DecideAsync(provider, approval.Id, managerId, ApprovalStepStatus.Approved);

        Assert.Empty(await AllNoticesAsync());

        Guid headId = await AddEmployeeAsync("Dayo", departmentId: departmentId);
        await AppointHeadAsync(departmentId, headId);

        Assert.True((await Resolve<IApprovalService>(provider)
            .ReresolveAsync(approval.Id)).Succeeded);

        Assert.Single(await NoticesAsync(await AccountOfAsync(headId)));
    }

    // ── where the notice sends them ─────────────────────────────────────

    // Two portals, one component, two paths. A line manager sent to the HR console gets a
    // screen the console will not let them open, and an HR admin sent to the employee
    // portal lands outside the register they work from.
    [SkippableFact]
    public async Task EachRecipientIsSentToTheirOwnPortal()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid hrLevelId = await AddLevelAsync("HR Admin", Roles.ToSlug(Role.HrAdmin));

        Guid managerId = await AddEmployeeAsync("Ada");
        Guid reviewerId = await AddEmployeeAsync("Cara");
        Guid subjectId = await AddEmployeeAsync("Ben", managerId: managerId);

        await HoldsAsync(await AccountOfAsync(reviewerId), hrLevelId);

        await TwoStepChainAsync(provider, hrLevelId);

        ApprovalDto approval = await StartAsync(provider, subjectId);

        // Nothing but an employee record: the self-service portal.
        Notification toManager = Assert.Single(await NoticesAsync(await AccountOfAsync(managerId)));
        Assert.Equal(ClientRoutes.MySubmission(approval.Id), toManager.Href);

        await DecideAsync(provider, approval.Id, managerId, ApprovalStepStatus.Approved);

        // Holds an access level: the console.
        Notification toReviewer = Assert.Single(
            await NoticesAsync(await AccountOfAsync(reviewerId)));
        Assert.Equal(ClientRoutes.Submission(approval.Id), toReviewer.Href);
    }

    // ── the panel ───────────────────────────────────────────────────────

    // Switchable like everything else in the bell. A kind in no group is a notification
    // nobody can turn off, which the group check refuses at start-up anyway — this says
    // which group it landed in, because "approvals" and "leave" are separate wishes.
    [Fact]
    public void ApprovalNoticesAreTheirOwnSwitch()
    {
        Assert.Equal(
            "approvals",
            Domain.Settings.NotificationGroups.GroupOf(NotificationKind.ApprovalRequested));
    }

    // ── the fixture ─────────────────────────────────────────────────────

    private async Task<ApprovalDto> StartAsync(ServiceProvider provider, Guid subjectEmployeeId)
    {
        ApprovalResult started = await Resolve<IApprovalService>(provider)
            .StartAsync(new StartApprovalRequest
            {
                DocumentType = ApprovalDocumentTypes.TrainingRequest,
                SubjectType = "test",
                SubjectId = Guid.NewGuid(),
                SubjectEmployeeId = subjectEmployeeId,
                Title = "A course",
            });

        Assert.True(started.Succeeded, started.Outcome.ToString());

        return started.Approval!;
    }

    private async Task DecideAsync(
        ServiceProvider provider,
        Guid approvalId,
        Guid deciderEmployeeId,
        ApprovalStepStatus decision)
    {
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            (await AccountOfAsync(deciderEmployeeId)).ToString();

        ApprovalResult decided = await Resolve<IApprovalService>(provider)
            .DecideAsync(approvalId, decision);

        Assert.True(decided.Succeeded, decided.Outcome.ToString());
    }

    private Task LineManagerChainAsync(ServiceProvider provider) =>
        ChainAsync(
            provider,
            [
                new ApprovalTemplateStepRequest
                {
                    Label = "Line manager",
                    Approver = ApproverResolver.LineManager,
                    Required = true,
                },
            ]);

    // The line manager, then the department head. Two steps because a chain whose first
    // pending step has nobody behind it is refused at submission — so a gap has to be
    // reached rather than started on.
    private Task ManagerThenHeadChainAsync(ServiceProvider provider) =>
        ChainAsync(
            provider,
            [
                new ApprovalTemplateStepRequest
                {
                    Label = "Line manager",
                    Approver = ApproverResolver.LineManager,
                    Required = true,
                },
                new ApprovalTemplateStepRequest
                {
                    Label = "Department head",
                    Approver = ApproverResolver.DepartmentHead,
                    Required = true,
                },
            ]);

    private Task RoleChainAsync(ServiceProvider provider, Guid levelId) =>
        ChainAsync(
            provider,
            [
                new ApprovalTemplateStepRequest
                {
                    Label = "Review",
                    Approver = ApproverResolver.Role,
                    RoleId = levelId,
                    Required = true,
                },
            ]);

    private Task TwoStepChainAsync(ServiceProvider provider, Guid levelId) =>
        ChainAsync(
            provider,
            [
                new ApprovalTemplateStepRequest
                {
                    Label = "Line manager",
                    Approver = ApproverResolver.LineManager,
                    Required = true,
                },
                new ApprovalTemplateStepRequest
                {
                    Label = "Review",
                    Approver = ApproverResolver.Role,
                    RoleId = levelId,
                    Required = true,
                },
            ]);

    private static async Task ChainAsync(
        ServiceProvider provider,
        IReadOnlyList<ApprovalTemplateStepRequest> steps)
    {
        ApprovalTemplateResult created = await Resolve<IApprovalTemplateService>(provider)
            .CreateAsync(new ApprovalTemplateRequest
            {
                DocumentType = ApprovalDocumentTypes.TrainingRequest,
                Name = "Training sign-off",
                IsDefault = true,
                Steps = steps,
            });

        Assert.True(created.Succeeded, created.Outcome.ToString());
    }

    private async Task<List<Notification>> NoticesAsync(Guid userId)
    {
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        return await read.Notifications
            .IgnoreQueryFilters()
            .Where(notice => notice.UserId == userId
                && notice.Kind == NotificationKind.ApprovalRequested)
            .ToListAsync();
    }

    private async Task<List<Notification>> AllNoticesAsync()
    {
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        return await read.Notifications
            .IgnoreQueryFilters()
            .Where(notice => notice.Kind == NotificationKind.ApprovalRequested)
            .ToListAsync();
    }

    private async Task MarkReadAsync(Guid userId)
    {
        await using MoteeDbContext write = fixture.CreateContext(_tenantId);

        await write.Notifications
            .IgnoreQueryFilters()
            .Where(notice => notice.UserId == userId)
            .ExecuteUpdateAsync(set => set.SetProperty(
                notice => notice.ReadAt, DateTimeOffset.UtcNow));
    }

    private async Task<Guid> AddEmployeeAsync(
        string first,
        Guid? managerId = null,
        Guid? departmentId = null)
    {
        Guid employeeId = Guid.NewGuid();
        Guid userId = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.Employees.Add(new Employee
        {
            Id = employeeId,
            TenantId = _tenantId,
            FirstName = first,
            LastName = "Okafor",
            Email = $"{first.ToLowerInvariant()}@acme.com",
            ManagerId = managerId,
            DepartmentId = departmentId,
            Status = EmployeeStatus.Active,
            OnboardingMethod = OnboardingMethod.Manual,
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

        await seed.SaveChangesAsync();

        return employeeId;
    }

    private async Task<Guid> AddDepartmentAsync(Guid? headId = null)
    {
        Guid departmentId = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.Departments.Add(new Department
        {
            Id = departmentId,
            TenantId = _tenantId,
            Name = "Engineering",
            Code = "ENG",
            HeadEmployeeId = headId,
            Status = DepartmentStatus.Active,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();

        return departmentId;
    }

    private async Task AppointHeadAsync(Guid departmentId, Guid headId)
    {
        await using MoteeDbContext write = fixture.CreateContext(_tenantId);

        await write.Departments
            .Where(department => department.Id == departmentId)
            .ExecuteUpdateAsync(set => set.SetProperty(
                department => department.HeadEmployeeId, headId));
    }

    private async Task<Guid> AddLevelAsync(string name, string? templateSlug = null)
    {
        Guid levelId = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.AccessLevels.Add(new AccessLevel
        {
            Id = levelId,
            TenantId = _tenantId,
            Name = name,
            TemplateSlug = templateSlug,
            Status = AccessLevelStatus.Active,
            Kind = AccessLevelKind.Custom,
            Scope = DataScope.Everything,
            Permissions = [],
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();

        return levelId;
    }

    private async Task HoldsAsync(Guid userId, Guid accessLevelId)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.UserAccessLevels.Add(new UserAccessLevel
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            UserId = userId,
            AccessLevelId = accessLevelId,
            AssignedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();
    }

    private async Task<Guid> AccountOfAsync(Guid employeeId)
    {
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        return (await read.TenantMemberships
            .IgnoreQueryFilters()
            .FirstAsync(membership => membership.EmployeeId == employeeId)).UserId;
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();
}
