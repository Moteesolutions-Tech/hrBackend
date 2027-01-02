using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Common;
using Motee.Application.Offboarding;
using Motee.Domain.Common;
using Motee.Domain.Employees;
using Motee.Domain.Offboarding;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Persistence;

namespace Motee.Tests.Integration;

// The lifecycle rules are tested without a database in OffboardingLifecycleTests. These
// cover what a transition *means*: an exit record that says someone left while the
// employee row still says Active is worse than no record at all.
[Collection(PostgresCollection.Name)]
public class OffboardingServiceTests(PostgresFixture fixture)
{
    private Guid _tenantId;
    private Guid _employeeId;

    private async Task<ServiceProvider> ArrangeAsync(
        EmployeeStatus status = EmployeeStatus.Active)
    {
        await fixture.ResetAsync();

        _tenantId = Guid.NewGuid();
        _employeeId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext())
        {
            seed.Tenants.Add(new Tenant
            {
                Id = _tenantId,
                Name = "Acme",
                Slug = $"acme-{_tenantId:N}",
                CountryCode = CountryCode.Nigeria,

                // No handover rule, because these are tests about the exit lifecycle.
                // Ada is an Analyst, which the default rule catches — leaving it on would
                // mean every test that completes an exit was also testing the handover
                // gate, and failing on it. That gate has its own suite.
                Settings = new TenantSettings
                {
                    HandoverPolicy = new HandoverPolicy { JobTitleWords = [] },
                },
            });

            await seed.SaveChangesAsync();
        }

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.Employees.Add(new Employee
            {
                Id = _employeeId,
                TenantId = _tenantId,
                FirstName = "Ada",
                LastName = "Okafor",
                Email = "ada@acme.com",
                JobTitle = "Analyst",
                Status = status,
                OnboardingMethod = OnboardingMethod.Manual,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });

