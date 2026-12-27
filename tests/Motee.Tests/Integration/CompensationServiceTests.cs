using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Approvals;
using Motee.Application.Auth;
using Motee.Application.Common;
using Motee.Application.Compensation;
using Motee.Application.Employees;
using Motee.Application.Organisation;
using Motee.Domain.Approvals;
using Motee.Domain.Authorization;
using Motee.Domain.Compensation;
using Motee.Domain.Employees;
using Motee.Domain.Organisation;
using Motee.Infrastructure.Persistence;

namespace Motee.Tests.Integration;

// What somebody is paid, and the chain that changes it.
//
// Three things these hold. That a change is not their pay until it is approved *and*
// its date has arrived — the two are separate, and a raise agreed in advance is the
// ordinary case rather than the exception. That one change is in flight at a time,
// because two would leave the record with no answer to "what do they earn". And that
// the employee's own view never shows a raise that was asked for and refused.
[Collection(PostgresCollection.Name)]
public class CompensationServiceTests(PostgresFixture fixture)
{
    private Guid _tenantId;
    private Guid _employeeId;
    private Guid _managerId;
    private Guid _managerUserId;
    private Guid _employeeUserId;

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

        _managerId = await HireAsync(provider, departmentId, "Cara", "cara@acme.com");
        _employeeId = await HireAsync(provider, departmentId, "Bola", "bola@acme.com", _managerId);

        // The approver needs a login, or the chain resolves to nobody and every request
        // fails for a reason unrelated to what is being tested.
        _managerUserId = await GiveAccountAsync(_managerId, "cara");
        _employeeUserId = await GiveAccountAsync(_employeeId, "bola");

        ActAs(provider, _managerUserId);

