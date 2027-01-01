using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Approvals;
using Motee.Application.Auth;
using Motee.Application.Employees;
using Motee.Application.Organisation;
using Motee.Domain.Approvals;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Domain.Organisation;
using Motee.Infrastructure.Persistence;

namespace Motee.Tests.Integration;

// Where somebody works, and the chain that moves them.
//
// Four things these hold. That approving a move does not move anybody — the employee
// record changes when the effective date arrives in the company's own day, which for a
// transfer agreed in advance is months later. That the sweep that does it cannot do it
// twice. That one move is in flight at a time, because two would leave the record with
// no answer to which branch somebody is going to. And that the employee's own view never
// shows a transfer that was asked for on their behalf and refused.
[Collection(PostgresCollection.Name)]
public class BranchMoveServiceTests(PostgresFixture fixture)
{
    private Guid _tenantId;
    private Guid _employeeId;
    private Guid _managerId;
    private Guid _managerUserId;
    private Guid _employeeUserId;
    private Guid _lagosId;
    private Guid _abujaId;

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

        Guid departmentId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" }))
            .Department!.Id;

        _lagosId = await SiteAsync(provider, "Lagos", "LAG");
        _abujaId = await SiteAsync(provider, "Abuja", "ABJ");

        _managerId = await HireAsync(provider, departmentId, "Cara", "cara@acme.com", _lagosId);
        _employeeId = await HireAsync(
            provider, departmentId, "Bola", "bola@acme.com", _lagosId, _managerId);

        // The approver needs a login, or the chain resolves to nobody and every request
        // fails for a reason unrelated to what is being tested.
        _managerUserId = await GiveAccountAsync(_managerId, "cara");
        _employeeUserId = await GiveAccountAsync(_employeeId, "bola");

        ActAs(provider, _managerUserId);

        return provider;
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static void ActAs(ServiceProvider provider, Guid userId) =>
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            userId.ToString();

