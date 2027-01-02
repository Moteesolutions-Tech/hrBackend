using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Relations;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Domain.Identity;
using Motee.Domain.Notifications;
using Motee.Domain.Relations;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Identity;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// Telling the two people an employee relations case is run by and for.
//
// Reported alongside the help desk: the case owner was never told a case was theirs, and
// the person who raised a grievance never heard that it had gone anywhere.
//
// The rule these tests exist to protect is the one about who is *not* told. The employee
// a case is about hears nothing from this side — telling somebody a disciplinary case has
// been opened against them is a decision with a process attached, and it waits for B36.
// Ada runs the case, Ben raised it, Chidi is the person it is about, and Chidi's bell
// stays empty throughout.
//
// Pinned to 2 January 2027.
[Collection(PostgresCollection.Name)]
public class CaseNoticeTests(PostgresFixture fixture)
{
    private static readonly DateOnly Pinned = new(2027, 1, 2);

    private readonly MovableClock _clock = new(
        new DateTimeOffset(Pinned.ToDateTime(new TimeOnly(9, 0)), TimeSpan.Zero));

    private Guid _tenantId;

    private Guid _adaId;
    private Guid _adaUserId;
    private Guid _benId;
    private Guid _benUserId;
    private Guid _chidiId;
    private Guid _chidiUserId;

    [SkippableFact]
    public async Task TheOwnerIsToldWhenACaseIsRaisedAsTheirs()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await RaiseAsync(provider, owner: _adaId);

        Notification notice = Assert.Single(
            await NoticesAsync(NotificationKind.CaseAssigned, _adaUserId));