        return provider;
    }

    private static void ActAs(ServiceProvider provider, Guid userId) =>
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            userId.ToString();

    private async Task<Guid> GiveAccountAsync(Guid employeeId, string handle)
    {
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        Guid? already = await read.TenantMemberships
            .AsNoTracking()
            .Where(membership => membership.EmployeeId == employeeId)
            .Select(membership => (Guid?)membership.UserId)
            .FirstOrDefaultAsync();

        if (already is Guid existing)
        {
            return existing;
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

    private static async Task<Guid> HireAsync(
        ServiceProvider provider,
        Guid departmentId,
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
            DepartmentId = departmentId,
            ManagerId = managerId,
            EmploymentType = EmploymentType.FullTime,
            Status = EmployeeStatus.Active,
        })).Employee!.Id;

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow);

    private static SalaryChangeRequest Raise(
        decimal amount = 600_000m,
        int startsInDays = 30,
        SalaryPeriod period = SalaryPeriod.Monthly,
        SalaryChangeType changeType = SalaryChangeType.Increment) => new()
    {
        NewAmount = amount,
        Currency = "NGN",
        Period = period,
        EffectiveDate = Today.AddDays(startsInDays),
        ChangeType = changeType,
        Reason = "Took on the gateway work.",
    };

    private Task<SalaryChangeResult> StartingAsync(
        ServiceProvider provider, decimal amount = 450_000m, int startedDaysAgo = 365) =>
        Resolve<ICompensationService>(provider).RecordStartingAsync(
            _employeeId,
            amount,
            "NGN",
            SalaryPeriod.Monthly,
            Today.AddDays(-startedDaysAgo));

    // Walks the chain to a decision, acting as whoever each pending step resolves to.
    //
    // The seeded salary chain is three steps: the line manager, then HR, then Finance.
    // The last two are Role steps — a queue anyone holding that level may act on — so
    // they carry no resolved user and the manager is made a holder instead.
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

        if (await seed.UserAccessLevels.AnyAsync(held =>
            held.UserId == userId && held.AccessLevelId == accessLevelId))
        {
            return;
        }

        seed.UserAccessLevels.Add(new Motee.Domain.Authorization.UserAccessLevel
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            UserId = userId,
            AccessLevelId = accessLevelId,
            AssignedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();
    }

    private async Task<SalaryChangeStatus?> StatusAsync(Guid changeId)
    {
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        return await read.SalaryChanges
            .AsNoTracking()
            .Where(change => change.Id == changeId)
            .Select(change => (SalaryChangeStatus?)change.Status)
            .FirstOrDefaultAsync();
    }

    // ── the starting salary ──────────────────────────────────────────────────

    [SkippableFact]
    public async Task TheFigureTheyWereHiredOnIsTheirPayFromDayOne()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        SalaryChangeResult recorded = await StartingAsync(provider);

        Assert.True(recorded.Succeeded, recorded.Outcome.ToString());
        Assert.Equal(SalaryChangeStatus.Approved, recorded.Change!.Status);

        // Nobody approved it, because the offer was the decision.
        Assert.Null(recorded.Change.ApprovalInstanceId);

        CompensationDto? pay = await Resolve<ICompensationService>(provider)
            .ForAsync(_employeeId, Viewer.Everything);

        Assert.Equal(450_000m, pay?.Current?.NewAmount);
        Assert.Equal(SalaryPeriod.Monthly, pay?.Current?.Period);
        Assert.Null(pay?.Current?.PreviousAmount);
    }

    [SkippableFact]
    public async Task AStartingSalaryIsOnlyEverTheFirstEntry()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.True((await StartingAsync(provider)).Succeeded);

        SalaryChangeResult again = await StartingAsync(provider, 999_000m);

        Assert.False(again.Succeeded);
    }

    // ── a change waits for its approver, then for its date ───────────────────

    [SkippableFact]
    public async Task ARaiseIsNotTheirPayUntilSomebodyApprovesIt()
    {
        await using ServiceProvider provider = await ArrangeAsync();
        await StartingAsync(provider);

        SalaryChangeResult asked = await Resolve<ICompensationService>(provider)
            .RequestAsync(_employeeId, Raise(), Viewer.Everything);

        Assert.True(asked.Succeeded, asked.Outcome.ToString());
        Assert.Equal(SalaryChangeStatus.PendingApproval, asked.Change!.Status);
        Assert.NotNull(asked.Change.ApprovalInstanceId);

        // It carries what they were on, so the approver sees the movement.
        Assert.Equal(450_000m, asked.Change.PreviousAmount);
        Assert.Equal(SalaryPeriod.Monthly, asked.Change.PreviousPeriod);

        CompensationDto? pay = await Resolve<ICompensationService>(provider)
            .ForAsync(_employeeId, Viewer.Everything);

        Assert.Equal(450_000m, pay?.Current?.NewAmount);
        Assert.Equal(asked.Change.Id, pay?.Pending?.Id);
        Assert.Null(pay?.Upcoming);
    }

    [SkippableFact]
    public async Task AnApprovedRaiseThatHasNotStartedIsUpcomingRatherThanCurrent()
    {
        await using ServiceProvider provider = await ArrangeAsync();
        await StartingAsync(provider);

        SalaryChangeResult asked = await Resolve<ICompensationService>(provider)
            .RequestAsync(_employeeId, Raise(startsInDays: 30), Viewer.Everything);

        await SettleAsync(
            provider, asked.Change!.ApprovalInstanceId!.Value, ApprovalStepStatus.Approved);

        Assert.Equal(SalaryChangeStatus.Approved, await StatusAsync(asked.Change.Id));

        CompensationDto? pay = await Resolve<ICompensationService>(provider)
            .ForAsync(_employeeId, Viewer.Everything);

        Assert.Equal(450_000m, pay?.Current?.NewAmount);
        Assert.Equal(600_000m, pay?.Upcoming?.NewAmount);
        Assert.Null(pay?.Pending);
    }

    [SkippableFact]
    public async Task AnApprovedRaiseWhoseDateHasArrivedIsTheirPay()
    {
        await using ServiceProvider provider = await ArrangeAsync();
        await StartingAsync(provider);

        SalaryChangeResult asked = await Resolve<ICompensationService>(provider)
            .RequestAsync(_employeeId, Raise(startsInDays: 0), Viewer.Everything);

        await SettleAsync(
            provider, asked.Change!.ApprovalInstanceId!.Value, ApprovalStepStatus.Approved);

        CompensationDto? pay = await Resolve<ICompensationService>(provider)
            .ForAsync(_employeeId, Viewer.Everything);

        Assert.Equal(600_000m, pay?.Current?.NewAmount);
        Assert.Null(pay?.Upcoming);
    }

    [SkippableFact]
    public async Task ARefusedRaiseNeverBecomesTheirPay()
    {
        await using ServiceProvider provider = await ArrangeAsync();
        await StartingAsync(provider);

        SalaryChangeResult asked = await Resolve<ICompensationService>(provider)
            .RequestAsync(_employeeId, Raise(startsInDays: 0), Viewer.Everything);

        await SettleAsync(
            provider, asked.Change!.ApprovalInstanceId!.Value, ApprovalStepStatus.Rejected);

        Assert.Equal(SalaryChangeStatus.Rejected, await StatusAsync(asked.Change.Id));

        CompensationDto? pay = await Resolve<ICompensationService>(provider)
            .ForAsync(_employeeId, Viewer.Everything);

        Assert.Equal(450_000m, pay?.Current?.NewAmount);
        Assert.Null(pay?.Pending);
    }

    // ── one at a time ────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task ASecondChangeIsRefusedWhileOneIsStillWaiting()
    {
        await using ServiceProvider provider = await ArrangeAsync();
        await StartingAsync(provider);

        Assert.True((await Resolve<ICompensationService>(provider)
            .RequestAsync(_employeeId, Raise(), Viewer.Everything)).Succeeded);

        SalaryChangeResult second = await Resolve<ICompensationService>(provider)
            .RequestAsync(_employeeId, Raise(700_000m), Viewer.Everything);

        Assert.Equal(CompensationOutcome.AlreadyPending, second.Outcome);
    }

    [SkippableFact]
    public async Task WithdrawingTakesItBackAndFreesTheRecord()
    {
        await using ServiceProvider provider = await ArrangeAsync();
        await StartingAsync(provider);

        SalaryChangeResult asked = await Resolve<ICompensationService>(provider)
            .RequestAsync(_employeeId, Raise(), Viewer.Everything);

        SalaryChangeResult withdrawn = await Resolve<ICompensationService>(provider)
            .WithdrawAsync(_employeeId, asked.Change!.Id, Viewer.Everything);

        Assert.True(withdrawn.Succeeded, withdrawn.Outcome.ToString());
        Assert.Equal(SalaryChangeStatus.Withdrawn, await StatusAsync(asked.Change.Id));

        // And a fresh one may be raised, which is the point of withdrawing.
        Assert.True((await Resolve<ICompensationService>(provider)
            .RequestAsync(_employeeId, Raise(700_000m), Viewer.Everything)).Succeeded);
    }

    [SkippableFact]
    public async Task AWithdrawnChangeStaysWithdrawnWhenTheChainSettles()
    {
        await using ServiceProvider provider = await ArrangeAsync();
        await StartingAsync(provider);

        SalaryChangeResult asked = await Resolve<ICompensationService>(provider)
            .RequestAsync(_employeeId, Raise(), Viewer.Everything);

        await Resolve<ICompensationService>(provider)
            .WithdrawAsync(_employeeId, asked.Change!.Id, Viewer.Everything);

        // Cancelling the chain calls the observer straight back. It must not overwrite
        // the withdrawal with the engine's own word for the same thing.
        Assert.Equal(SalaryChangeStatus.Withdrawn, await StatusAsync(asked.Change.Id));
    }

    [SkippableFact]
    public async Task ADecidedChangeCannotBeWithdrawn()
    {
        await using ServiceProvider provider = await ArrangeAsync();
        await StartingAsync(provider);

        SalaryChangeResult asked = await Resolve<ICompensationService>(provider)
            .RequestAsync(_employeeId, Raise(), Viewer.Everything);

        await SettleAsync(
            provider, asked.Change!.ApprovalInstanceId!.Value, ApprovalStepStatus.Approved);

        ActAs(provider, _managerUserId);

        SalaryChangeResult late = await Resolve<ICompensationService>(provider)
            .WithdrawAsync(_employeeId, asked.Change.Id, Viewer.Everything);

        Assert.Equal(CompensationOutcome.NotPending, late.Outcome);
    }

    // ── what is refused outright ─────────────────────────────────────────────

    [SkippableTheory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task AnAmountThatIsNotMoneyIsRefused(decimal amount)
    {
        await using ServiceProvider provider = await ArrangeAsync();

        SalaryChangeResult asked = await Resolve<ICompensationService>(provider)
            .RequestAsync(_employeeId, Raise(amount), Viewer.Everything);

        Assert.Equal(CompensationOutcome.AmountNotPositive, asked.Outcome);
    }

    // The one door left for somebody already on the system.
    //
    // There is deliberately no backfill, so everybody who joined before any of this
    // existed has no history at all — and intake is the only other place a starting
    // salary is written. Without this, HR opens an existing employee's pay screen,
    // sees nothing recorded, and has no way at all to put it right.
    [SkippableFact]
    public async Task AStartingSalaryCanBeRaisedForSomebodyWithNoneRecorded()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        SalaryChangeResult asked = await Resolve<ICompensationService>(provider)
            .RequestAsync(
                _employeeId,
                Raise(changeType: SalaryChangeType.Starting, startsInDays: -365),
                Viewer.Everything);

        Assert.True(asked.Succeeded, asked.Outcome.ToString());
        Assert.Equal(SalaryChangeType.Starting, asked.Change!.ChangeType);

        // Nothing came before it, which is the whole reason it was allowed.
        Assert.Null(asked.Change.PreviousAmount);
    }

    // "Starting" is the figure they were hired on, and only ever the first entry. One
    // raised against a record that already has history would land after changes that
    // already happened and leave it claiming they started twice, on different money.
    [SkippableFact]
    public async Task AStartingSalaryCannotBeRaisedOverHistoryThatExists()
    {
        await using ServiceProvider provider = await ArrangeAsync();
        await StartingAsync(provider);

        SalaryChangeResult asked = await Resolve<ICompensationService>(provider)
            .RequestAsync(
                _employeeId,
                Raise(changeType: SalaryChangeType.Starting),
                Viewer.Everything);

        Assert.Equal(CompensationOutcome.NotAStartingSalary, asked.Outcome);
    }

    [SkippableFact]
    public async Task ARaiseCannotStartBeforeTheFigureItReplaces()
    {
        await using ServiceProvider provider = await ArrangeAsync();
        await StartingAsync(provider, startedDaysAgo: 30);

        SalaryChangeResult asked = await Resolve<ICompensationService>(provider)
            .RequestAsync(_employeeId, Raise(startsInDays: -60), Viewer.Everything);

        Assert.Equal(CompensationOutcome.EffectiveBeforeCurrent, asked.Outcome);
    }

    // ── who may see it ───────────────────────────────────────────────────────

    [SkippableFact]
    public async Task SomebodyOutsideTheViewersReachIsNotThere()
    {
        await using ServiceProvider provider = await ArrangeAsync();
        await StartingAsync(provider);

        // A viewer who reaches only themselves cannot read a colleague's pay by
        // guessing their id — the same answer as an employee who does not exist.
        CompensationDto? pay = await Resolve<ICompensationService>(provider)
            .ForAsync(_employeeId, Viewer.Themselves(_managerId));

        Assert.Null(pay);
    }

    [SkippableFact]
    public async Task TheCompanyListCarriesEveryoneTheViewerMaySee()
    {
        await using ServiceProvider provider = await ArrangeAsync();
        await StartingAsync(provider);

        PagedResult<CompensationRecordDto> page = await Resolve<ICompensationService>(provider)
            .ListAsync(new PagedQuery(), Viewer.Everything);

        Assert.Equal(2, page.TotalItems);

        CompensationRecordDto paid = page.Items.Single(row => row.EmployeeId == _employeeId);

        Assert.Equal("Bola Okafor", paid.EmployeeName);
        Assert.Equal("Engineering", paid.DepartmentName);
        Assert.Equal(450_000m, paid.Changes.Single().NewAmount);

        // The colleague with nothing recorded is still a row: the screen is a list of
        // people, and leaving them out would read as "has no pay" rather than "no pay
        // recorded yet".
        Assert.Empty(page.Items.Single(row => row.EmployeeId == _managerId).Changes);
    }

    // ── their own view ───────────────────────────────────────────────────────

    [SkippableFact]
    public async Task TheirOwnHistoryLeavesOutARaiseThatWasRefused()
    {
        await using ServiceProvider provider = await ArrangeAsync();
        await StartingAsync(provider);

        SalaryChangeResult asked = await Resolve<ICompensationService>(provider)
            .RequestAsync(_employeeId, Raise(startsInDays: 0), Viewer.Everything);

        await SettleAsync(
            provider, asked.Change!.ApprovalInstanceId!.Value, ApprovalStepStatus.Rejected);

        ActAs(provider, _employeeUserId);

        MyCompensationDto? mine = await Resolve<ICompensationService>(provider).MineAsync();

        Assert.Equal(450_000m, mine?.Current?.NewAmount);
        Assert.Equal(450_000m, Assert.Single(mine!.History).NewAmount);
    }

    // HR sees the refusal. It is part of what happened to the record, and a company
    // that cannot see "we asked and Finance said no" cannot see its own pay decisions.
    [SkippableFact]
    public async Task TheHrHistoryKeepsTheRefusal()
    {
        await using ServiceProvider provider = await ArrangeAsync();
        await StartingAsync(provider);

        SalaryChangeResult asked = await Resolve<ICompensationService>(provider)
            .RequestAsync(_employeeId, Raise(startsInDays: 0), Viewer.Everything);

        await SettleAsync(
            provider, asked.Change!.ApprovalInstanceId!.Value, ApprovalStepStatus.Rejected);

        IReadOnlyList<SalaryChangeDto>? history = await Resolve<ICompensationService>(provider)
            .HistoryAsync(_employeeId, Viewer.Everything);

        Assert.Equal(2, history?.Count);
        Assert.Contains(history!, change => change.Status == SalaryChangeStatus.Rejected);
    }

    [SkippableFact]
    public async Task TheRequesterIsNamedOnTheChange()
    {
        await using ServiceProvider provider = await ArrangeAsync();
        await StartingAsync(provider);

        SalaryChangeResult asked = await Resolve<ICompensationService>(provider)
            .RequestAsync(_employeeId, Raise(), Viewer.Everything);

        Assert.Equal(_managerUserId, asked.Change?.RequestedByUserId);
        Assert.Equal("cara Okafor", asked.Change?.RequestedByName);
    }
}