    private static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow);

    private static async Task<Guid> SiteAsync(
        ServiceProvider provider, string name, string code) =>
        (await Resolve<IBranchService>(provider)
            .CreateAsync(new BranchRequest { Name = name, Code = code }))
            .Branch!.Id;

    private static async Task<Guid> HireAsync(
        ServiceProvider provider,
        Guid departmentId,
        string first,
        string email,
        Guid? branchId = null,
        Guid? managerId = null) =>
        (await Resolve<IEmployeeService>(provider).CreateAsync(new EmployeeRequest
        {
            FirstName = first,
            LastName = "Okafor",
            Email = email,
            Phone = "08012345678",
            JobTitle = "Engineer",
            DepartmentId = departmentId,
            BranchId = branchId,
            ManagerId = managerId,
            EmploymentType = EmploymentType.FullTime,
            Status = EmployeeStatus.Active,
            StartDate = Today.AddDays(-365),
        })).Employee!.Id;

    private async Task<Guid> GiveAccountAsync(Guid employeeId, string handle)
    {
        await using (MoteeDbContext read = fixture.CreateContext(_tenantId))
        {
            if (await read.TenantMemberships
                .AsNoTracking()
                .Where(membership => membership.EmployeeId == employeeId)
                .Select(membership => (Guid?)membership.UserId)
                .FirstOrDefaultAsync() is Guid existing)
            {
                return existing;
            }
        }

        Guid userId = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.Users.Add(new Motee.Infrastructure.Identity.ApplicationUser
        {
            Id = userId,
            FirstName = handle,
            LastName = "Okafor",
            Email = $"{handle}-login@acme.com",
            NormalizedEmail = $"{handle.ToUpperInvariant()}-LOGIN@ACME.COM",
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

    private BranchMoveRequest Transfer(
        int startsInDays = 30,
        Guid? toBranchId = null,
        string? newJobTitle = null,
        Guid? newManagerId = null) => new()
    {
        ToBranchId = toBranchId ?? _abujaId,
        EffectiveDate = Today.AddDays(startsInDays),
        Reason = "Opening the Abuja gateway desk.",
        NewJobTitle = newJobTitle,
        NewManagerId = newManagerId,
    };

    private static Task<BranchMoveResult> RequestAsync(
        ServiceProvider provider, Guid employeeId, BranchMoveRequest request) =>
        Resolve<IBranchMoveService>(provider)
            .RequestAsync(employeeId, request, Viewer.Everything);

    // Walks the chain to a decision, acting as whoever each pending step resolves to.
    //
    // The seeded branch-move chain is two steps: the line manager, then HR. The second is
    // a Role step — a queue anyone holding that level may act on — so it carries no
    // resolved user and the manager is made a holder instead.
    private async Task SettleAsync(
        ServiceProvider provider, Guid instanceId, ApprovalStepStatus decision)
    {
        for (int guard = 0; guard < 10; guard++)
        {
            ApprovalDto? approval = await Resolve<IApprovalService>(provider)
                .GetAsync(instanceId, Viewer.Everything);

            if (approval is null || !ApprovalLifecycle.IsOpen(approval.Status))
            {
                return;
            }

            if (approval.CurrentStep is not ApprovalStepDto step)
            {
                return;
            }

            if (step.ResolvedUserId is Guid named)
            {
                ActAs(provider, named);
            }
            else if (step.ResolvedRoleId is Guid roleId)
            {
                await HoldAsync(_managerUserId, roleId);
                ActAs(provider, _managerUserId);
            }
            else
            {
                Assert.Fail($"Step '{step.Label}' resolved to nobody: {approval.BlockedReason}");
            }

            ApprovalResult acted = await Resolve<IApprovalService>(provider)
                .DecideAsync(instanceId, decision);

            Assert.True(acted.Succeeded, acted.Reason);
        }
    }

    private async Task HoldAsync(Guid userId, Guid accessLevelId)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        if (await seed.UserAccessLevels
            .AnyAsync(held => held.UserId == userId && held.AccessLevelId == accessLevelId))
        {
            return;
        }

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

    private async Task<Employee> EmployeeAsync()
    {
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        return await read.Employees
            .AsNoTracking()
            .FirstAsync(employee => employee.Id == _employeeId);
    }

    // ── the posting they were hired into ──

    // Written at intake, approved on arrival, applied already. Nobody signs off where
    // somebody was hired to work: the offer was the decision.
    [SkippableFact]
    public async Task BeingHiredRecordsTheBranchTheyStartedIn()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        BranchMoveDto initial = Assert.Single(
            (await Resolve<IBranchMoveService>(provider)
                .ForAsync(_employeeId, Viewer.Everything))!);

        Assert.Equal(BranchMoveKind.Initial, initial.Kind);
        Assert.Equal(_lagosId, initial.ToBranchId);
        Assert.Equal("Lagos", initial.ToBranchName);
        Assert.Null(initial.FromBranchId);
        Assert.Equal(BranchMoveStatus.Approved, initial.Status);
        Assert.Null(initial.ApprovalInstanceId);

        // Their start date, so the history begins when they did.
        Assert.Equal(Today.AddDays(-365), initial.EffectiveDate);
    }

    // A company with no branches set up still hires people. The posting history is simply
    // empty until somebody is given a site.
    [SkippableFact]
    public async Task SomebodyHiredWithNoBranchHasNoPostingHistory()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid departmentId = (await Resolve<IDepartmentService>(provider).ListAsync())[0].Id;
        Guid roamerId = await HireAsync(
            provider, departmentId, "Dele", "dele@acme.com", branchId: null);

        Assert.Empty((await Resolve<IBranchMoveService>(provider)
            .ForAsync(roamerId, Viewer.Everything))!);
    }

    // ── asking for a move ──

    [SkippableFact]
    public async Task AskingForAMoveStartsTheChainAndLeavesThemWhereTheyAre()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        BranchMoveResult asked = await RequestAsync(provider, _employeeId, Transfer());

        Assert.True(asked.Succeeded, asked.Outcome.ToString());
        Assert.Equal(BranchMoveStatus.PendingApproval, asked.Move!.Status);
        Assert.Equal(_lagosId, asked.Move.FromBranchId);
        Assert.Equal("Lagos", asked.Move.FromBranchName);
        Assert.Equal(_abujaId, asked.Move.ToBranchId);
        Assert.NotNull(asked.Move.ApprovalInstanceId);

        // And nobody has moved. This is the whole point of the row existing.
        Assert.Equal(_lagosId, (await EmployeeAsync()).BranchId);
    }

    // A title that does not change is left null rather than echoed back, so the approver
    // reads what is actually changing.
    [SkippableFact]
    public async Task AMoveSaysOnlyWhatChangesAboutTheJob()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        BranchMoveDto plain = (await RequestAsync(provider, _employeeId, Transfer())).Move!;

        Assert.Equal("Engineer", plain.FromJobTitle);
        Assert.Null(plain.ToJobTitle);
        Assert.Null(plain.ToManagerId);
    }

    [SkippableFact]
    public async Task AMoveCanCarryANewTitleAndANewManager()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid departmentId = (await Resolve<IDepartmentService>(provider).ListAsync())[0].Id;
        Guid newManagerId = await HireAsync(
            provider, departmentId, "Emeka", "emeka@acme.com", _abujaId);

        BranchMoveDto move = (await RequestAsync(
            provider,
            _employeeId,
            Transfer(newJobTitle: "Senior Engineer", newManagerId: newManagerId))).Move!;

        Assert.Equal("Senior Engineer", move.ToJobTitle);
        Assert.Equal(newManagerId, move.ToManagerId);
        Assert.Equal(_managerId, move.FromManagerId);
    }

    [SkippableFact]
    public async Task MovingSomebodyToTheBranchTheyAreAlreadyInIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            BranchMoveOutcome.SameBranch,
            (await RequestAsync(provider, _employeeId, Transfer(toBranchId: _lagosId))).Outcome);
    }

    // Their first posting is set on their profile. There is nothing to move them from.
    [SkippableFact]
    public async Task SomebodyWithNoBranchCannotBeMoved()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid departmentId = (await Resolve<IDepartmentService>(provider).ListAsync())[0].Id;
        Guid roamerId = await HireAsync(
            provider, departmentId, "Dele", "dele@acme.com", branchId: null);

        Assert.Equal(
            BranchMoveOutcome.NoCurrentBranch,
            (await RequestAsync(provider, roamerId, Transfer())).Outcome);
    }

    // Two live chains would leave the record with no answer to which branch they are
    // going to.
    [SkippableFact]
    public async Task OneMoveIsInFlightAtATime()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.True((await RequestAsync(provider, _employeeId, Transfer())).Succeeded);

        Assert.Equal(
            BranchMoveOutcome.AlreadyPending,
            (await RequestAsync(provider, _employeeId, Transfer(startsInDays: 60))).Outcome);
    }

    [SkippableFact]
    public async Task AMoveWithNoReasonIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            BranchMoveOutcome.ReasonRequired,
            (await RequestAsync(provider, _employeeId, Transfer() with { Reason = "  " }))
                .Outcome);
    }

    [SkippableFact]
    public async Task AMoveToABranchThatDoesNotExistIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            BranchMoveOutcome.BranchNotFound,
            (await RequestAsync(provider, _employeeId, Transfer(toBranchId: Guid.NewGuid())))
                .Outcome);
    }

    [SkippableFact]
    public async Task SomebodyCannotBeMovedIntoReportingToThemselves()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            BranchMoveOutcome.ManagerIsSelf,
            (await RequestAsync(provider, _employeeId, Transfer(newManagerId: _employeeId)))
                .Outcome);
    }

    // The history would otherwise disagree with itself: two approved moves, and the older
    // one the one in force.
    [SkippableFact]
    public async Task AMoveCannotStartBeforeThePostingItReplaces()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            BranchMoveOutcome.EffectiveBeforeCurrent,
            (await RequestAsync(provider, _employeeId, Transfer(startsInDays: -400))).Outcome);
    }

    // ── the decision, and the day ──

    // The two are separate, and a transfer agreed in advance is the ordinary case rather
    // than the exception.
    [SkippableFact]
    public async Task ApprovingAFutureMoveDoesNotMoveAnybodyYet()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        BranchMoveDto move = (await RequestAsync(provider, _employeeId, Transfer())).Move!;

        await SettleAsync(provider, move.ApprovalInstanceId!.Value, ApprovalStepStatus.Approved);

        BranchMoveDto decided = (await Resolve<IBranchMoveService>(provider)
                .ForAsync(_employeeId, Viewer.Everything))!
            .Single(candidate => candidate.Id == move.Id);

        Assert.Equal(BranchMoveStatus.Approved, decided.Status);
        Assert.NotNull(decided.DecidedAt);
        Assert.Equal(_lagosId, (await EmployeeAsync()).BranchId);

        // And the sweep leaves it alone until its day.
        Assert.Equal(0, await Resolve<IBranchMoveService>(provider).ApplyDueAsync(Today));
        Assert.Equal(_lagosId, (await EmployeeAsync()).BranchId);
    }

    // But a move that is already due lands on approval. It used to wait for the sweep at
    // half past the hour, so HR approved a transfer effective today and watched the
    // employee stay where they were - which reads as the approval having done nothing.
    [SkippableFact]
    public async Task ApprovingAMoveThatIsAlreadyDueMovesThemAtOnce()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        BranchMoveDto move = (await RequestAsync(
            provider,
            _employeeId,
            Transfer(startsInDays: 0, newJobTitle: "Senior Engineer"))).Move!;

        await SettleAsync(provider, move.ApprovalInstanceId!.Value, ApprovalStepStatus.Approved);

        Employee moved = await EmployeeAsync();

        Assert.Equal(_abujaId, moved.BranchId);
        Assert.Equal("Senior Engineer", moved.JobTitle);

        // And the sweep finds nothing left to do, which is what AppliedAt is for.
        Assert.Equal(0, await Resolve<IBranchMoveService>(provider).ApplyDueAsync(Today));
    }

    [SkippableFact]
    public async Task TheSweepMovesThemWhenTheDateArrives()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        BranchMoveDto move = (await RequestAsync(
            provider,
            _employeeId,
            Transfer(newJobTitle: "Senior Engineer"))).Move!;

        await SettleAsync(provider, move.ApprovalInstanceId!.Value, ApprovalStepStatus.Approved);

        Assert.Equal(1, await Resolve<IBranchMoveService>(provider)
            .ApplyDueAsync(Today.AddDays(30)));

        Employee moved = await EmployeeAsync();

        Assert.Equal(_abujaId, moved.BranchId);
        Assert.Equal("Senior Engineer", moved.JobTitle);
    }

    // Idempotence, which is what AppliedAt exists for: the sweep runs every hour, and a
    // move it has already done must not be found again.
    [SkippableFact]
    public async Task TheSweepDoesNotApplyTheSameMoveTwice()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        BranchMoveDto move = (await RequestAsync(provider, _employeeId, Transfer())).Move!;

        await SettleAsync(provider, move.ApprovalInstanceId!.Value, ApprovalStepStatus.Approved);

        IBranchMoveService moves = Resolve<IBranchMoveService>(provider);

        Assert.Equal(1, await moves.ApplyDueAsync(Today.AddDays(30)));
        Assert.Equal(0, await moves.ApplyDueAsync(Today.AddDays(31)));
    }

    // A refused move leaves everything where it was, and the sweep never looks at it.
    [SkippableFact]
    public async Task ARefusedMoveMovesNobody()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        BranchMoveDto move = (await RequestAsync(provider, _employeeId, Transfer())).Move!;

        await SettleAsync(provider, move.ApprovalInstanceId!.Value, ApprovalStepStatus.Rejected);

        BranchMoveDto decided = (await Resolve<IBranchMoveService>(provider)
                .ForAsync(_employeeId, Viewer.Everything))!
            .Single(candidate => candidate.Id == move.Id);

        Assert.Equal(BranchMoveStatus.Rejected, decided.Status);
        Assert.Equal(0, await Resolve<IBranchMoveService>(provider)
            .ApplyDueAsync(Today.AddDays(60)));
        Assert.Equal(_lagosId, (await EmployeeAsync()).BranchId);
    }

    // A refused move also frees the slot: HR asks again with a date the approver will
    // accept rather than being locked out by their own refused request.
    [SkippableFact]
    public async Task ARefusedMoveLetsAnotherBeAskedFor()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        BranchMoveDto move = (await RequestAsync(provider, _employeeId, Transfer())).Move!;

        await SettleAsync(provider, move.ApprovalInstanceId!.Value, ApprovalStepStatus.Rejected);

        ActAs(provider, _managerUserId);

        Assert.True(
            (await RequestAsync(provider, _employeeId, Transfer(startsInDays: 90))).Succeeded);
    }

    // ── withdrawing ──

    [SkippableFact]
    public async Task WithdrawingTakesTheRequestOutOfTheApproversQueue()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        BranchMoveDto move = (await RequestAsync(provider, _employeeId, Transfer())).Move!;

        BranchMoveResult withdrawn = await Resolve<IBranchMoveService>(provider)
            .WithdrawAsync(_employeeId, move.Id, Viewer.Everything);

        Assert.True(withdrawn.Succeeded, withdrawn.Outcome.ToString());
        Assert.Equal(BranchMoveStatus.Withdrawn, withdrawn.Move!.Status);

        ApprovalDto? chain = await Resolve<IApprovalService>(provider)
            .GetAsync(move.ApprovalInstanceId!.Value, Viewer.Everything);

        Assert.Equal(ApprovalStatus.Cancelled, chain!.Status);
    }

    // The cancellation calls the observer straight back, and the observer must leave a
    // withdrawn row alone rather than overwriting the withdrawal with itself.
    [SkippableFact]
    public async Task AWithdrawnMoveStaysWithdrawn()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        BranchMoveDto move = (await RequestAsync(provider, _employeeId, Transfer())).Move!;

        await Resolve<IBranchMoveService>(provider)
            .WithdrawAsync(_employeeId, move.Id, Viewer.Everything);

        BranchMoveDto after = (await Resolve<IBranchMoveService>(provider)
                .ForAsync(_employeeId, Viewer.Everything))!
            .Single(candidate => candidate.Id == move.Id);

        Assert.Equal(BranchMoveStatus.Withdrawn, after.Status);
    }

    [SkippableFact]
    public async Task ADecidedMoveCannotBeWithdrawn()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        BranchMoveDto move = (await RequestAsync(provider, _employeeId, Transfer())).Move!;

        await SettleAsync(provider, move.ApprovalInstanceId!.Value, ApprovalStepStatus.Approved);

        Assert.Equal(
            BranchMoveOutcome.NotPending,
            (await Resolve<IBranchMoveService>(provider)
                .WithdrawAsync(_employeeId, move.Id, Viewer.Everything)).Outcome);
    }

    // ── what the person themselves sees ──

    // Approved moves only. A refused transfer is a decision about somebody taken without
    // them, and a screen that shows it tells them their manager asked for them to be
    // moved and was turned down.
    [SkippableFact]
    public async Task TheirOwnRecordDoesNotShowATransferThatWasRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        BranchMoveDto move = (await RequestAsync(provider, _employeeId, Transfer())).Move!;

        await SettleAsync(provider, move.ApprovalInstanceId!.Value, ApprovalStepStatus.Rejected);

        // HR sees it.
        Assert.Contains(
            (await Resolve<IBranchMoveService>(provider)
                .ForAsync(_employeeId, Viewer.Everything))!,
            candidate => candidate.Id == move.Id);

        ActAs(provider, _employeeUserId);

        IReadOnlyList<BranchMoveDto> mine = (await Resolve<IBranchMoveService>(provider)
            .ForAsync(_employeeId, Viewer.Everything))!;

        Assert.DoesNotContain(mine, candidate => candidate.Id == move.Id);

        // Their initial posting is still there: that one happened.
        Assert.Single(mine);
    }

    // ── the history itself ──

    [SkippableFact]
    public async Task ThePostingHistoryReadsOldestFirst()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        BranchMoveDto move = (await RequestAsync(provider, _employeeId, Transfer())).Move!;

        await SettleAsync(provider, move.ApprovalInstanceId!.Value, ApprovalStepStatus.Approved);

        IReadOnlyList<BranchMoveDto> history = (await Resolve<IBranchMoveService>(provider)
            .ForAsync(_employeeId, Viewer.Everything))!;

        Assert.Equal(2, history.Count);
        Assert.Equal(BranchMoveKind.Initial, history[0].Kind);
        Assert.Equal(BranchMoveKind.Transfer, history[1].Kind);
    }

    // An id out of the viewer's reach gets the same answer as one that does not exist.
    [SkippableFact]
    public async Task AnEmployeeThatIsNotThereIsNotFound()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Null(await Resolve<IBranchMoveService>(provider)
            .ForAsync(Guid.NewGuid(), Viewer.Everything));
    }
}