        Assert.Contains("case owner", notice.Body, StringComparison.Ordinal);
        Assert.Contains("16 February 2027", notice.Body, StringComparison.Ordinal);
    }

    [SkippableFact]
    public async Task AndWhenOneIsHandedToThemLater()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid caseId = await RaiseAsync(provider, owner: null);

        Assert.Empty(await NoticesAsync(NotificationKind.CaseAssigned, _adaUserId));

        await AssignAsync(provider, caseId, _adaId);

        Assert.Single(await NoticesAsync(NotificationKind.CaseAssigned, _adaUserId));
    }

    // Editing a case is one call that can change anything on it, so an owner who is told
    // every time somebody corrects a date learns to ignore the bell.
    [SkippableFact]
    public async Task AnEditThatLeavesTheOwnerAloneTellsThemNothingNew()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid caseId = await RaiseAsync(provider, owner: _adaId);

        AsAsync(provider, _benUserId);
        Assert.True((await Service(provider).UpdateAsync(caseId, new CaseRequest
        {
            ComplaintType = CaseComplaintType.Grievance,
            SubjectEmployeeId = _chidiId,
            Description = "Shouted at in front of the team, corrected for spelling.",
            CaseOwnerEmployeeId = _adaId,
            TargetResolutionOn = Pinned.AddDays(45),
        })).Succeeded);

        // Still the one from when it was raised, not a second.
        Assert.Single(await NoticesAsync(NotificationKind.CaseAssigned, _adaUserId));
    }

    [SkippableFact]
    public async Task HandingACaseOnTakesItBackFromTheOwnerBefore()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid caseId = await RaiseAsync(provider, owner: _adaId);

        await AssignAsync(provider, caseId, _benId);

        Assert.Empty(await NoticesAsync(NotificationKind.CaseAssigned, _adaUserId));
        Assert.Single(await NoticesAsync(NotificationKind.CaseAssigned, _benUserId));
    }

    [SkippableFact]
    public async Task ThePersonWhoRaisedItHearsWhenItMovesStage()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid caseId = await RaiseAsync(provider, owner: _adaId);

        await MoveAsync(provider, caseId, CaseStage.Triage);

        Notification notice = Assert.Single(
            await NoticesAsync(NotificationKind.CaseUpdated, _benUserId));

        Assert.Contains("triage", notice.Body, StringComparison.Ordinal);
        Assert.Equal($"/admin/grievance/{caseId}", notice.Href);
    }

    // The case passes through up to eight stages and the person who raised it is owed
    // each one, which is why this kind is re-raised rather than deduplicated on the
    // subject.
    [SkippableFact]
    public async Task AndHearsAboutTheSecondMoveAsWellAsTheFirst()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid caseId = await RaiseAsync(provider, owner: _adaId);

        await MoveAsync(provider, caseId, CaseStage.Triage);
        await MoveAsync(provider, caseId, CaseStage.Assigned);

        Notification notice = Assert.Single(
            await NoticesAsync(NotificationKind.CaseUpdated, _benUserId));

        Assert.Contains("assigned", notice.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("triage", notice.Body, StringComparison.Ordinal);
    }

    // The outcome is not in the body. Somebody is entitled to be told their case has
    // been decided; being told the decision in a notification, before anybody has spoken
    // to them, is how a process goes wrong.
    [SkippableFact]
    public async Task TheOutcomeNoticeSaysItWasDecidedWithoutSayingWhat()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid caseId = await RaiseAsync(provider, owner: _adaId);

        await ReadyForOutcomeAsync(provider, caseId);
        await MoveAsync(provider, caseId, CaseStage.OutcomeIssued);

        Notification notice = Assert.Single(
            await NoticesAsync(NotificationKind.CaseUpdated, _benUserId));

        Assert.Contains("outcome", notice.Title, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Open it to read", notice.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Warning", notice.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Termination", notice.Body, StringComparison.Ordinal);
    }

    // The rule the whole class is built around.
    [SkippableFact]
    public async Task ThePersonTheCaseIsAboutIsNeverTold()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid caseId = await RaiseAsync(provider, owner: _adaId);

        await ReadyForOutcomeAsync(provider, caseId);
        await MoveAsync(provider, caseId, CaseStage.OutcomeIssued);
        await MoveAsync(provider, caseId, CaseStage.Closed);

        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        Assert.DoesNotContain(
            await read.Notifications.AsNoTracking().ToListAsync(),
            notice => notice.UserId == _chidiUserId);
    }

    [SkippableFact]
    public async Task ClosingACaseTakesBackTheOwnersAsk()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid caseId = await RaiseAsync(provider, owner: _adaId);

        Assert.Single(await NoticesAsync(NotificationKind.CaseAssigned, _adaUserId));

        await ReadyForOutcomeAsync(provider, caseId);
        await MoveAsync(provider, caseId, CaseStage.OutcomeIssued);
        await MoveAsync(provider, caseId, CaseStage.Closed);

        Assert.Empty(await NoticesAsync(NotificationKind.CaseAssigned, _adaUserId));
    }

    // ── past its date ───────────────────────────────────────────────────────

    [SkippableFact]
    public async Task ACasePastItsTargetDateTellsItsOwnerSo()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await RaiseAsync(provider, owner: _adaId);

        _clock.Advance(TimeSpan.FromDays(50));

        Assert.Equal(1, await SweepAsync(provider));

        Notification notice = Assert.Single(
            await NoticesAsync(NotificationKind.CaseOverdue, _adaUserId));

        Assert.Contains("overdue", notice.Title, StringComparison.Ordinal);
        Assert.Contains("5 days ago", notice.Body, StringComparison.Ordinal);
        Assert.Equal(NotificationSeverity.Warning, notice.Severity);
    }

    // A standing condition, unlike everything else here: it is true again every morning,
    // and the owner should be told once rather than each night until they act.
    [SkippableFact]
    public async Task AndIsNotRaisedAgainTheFollowingNight()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await RaiseAsync(provider, owner: _adaId);

        _clock.Advance(TimeSpan.FromDays(50));

        Assert.Equal(1, await SweepAsync(provider));

        _clock.Advance(TimeSpan.FromDays(1));

        Assert.Equal(0, await SweepAsync(provider));

        Assert.Single(await NoticesAsync(NotificationKind.CaseOverdue, _adaUserId));
    }

    [SkippableFact]
    public async Task ACaseStillInsideItsDateSaysNothing()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await RaiseAsync(provider, owner: _adaId);

        _clock.Advance(TimeSpan.FromDays(10));

        Assert.Equal(0, await SweepAsync(provider));
    }

    // CaseSla calls a case that closed late overdue, because the question HR asks of the
    // figure is which ones ran over. That is the right answer for a report and the wrong
    // one for a bell: there is nothing left to do about it.
    [SkippableFact]
    public async Task AClosedCaseIsNotChasedEvenThoughItRanOver()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid caseId = await RaiseAsync(provider, owner: _adaId);

        await ReadyForOutcomeAsync(provider, caseId);
        await MoveAsync(provider, caseId, CaseStage.OutcomeIssued);
        await MoveAsync(provider, caseId, CaseStage.Closed);

        _clock.Advance(TimeSpan.FromDays(50));

        Assert.Equal(0, await SweepAsync(provider));
        Assert.Empty(await NoticesAsync(NotificationKind.CaseOverdue, _adaUserId));
    }

    // Nobody to tell. A case with no owner is a case nobody has been made responsible
    // for, and guessing at HR would be inventing a recipient the record does not name.
    [SkippableFact]
    public async Task ACaseWithNoOwnerHasNobodyToChase()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await RaiseAsync(provider, owner: null);

        _clock.Advance(TimeSpan.FromDays(50));

        Assert.Equal(0, await SweepAsync(provider));
    }

    // ── arrangement ─────────────────────────────────────────────────────────

    private async Task<ServiceProvider> ArrangeAsync()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await fixture.ResetAsync();

        RegisterTenantResult registration = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Owner",
            LastName = "Whitfield",
            Email = "owner@acme.co.uk",
            CompanyName = "Acme Limited",
            Password = "correct-horse",
            CountryCode = "GB",
        });

        Assert.True(registration.Succeeded, string.Join("; ", registration.Errors));

        _tenantId = registration.TenantId;

        ServiceProvider provider = fixture.BuildProvider(
            services => services.AddSingleton<TimeProvider>(_clock));

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;

        _adaId = Guid.NewGuid();
        _adaUserId = Guid.NewGuid();
        _benId = Guid.NewGuid();
        _benUserId = Guid.NewGuid();
        _chidiId = Guid.NewGuid();
        _chidiUserId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.Employees.Add(Person(_adaId, "Ada", "Okafor"));
            seed.Employees.Add(Person(_benId, "Ben", "Hart"));
            seed.Employees.Add(Person(_chidiId, "Chidi", "Eze"));

            Account(seed, _adaUserId, "Ada", _adaId);
            Account(seed, _benUserId, "Ben", _benId);
            Account(seed, _chidiUserId, "Chidi", _chidiId);

            await seed.SaveChangesAsync();
        }

        // Both Ada and Ben work cases. Chidi holds nothing — the person a case is about
        // has no reason to hold the module, which is part of why they hear nothing.
        await GiveAsync(_adaUserId, Role.HrAdmin);
        await GiveAsync(_benUserId, Role.HrManager);

        AsAsync(provider, _benUserId);

        return provider;
    }

    private static IErCaseService Service(ServiceProvider provider) =>
        provider.GetRequiredService<IErCaseService>();

    private static void AsAsync(ServiceProvider provider, Guid userId) =>
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            userId.ToString();

    // Raised by Ben, about Chidi, with a target six weeks out.
    private async Task<Guid> RaiseAsync(ServiceProvider provider, Guid? owner)
    {
        AsAsync(provider, _benUserId);

        CaseResult result = await Service(provider).RaiseAsync(new CaseRequest
        {
            ComplaintType = CaseComplaintType.Grievance,
            SubjectEmployeeId = _chidiId,
            Description = "Shouted at in front of the team.",
            Priority = CasePriority.High,
            CaseOwnerEmployeeId = owner,
            TargetResolutionOn = Pinned.AddDays(45),
        });

        Assert.True(result.Succeeded, string.Join("; ", result.Blockers));

        return result.Case!.Case.Id;
    }

    private async Task AssignAsync(ServiceProvider provider, Guid caseId, Guid owner)
    {
        AsAsync(provider, _benUserId);

        CaseResult result = await Service(provider).UpdateAsync(caseId, new CaseRequest
        {
            ComplaintType = CaseComplaintType.Grievance,
            SubjectEmployeeId = _chidiId,
            Description = "Shouted at in front of the team.",
            Priority = CasePriority.High,
            CaseOwnerEmployeeId = owner,
            TargetResolutionOn = Pinned.AddDays(45),
        });

        Assert.True(result.Succeeded, string.Join("; ", result.Blockers));
    }

    private async Task MoveAsync(ServiceProvider provider, Guid caseId, CaseStage stage)
    {
        AsAsync(provider, _benUserId);

        CaseResult result = await Service(provider).MoveAsync(caseId, stage);

        Assert.True(result.Succeeded, string.Join("; ", result.Blockers));
    }

    // Everything the gates ask for between Raised and OutcomeIssued, then the stages
    // themselves. The stages are not what these tests are about — the notices they raise
    // on the way are.
    //
    // Filled in through the service rather than written to the row from a second context.
    // The service has the case tracked from the call that raised it, so a side-channel
    // update is invisible to it: the gate kept reporting "assign an investigator" about a
    // row that had one in the database.
    private async Task ReadyForOutcomeAsync(ServiceProvider provider, Guid caseId)
    {
        AsAsync(provider, _benUserId);

        CaseResult filled = await Service(provider).UpdateAsync(caseId, new CaseRequest
        {
            ComplaintType = CaseComplaintType.Grievance,
            SubjectEmployeeId = _chidiId,
            Description = "Shouted at in front of the team.",
            Priority = CasePriority.High,
            CaseOwnerEmployeeId = _adaId,
            TargetResolutionOn = Pinned.AddDays(45),
            InvestigatorEmployeeId = _adaId,
            Witnesses = [new CaseWitness { Name = "Dele Nwosu", Statement = "I saw it." }],
            HearingOn = Pinned.AddDays(20),
            HearingPanelEmployeeIds = [_adaId],
            Outcome = CaseOutcome.WrittenWarning,
            OutcomeOn = Pinned.AddDays(25),
        });

        Assert.True(filled.Succeeded, string.Join("; ", filled.Blockers));

        foreach (CaseStage stage in new[]
        {
            CaseStage.Triage, CaseStage.Assigned, CaseStage.Investigation, CaseStage.Hearing,
        })
        {
            await MoveAsync(provider, caseId, stage);
        }
    }

    private static async Task<int> SweepAsync(ServiceProvider provider) =>
        await provider.GetRequiredService<ICaseOverdueSweep>()
            .SweepAsync(provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId
                ?? Guid.Empty);

    private async Task<List<Notification>> NoticesAsync(NotificationKind kind, Guid userId)
    {
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        return await read.Notifications
            .AsNoTracking()
            .Where(notice => notice.Kind == kind && notice.UserId == userId)
            .ToListAsync();
    }

    private Employee Person(Guid id, string first, string last) => new()
    {
        Id = id,
        TenantId = _tenantId,
        FirstName = first,
        LastName = last,
        Email = $"{first.ToLowerInvariant()}@acme.co.uk",
        Status = EmployeeStatus.Active,
        StartDate = Pinned.AddYears(-2),
        CreatedAt = _clock.GetUtcNow(),
        UpdatedAt = _clock.GetUtcNow(),
    };

    private void Account(MoteeDbContext seed, Guid userId, string first, Guid employeeId)
    {
        seed.Users.Add(new ApplicationUser
        {
            Id = userId,
            FirstName = first,
            LastName = "Of Acme",
            Email = $"{first.ToLowerInvariant()}@acme.co.uk",
            NormalizedEmail = $"{first.ToUpperInvariant()}@ACME.CO.UK",
            EmailConfirmed = true,
            CreatedAt = _clock.GetUtcNow(),
        });

        seed.TenantMemberships.Add(new TenantMembership
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            TenantId = _tenantId,
            EmployeeId = employeeId,
            Status = MembershipStatus.Active,
            CreatedAt = _clock.GetUtcNow(),
        });
    }

    private async Task GiveAsync(Guid userId, Role role)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        string slug = Roles.ToSlug(role);

        Guid levelId = await seed.AccessLevels
            .Where(level => level.Status == AccessLevelStatus.Active
                && level.TemplateSlug == slug)
            .Select(level => level.Id)
            .FirstAsync();

        seed.UserAccessLevels.Add(new UserAccessLevel
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            UserId = userId,
            AccessLevelId = levelId,
            AssignedAt = _clock.GetUtcNow(),
        });

        await seed.SaveChangesAsync();
    }
}