            await seed.SaveChangesAsync();
        }

        ServiceProvider provider = fixture.BuildProvider();
        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;

        return provider;
    }

    private static IOffboardingService Service(ServiceProvider provider) =>
        provider.CreateScope().ServiceProvider.GetRequiredService<IOffboardingService>();

    private async Task<EmployeeStatus> EmployeeStatusAsync()
    {
        await using MoteeDbContext context = fixture.CreateContext(_tenantId);

        return (await context.Employees.FirstAsync(employee => employee.Id == _employeeId)).Status;
    }

    // Signs the provider in as the account behind an employee. employeeId null is the
    // owner's shape: an account on the company that is nobody on the payroll.
    private async Task ActAsync(ServiceProvider provider, Guid? employeeId)
    {
        Guid userId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.Users.Add(new Infrastructure.Identity.ApplicationUser
            {
                Id = userId,
                FirstName = "Signed",
                LastName = "In",
                Email = $"user-{userId:N}@acme.com",
                NormalizedEmail = $"USER-{userId:N}@ACME.COM",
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
        }

        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            userId.ToString();
    }

    private Task<OffboardingResult> InitiateAsync(IOffboardingService service) =>
        service.InitiateAsync(new InitiateOffboardingRequest
        {
            EmployeeId = _employeeId,
            ExitReason = ExitReason.Resignation,
            LastWorkingDate = new DateOnly(2026, 9, 30),
            Notes = "Moving abroad",
        });

    // The account behind the leaver. Deliberately not ActAsync, which signs the provider
    // in as whoever it seeds: HR completes somebody else's exit, and the unique index on
    // tenant_memberships.employee_id gives the leaver exactly one membership to take.
    private async Task<Guid> LeaversAccountAsync()
    {
        Guid userId = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.Users.Add(new Infrastructure.Identity.ApplicationUser
        {
            Id = userId,
            FirstName = "Ada",
            LastName = "Okafor",
            Email = $"leaver-{userId:N}@acme.com",
            NormalizedEmail = $"LEAVER-{userId:N}@ACME.COM",
            EmailConfirmed = true,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        seed.TenantMemberships.Add(new TenantMembership
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            TenantId = _tenantId,
            EmployeeId = _employeeId,
            Status = MembershipStatus.Active,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();

        return userId;
    }

    private async Task<TenantMembership> MembershipAsync(Guid userId)
    {
        await using MoteeDbContext context = fixture.CreateContext(_tenantId);

        return await context.TenantMemberships
            .IgnoreQueryFilters()
            .FirstAsync(membership => membership.UserId == userId);
    }

    // A leaver can see their own exit — what they have to hand back, when the interview
    // is, whether their documents are ready. Every one of those screens previously
    // needed the HR permission, which meant giving a departing analyst the list of
    // everybody else who is leaving.
    [SkippableFact]
    public async Task TheLeaverSeesTheirOwnExit()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await InitiateAsync(Service(provider));
        await ActAsync(provider, _employeeId);

        MyOffboardingDto mine = (await Service(provider).MineAsync())!;

        Assert.Equal(new DateOnly(2026, 9, 30), mine.LastWorkingDate);
        Assert.Equal(ExitReason.Resignation, mine.ExitReason);
        Assert.NotEmpty(mine.Clearance);
    }

    // HR's record about somebody is not the same as their copy of it. Exit interview
    // notes, the internal note behind the decision and whether they said they would
    // recommend the company are the company's; handing them back to the subject is how
    // an exit interview stops being worth running.
    [SkippableFact]
    public async Task TheLeaversCopyCarriesNoneOfHrsNotes()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid recordId = (await InitiateAsync(Service(provider))).Record!.Id;

        await Service(provider).CompleteExitInterviewAsync(
            recordId,
            notes: "Says the manager was the reason.",
            wouldRecommend: false);

        await ActAsync(provider, _employeeId);

        MyOffboardingDto mine = (await Service(provider).MineAsync())!;

        // The fact of the interview, never its content.
        Assert.NotNull(mine.ExitInterviewCompletedAt);

        Assert.DoesNotContain(
            nameof(OffboardingDto.ExitInterviewNotes),
            typeof(MyOffboardingDto).GetProperties().Select(property => property.Name));

        Assert.DoesNotContain(
            nameof(OffboardingDto.ExitInterviewWouldRecommend),
            typeof(MyOffboardingDto).GetProperties().Select(property => property.Name));

        Assert.DoesNotContain(
            nameof(OffboardingDto.Notes),
            typeof(MyOffboardingDto).GetProperties().Select(property => property.Name));
    }

    // Most people are not leaving, and that is an answer rather than a missing row.
    [SkippableFact]
    public async Task SomebodyWhoIsNotLeavingHasNoExitRecord()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ActAsync(provider, _employeeId);

        Assert.Null(await Service(provider).MineAsync());
    }

    // The owner runs the company rather than working there, so they have no exit of
    // their own. Null rather than somebody else's record.
    [SkippableFact]
    public async Task AnAccountWithNoEmployeeRecordHasNoExit()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await InitiateAsync(Service(provider));
        await ActAsync(provider, employeeId: null);

        Assert.Null(await Service(provider).MineAsync());
    }

    [SkippableFact]
    public async Task InitiatingCreatesTheStandardChecklistAndMarksThemLeaving()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        OffboardingResult result = await InitiateAsync(Service(provider));

        Assert.True(result.Succeeded);
        Assert.Equal(OffboardingStatus.Pending, result.Record!.Status);

        // Seven items, in the order they should be worked.
        Assert.Equal(7, result.Record.Clearance.Count);
        Assert.Equal("Acknowledge resignation", result.Record.Clearance[0].Label);
        Assert.All(result.Record.Clearance, item => Assert.False(item.Completed));

        // Notice served is a change to their employment, visible on the employee record
        // rather than only inside this module.
        Assert.Equal(EmployeeStatus.Offboarding, await EmployeeStatusAsync());
    }

    // The response carries what may happen next, so the client never keeps its own copy
    // of the rules and cannot enable a button the backend then refuses.
    [SkippableFact]
    public async Task TheRecordSaysWhichActionsAreAvailable()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        OffboardingResult result = await InitiateAsync(Service(provider));

        Assert.Contains(OffboardingAction.Approve, result.Record!.AvailableActions);
        Assert.Contains(OffboardingAction.Disapprove, result.Record.AvailableActions);
        Assert.DoesNotContain(OffboardingAction.Complete, result.Record.AvailableActions);
    }

    // One person, one live exit. Two would mean two exit dates and two checklists, and
    // payroll would have to guess which to pay against.
    [SkippableFact]
    public async Task ASecondLiveExitIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await InitiateAsync(Service(provider));

        OffboardingResult second = await InitiateAsync(Service(provider));

        Assert.Equal(OffboardingOutcome.AlreadyOffboarding, second.Outcome);
    }

    [SkippableFact]
    public async Task TurningDownAnExitNeedsAReason()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await InitiateAsync(Service(provider))).Record!.Id;

        OffboardingResult refused = await Service(provider)
            .ApplyAsync(id, OffboardingAction.Disapprove);

        Assert.Equal(OffboardingOutcome.ReasonRequired, refused.Outcome);

        OffboardingResult withReason = await Service(provider)
            .ApplyAsync(id, OffboardingAction.Disapprove, "Retention offer accepted");

        Assert.True(withReason.Succeeded);
        Assert.Equal("Retention offer accepted", withReason.Record!.DecisionReason);
    }

    // "The exit was turned down. The employee stays" is what the status means, and
    // nothing was making the employee's own row say it: they sat at Offboarding for
    // good — on the leavers list, out of the headcount, with no screen able to undo it.
    [SkippableFact]
    public async Task TurningDownAnExitPutsThePersonBackInPost()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await InitiateAsync(Service(provider))).Record!.Id;

        Assert.Equal(EmployeeStatus.Offboarding, await StatusAsync());

        Assert.True((await Service(provider)
            .ApplyAsync(id, OffboardingAction.Disapprove, "Retention offer accepted"))
            .Succeeded);

        Assert.Equal(EmployeeStatus.Active, await StatusAsync());
    }

    // And so does deleting the record outright. Removing the only thing that said they
    // were leaving, while leaving them marked as leaving, is a state nothing in the
    // system can explain.
    [SkippableFact]
    public async Task DeletingAnOpenExitPutsThePersonBackToo()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await InitiateAsync(Service(provider))).Record!.Id;

        Assert.Equal(
            OffboardingOutcome.Succeeded, await Service(provider).DeleteAsync(id));

        Assert.Equal(EmployeeStatus.Active, await StatusAsync());
    }

    // Recording the interview and ticking its checklist item are one fact. Expecting HR
    // to do both left every completed exit holding an outstanding step.
    [SkippableFact]
    public async Task RecordingTheExitInterviewTicksItsChecklistItem()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await InitiateAsync(Service(provider))).Record!.Id;

        await Service(provider).ApplyAsync(id, OffboardingAction.Approve);

        OffboardingResult held = await Service(provider)
            .CompleteExitInterviewAsync(id, "Leaving for a shorter commute.", true);

        Assert.True(held.Succeeded);
        Assert.NotNull(held.Record!.ExitInterviewCompletedAt);

        ClearanceItemDto step = held.Record.Clearance
            .Single(item => item.Label == DefaultClearance.ExitInterview);

        Assert.True(step.Completed);
        Assert.NotNull(step.CompletedAt);
    }

    // The register's interview column. Without the date on the row it could say an
    // interview was outstanding and never when it is, so the column was unrenderable.
    [SkippableFact]
    public async Task TheRegisterRowCarriesTheInterviewDates()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await InitiateAsync(Service(provider))).Record!.Id;

        DateTimeOffset booked = new(2026, 4, 20, 9, 0, 0, TimeSpan.Zero);

        await Service(provider).ScheduleExitInterviewAsync(id, booked);

        OffboardingListItemDto row = (await Service(provider)
            .ListAsync(new OffboardingQuery())).Items.Single();

        Assert.Equal(booked, row.ExitInterviewScheduledAt);
        Assert.Null(row.ExitInterviewCompletedAt);

        await Service(provider).CompleteExitInterviewAsync(id, null);

        Assert.NotNull((await Service(provider).ListAsync(new OffboardingQuery()))
            .Items.Single().ExitInterviewCompletedAt);
    }

    private async Task<EmployeeStatus> StatusAsync()
    {
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        return (await read.Employees.SingleAsync(row => row.Id == _employeeId)).Status;
    }

    // Ticking the first item is what moves an approved exit into clearance. Otherwise
    // InProgress is a state nothing ever enters.
    [SkippableFact]
    public async Task TheFirstClearanceTickStartsTheClearance()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await InitiateAsync(Service(provider))).Record!.Id;

        OffboardingResult approved = await Service(provider)
            .ApplyAsync(id, OffboardingAction.Approve);

        Assert.Equal(OffboardingStatus.Approved, approved.Record!.Status);

        OffboardingResult ticked = await Service(provider).CompleteClearanceAsync(
            id, approved.Record.Clearance[0].Id, "Acknowledged by email");

        Assert.Equal(OffboardingStatus.InProgress, ticked.Record!.Status);
        Assert.True(ticked.Record.Clearance[0].Completed);
        Assert.NotNull(ticked.Record.Clearance[0].CompletedAt);
        Assert.NotNull(ticked.Record.Clearance[0].CompletedByUserId);
    }

    // The point of the whole record: they have gone, and every report reads that from
    // the employee row rather than from this module.
    [SkippableFact]
    public async Task CompletingMarksThemInactiveWithTheirLeavingDate()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await InitiateAsync(Service(provider))).Record!.Id;

        await Service(provider).ApplyAsync(id, OffboardingAction.Approve);
        await Service(provider).ApplyAsync(id, OffboardingAction.Complete);

        Assert.Equal(EmployeeStatus.Inactive, await EmployeeStatusAsync());

        await using MoteeDbContext context = fixture.CreateContext(_tenantId);
        Employee employee = await context.Employees.FirstAsync(candidate => candidate.Id == _employeeId);

        Assert.Equal(new DateOnly(2026, 9, 30), employee.DateOfLeaving);
    }

    // Notice withdrawn: they are staying, and the employee row has to say so.
    [SkippableFact]
    public async Task ReactivatingPutsThemBackToActive()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await InitiateAsync(Service(provider))).Record!.Id;

        await Service(provider).ApplyAsync(id, OffboardingAction.Approve);

        OffboardingResult reactivated = await Service(provider)
            .ApplyAsync(id, OffboardingAction.Reactivate);

        Assert.Equal(OffboardingStatus.Reactivated, reactivated.Record!.Status);
        Assert.NotNull(reactivated.Record.ReactivatedAt);
        Assert.Equal(EmployeeStatus.Active, await EmployeeStatusAsync());
    }

    // Once they have gone, no button undoes it — and because reactivating is refused,
    // the employee row can never disagree with the exit record.
    [SkippableFact]
    public async Task ADepartureCannotBeUndone()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await InitiateAsync(Service(provider))).Record!.Id;

        await Service(provider).ApplyAsync(id, OffboardingAction.Approve);
        await Service(provider).ApplyAsync(id, OffboardingAction.Complete);

        OffboardingResult undo = await Service(provider)
            .ApplyAsync(id, OffboardingAction.Reactivate);

        Assert.Equal(OffboardingOutcome.NotAllowed, undo.Outcome);
        Assert.Equal(EmployeeStatus.Inactive, await EmployeeStatusAsync());
    }

    // Cutting access while the resignation is still being decided is a decision taken
    // by accident.
    [SkippableFact]
    public async Task AccessCannotBeRevokedBeforeTheExitIsAgreed()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await InitiateAsync(Service(provider))).Record!.Id;

        Assert.Equal(
            OffboardingOutcome.NotAllowed,
            (await Service(provider).RevokeAccessAsync(id)).Outcome);

        await Service(provider).ApplyAsync(id, OffboardingAction.Approve);

        OffboardingResult revoked = await Service(provider).RevokeAccessAsync(id);

        Assert.True(revoked.Succeeded);
        Assert.NotNull(revoked.Record!.SystemAccessRevokedAt);
    }

    // A completed exit is the record of somebody leaving. Deleting it would erase why
    // they went and what was returned, which is the one thing this table exists for.
    [SkippableFact]
    public async Task ACompletedExitCannotBeDeleted()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await InitiateAsync(Service(provider))).Record!.Id;

        await Service(provider).ApplyAsync(id, OffboardingAction.Approve);
        await Service(provider).ApplyAsync(id, OffboardingAction.Complete);

        Assert.Equal(OffboardingOutcome.NotAllowed, await Service(provider).DeleteAsync(id));
    }

    // Editing the exit date of a departure that already happened rewrites what payroll
    // acted on.
    [SkippableFact]
    public async Task AFinishedRecordCannotBeEdited()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await InitiateAsync(Service(provider))).Record!.Id;

        await Service(provider).ApplyAsync(id, OffboardingAction.Approve);
        await Service(provider).ApplyAsync(id, OffboardingAction.Complete);

        OffboardingResult edited = await Service(provider).UpdateAsync(id, new UpdateOffboardingRequest
        {
            ExitReason = ExitReason.Redundancy,
            LastWorkingDate = new DateOnly(2026, 12, 31),
        });

        Assert.Equal(OffboardingOutcome.NotAllowed, edited.Outcome);
    }

    [SkippableFact]
    public async Task ClearanceOnARefusedExitIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        OffboardingDto record = (await InitiateAsync(Service(provider))).Record!;

        await Service(provider).ApplyAsync(
            record.Id, OffboardingAction.Disapprove, "Retention offer accepted");

        OffboardingResult ticked = await Service(provider)
            .CompleteClearanceAsync(record.Id, record.Clearance[0].Id);

        Assert.Equal(OffboardingOutcome.NotAllowed, ticked.Outcome);
    }

    [SkippableFact]
    public async Task StatsCountWhatHrChases()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await InitiateAsync(Service(provider));

        OffboardingStatsDto stats = await Service(provider).StatsAsync();

        Assert.Equal(1, stats.Total);
        Assert.Equal(1, stats.Pending);

        // Still leaving, and seven items outstanding.
        Assert.Equal(1, stats.ClearancePending);
        Assert.Equal(0, stats.Completed);
    }

    // Completing an exit used to mark the employee row Inactive and leave the account
    // able to sign in with the password it always had. The employee row is HR's record
    // of somebody; the membership is the door they come through.
    [SkippableFact]
    public async Task CompletingTheExitClosesTheirAccountAtThisCompany()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid userId = await LeaversAccountAsync();
        Guid id = (await InitiateAsync(Service(provider))).Record!.Id;

        await Service(provider).ApplyAsync(id, OffboardingAction.Approve);
        await Service(provider).ApplyAsync(id, OffboardingAction.Complete);

        TenantMembership membership = await MembershipAsync(userId);

        Assert.Equal(MembershipStatus.Suspended, membership.Status);
        Assert.False(TenantMemberships.CanSignIn(membership));
        Assert.NotNull(membership.StatusChangedAt);
        Assert.NotNull(membership.StatusReason);
    }

    // "Revoke system access" that leaves the password working is a button that lies.
    [SkippableFact]
    public async Task RevokingSystemAccessAlsoBarsSignIn()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid userId = await LeaversAccountAsync();
        Guid id = (await InitiateAsync(Service(provider))).Record!.Id;

        await Service(provider).ApplyAsync(id, OffboardingAction.Approve);
        await Service(provider).RevokeAccessAsync(id);

        TenantMembership membership = await MembershipAsync(userId);

        Assert.Equal(MembershipStatus.Suspended, membership.Status);
        Assert.False(TenantMemberships.CanSignIn(membership));
    }

    // Notice withdrawn after access was already cut: they are staying, so the door has
    // to reopen. Otherwise cancelling a resignation leaves somebody employed and locked
    // out, with nothing on the exit record to explain why.
    [SkippableFact]
    public async Task ReactivatingReopensTheirAccount()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid userId = await LeaversAccountAsync();
        Guid id = (await InitiateAsync(Service(provider))).Record!.Id;

        await Service(provider).ApplyAsync(id, OffboardingAction.Approve);
        await Service(provider).RevokeAccessAsync(id);
        await Service(provider).ApplyAsync(id, OffboardingAction.Reactivate);

        TenantMembership membership = await MembershipAsync(userId);

        Assert.Equal(MembershipStatus.Active, membership.Status);
        Assert.True(TenantMemberships.CanSignIn(membership));
        Assert.Null(membership.StatusReason);
    }

    // A membership barred for a reason of its own is not offboarding's to lift. Somebody
    // locked while an investigation runs, who then withdraws their notice, stays locked
    // until an administrator says otherwise.
    [SkippableFact]
    public async Task ReactivatingLeavesAnInvestigationLockAlone()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid userId = await LeaversAccountAsync();
        Guid id = (await InitiateAsync(Service(provider))).Record!.Id;

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            TenantMembership locked = await seed.TenantMemberships
                .IgnoreQueryFilters()
                .FirstAsync(membership => membership.UserId == userId);

            locked.Status = MembershipStatus.Locked;
            locked.StatusReason = "Under investigation";

            await seed.SaveChangesAsync();
        }

        await Service(provider).ApplyAsync(id, OffboardingAction.Approve);
        await Service(provider).ApplyAsync(id, OffboardingAction.Reactivate);

        TenantMembership membership = await MembershipAsync(userId);

        Assert.Equal(MembershipStatus.Locked, membership.Status);
        Assert.Equal("Under investigation", membership.StatusReason);
    }

    // ── which version you are looking at ──

    private static UpdateOffboardingRequest Amend(
        DateOnly lastWorkingDate,
        string? rowVersion = null) => new()
    {
        ExitReason = ExitReason.Resignation,
        LastWorkingDate = lastWorkingDate,
        Notes = "Moving abroad",
        RowVersion = rowVersion,
    };

    [SkippableFact]
    public async Task AnExitSaysWhichVersionYouAreLookingAt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        OffboardingDto created = (await InitiateAsync(Service(provider))).Record!;

        Assert.False(string.IsNullOrWhiteSpace(created.RowVersion));

        // On the register as well as the single read, because the exit form opens from a
        // register row without loading the record again.
        OffboardingListItemDto listed = Assert.Single(
            (await Service(provider).ListAsync(new OffboardingQuery())).Items);

        Assert.Equal(created.RowVersion, listed.RowVersion);
        Assert.Equal(
            created.RowVersion,
            (await Service(provider).GetAsync(created.Id))!.RowVersion);
    }

    // The exit date is what payroll and IT act on, so a save that quietly put back the
    // old one is somebody being paid or cut off on the wrong day.
    [SkippableFact]
    public async Task SavingAnExitAgainstAVersionThatHasMovedOnIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        OffboardingDto created = (await InitiateAsync(Service(provider))).Record!;

        // Somebody else gets there first.
        OffboardingResult theirs = await Service(provider).UpdateAsync(
            created.Id, Amend(new DateOnly(2026, 10, 31), created.RowVersion));

        Assert.True(theirs.Succeeded, theirs.Outcome.ToString());
        Assert.NotEqual(created.RowVersion, theirs.Record!.RowVersion);

        // And the form that was open before they did.
        Assert.Equal(
            OffboardingOutcome.StaleVersion,
            (await Service(provider).UpdateAsync(
                created.Id, Amend(new DateOnly(2026, 8, 31), created.RowVersion))).Outcome);

        // Their date stands.
        Assert.Equal(
            new DateOnly(2026, 10, 31),
            (await Service(provider).GetAsync(created.Id))!.LastWorkingDate);
    }

    [SkippableFact]
    public async Task AnExitSaveWithNoVersionIsStillAccepted()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        OffboardingDto created = (await InitiateAsync(Service(provider))).Record!;

        Assert.True(
            (await Service(provider).UpdateAsync(created.Id, Amend(new DateOnly(2026, 10, 31))))
                .Succeeded);
    }

    // ── Rehire decision ──────────────────────────────────────────────────────

    // The point of the field: it is answered once the person has gone, which is when
    // every other write to the record is refused.
    [SkippableFact]
    public async Task WhetherWeWouldRehireIsRecordedAfterTheExitHasCompleted()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();
        await ActAsync(provider, null);

        Guid id = (await InitiateAsync(Service(provider))).Record!.Id;

        await Service(provider).ApplyAsync(id, OffboardingAction.Approve);
        await Service(provider).ApplyAsync(id, OffboardingAction.Complete);

        OffboardingResult decided = await Service(provider).DecideRehireAsync(
            id,
            new RehireDecisionRequest { Eligible = true, Note = "Strong analyst, left well." });

        Assert.True(decided.Succeeded, decided.Outcome.ToString());
        Assert.True(decided.Record!.RehireEligible);
        Assert.Equal("Strong analyst, left well.", decided.Record.RehireNote);
        Assert.NotNull(decided.Record.RehireDecidedByUserId);
        Assert.NotNull(decided.Record.RehireDecidedAt);
        Assert.Equal(OffboardingStatus.Completed, decided.Record.Status);
    }

    // A no with no reason is a decision nobody can defend when it is challenged, and it
    // will be: this is the field that keeps somebody out of every future vacancy.
    [SkippableFact]
    public async Task SayingNoWithoutAReasonIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await InitiateAsync(Service(provider))).Record!.Id;

        Assert.Equal(
            OffboardingOutcome.ReasonRequired,
            (await Service(provider).DecideRehireAsync(
                id, new RehireDecisionRequest { Eligible = false })).Outcome);

        Assert.Equal(
            OffboardingOutcome.ReasonRequired,
            (await Service(provider).DecideRehireAsync(
                id, new RehireDecisionRequest { Eligible = false, Note = "   " })).Outcome);

        Assert.Null((await Service(provider).GetAsync(id))!.RehireEligible);
    }

    [SkippableFact]
    public async Task SayingNoWithAReasonIsRecorded()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await InitiateAsync(Service(provider))).Record!.Id;

        OffboardingResult decided = await Service(provider).DecideRehireAsync(
            id,
            new RehireDecisionRequest { Eligible = false, Note = "Gross misconduct finding." });

        Assert.True(decided.Succeeded, decided.Outcome.ToString());
        Assert.False(decided.Record!.RehireEligible);
        Assert.Equal("Gross misconduct finding.", decided.Record.RehireNote);
    }

    // Yes needs no essay. Demanding one would get "n/a" typed into every box, which is
    // worse than an empty column because it reads as an answer.
    [SkippableFact]
    public async Task SayingYesNeedsNoReason()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await InitiateAsync(Service(provider))).Record!.Id;

        OffboardingResult decided = await Service(provider).DecideRehireAsync(
            id, new RehireDecisionRequest { Eligible = true });

        Assert.True(decided.Succeeded, decided.Outcome.ToString());
        Assert.True(decided.Record!.RehireEligible);
        Assert.Null(decided.Record.RehireNote);
    }

    // Three states, not two. Cleared back to undecided, the attribution goes with it:
    // a record at "nobody has decided" that still names a decider is a contradiction
    // somebody will read as a decision.
    [SkippableFact]
    public async Task TheAnswerCanBeTakenBackToUndecided()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();
        await ActAsync(provider, null);

        Guid id = (await InitiateAsync(Service(provider))).Record!.Id;

        await Service(provider).DecideRehireAsync(
            id, new RehireDecisionRequest { Eligible = false, Note = "Recorded in error." });

        OffboardingResult cleared = await Service(provider).DecideRehireAsync(
            id, new RehireDecisionRequest { Eligible = null });

        Assert.True(cleared.Succeeded, cleared.Outcome.ToString());
        Assert.Null(cleared.Record!.RehireEligible);
        Assert.Null(cleared.Record.RehireNote);
        Assert.Null(cleared.Record.RehireDecidedByUserId);
        Assert.Null(cleared.Record.RehireDecidedAt);
    }

    // Nobody decides whether they would take back somebody who never left. The exit was
    // withdrawn, the person is still employed here, and the answer would sit on their
    // file where they cannot see it and nothing would ever read it.
    [SkippableFact]
    public async Task AWithdrawnExitTakesNoRehireDecision()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await InitiateAsync(Service(provider))).Record!.Id;

        await Service(provider).ApplyAsync(id, OffboardingAction.Approve);
        await Service(provider).ApplyAsync(id, OffboardingAction.Reactivate);

        Assert.Equal(
            OffboardingOutcome.NotAllowed,
            (await Service(provider).DecideRehireAsync(
                id, new RehireDecisionRequest { Eligible = true })).Outcome);
    }

    [SkippableFact]
    public async Task ARefusedExitTakesNoRehireDecisionEither()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await InitiateAsync(Service(provider))).Record!.Id;

        await Service(provider).ApplyAsync(
            id, OffboardingAction.Disapprove, "Retention offer accepted");

        Assert.Equal(
            OffboardingOutcome.NotAllowed,
            (await Service(provider).DecideRehireAsync(
                id, new RehireDecisionRequest { Eligible = false, Note = "No" })).Outcome);
    }

    [SkippableFact]
    public async Task ARehireDecisionAgainstNoRecordIsNotFound()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            OffboardingOutcome.NotFound,
            (await Service(provider).DecideRehireAsync(
                Guid.NewGuid(), new RehireDecisionRequest { Eligible = true })).Outcome);
    }

    // The leaver's own copy carries none of it. The same rule as the interview notes:
    // what the company decided about re-employing them is written about them and is not
    // theirs to read off their own exit.
    [SkippableFact]
    public async Task TheLeaversOwnCopyNeverCarriesTheRehireDecision()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await InitiateAsync(Service(provider))).Record!.Id;

        await Service(provider).DecideRehireAsync(
            id, new RehireDecisionRequest { Eligible = false, Note = "Gross misconduct." });

        Guid leaver = await LeaversAccountAsync();
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            leaver.ToString();

        MyOffboardingDto? mine = await Service(provider).MineAsync();

        Assert.NotNull(mine);

        // Not an assertion about a value but about the shape: there is nowhere on it to
        // put the decision, and this fails to compile the day somebody adds one.
        Assert.DoesNotContain(
            "Rehire",
            string.Join(
                ",",
                typeof(MyOffboardingDto).GetProperties().Select(property => property.Name)),
            StringComparison.Ordinal);
    }

    // Recruitment's question: who have we said we would take back. The filter is the
    // reason the answer is on the register row as well as the record.
    [SkippableFact]
    public async Task TheRegisterFiltersByTheRehireAnswer()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await InitiateAsync(Service(provider))).Record!.Id;

        await Service(provider).DecideRehireAsync(
            id, new RehireDecisionRequest { Eligible = true });

        PagedResult<OffboardingListItemDto> welcome = await Service(provider).ListAsync(
            new OffboardingQuery { RehireEligible = true });

        OffboardingListItemDto row = Assert.Single(welcome.Items);

        Assert.Equal(id, row.Id);
        Assert.True(row.RehireEligible);

        Assert.Empty(
            (await Service(provider).ListAsync(new OffboardingQuery { RehireEligible = false }))
                .Items);
    }
}
