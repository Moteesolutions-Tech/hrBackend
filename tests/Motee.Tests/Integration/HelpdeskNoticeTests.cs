using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Helpdesk;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Domain.Helpdesk;
using Motee.Domain.Identity;
using Motee.Domain.Notifications;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Identity;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// Telling people about help desk tickets.
//
// Reported by the frontend developer: "our alerts for these reach only the person who
// pressed the button". They were right — nothing on this side raised anything. A ticket
// arrived in a queue nobody was told about, it was assigned to somebody who found out by
// opening the screen, and it was answered without the person waiting hearing a word.
//
// Three people, three notices, and the part worth testing hardest is who does *not* get
// one: an internal note is a note between agents, and a bell announcing that one was
// written would undo the filtering that keeps the note itself out of the submitter's
// payload.
//
// Pinned to 2 January 2027. A UK company: Ada runs the help desk, Ben raises tickets.
[Collection(PostgresCollection.Name)]
public class HelpdeskNoticeTests(PostgresFixture fixture)
{
    private static readonly DateOnly Pinned = new(2027, 1, 2);

    private readonly MovableClock _clock = new(
        new DateTimeOffset(Pinned.ToDateTime(new TimeOnly(9, 0)), TimeSpan.Zero));

    private Guid _tenantId;
    private Guid _ownerUserId;

    private Guid _adaId;
    private Guid _adaUserId;
    private Guid _benId;
    private Guid _benUserId;
    private Guid _chidiId;
    private Guid _chidiUserId;

    [SkippableFact]
    public async Task TheQueueIsToldWhenATicketIsRaised()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await RaiseAsync(provider, _benUserId);

        Notification notice = Assert.Single(
            await NoticesAsync(NotificationKind.TicketRaised, _adaUserId));

        Assert.Contains("Ben Hart", notice.Body, StringComparison.Ordinal);
        Assert.Contains("TKT-2027-00001", notice.Body, StringComparison.Ordinal);
        Assert.Equal("/workspace/helpdesk", notice.Href);
    }

    // The owner holds no access level at all since the owner separation, so a query over
    // levels alone would leave a young company's help desk notifying nobody — and in a
    // company of six the owner is frequently the only agent there is.
    [SkippableFact]
    public async Task TheOwnerHearsEvenThoughTheyHoldNoAccessLevel()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await using (MoteeDbContext check = fixture.CreateContext(_tenantId))
        {
            Assert.False(
                await check.UserAccessLevels.AnyAsync(row => row.UserId == _ownerUserId));
        }

        await RaiseAsync(provider, _benUserId);

        Assert.Single(await NoticesAsync(NotificationKind.TicketRaised, _ownerUserId));
    }

    // Somebody who holds the module read-only is not on the queue. The seeded Read Only
    // level is granted workspace.helpdesk and nothing but View on it, so it can open the
    // queue and answer nothing — paging it about every ticket is noise with no action
    // attached. This is why the audience is resolved against Edit rather than View.
    [SkippableFact]
    public async Task SomebodyWhoCanOnlyReadTheQueueIsNotPagedByIt()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await GiveAsync(_chidiUserId, Role.ReadOnly);

        await RaiseAsync(provider, _benUserId);

        Assert.Empty(await NoticesAsync(NotificationKind.TicketRaised, _chidiUserId));
    }

    [SkippableFact]
    public async Task TheAgentATicketIsGivenToIsToldItIsTheirs()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid ticketId = await RaiseAsync(provider, _benUserId);

        await AsAsync(provider, _adaUserId);
        Assert.True((await Service(provider).AssignAsync(ticketId, _adaId)).Succeeded);

        Notification notice = Assert.Single(
            await NoticesAsync(NotificationKind.TicketAssigned, _adaUserId));

        Assert.Contains("yours to answer", notice.Body, StringComparison.Ordinal);
    }

    // Handing a ticket on takes it out of the first agent's bell. A queue that reports
    // work somebody has already passed to somebody else is a queue people stop reading.
    [SkippableFact]
    public async Task ReassigningATicketTakesItBackFromWhoeverHeldItBefore()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await GiveAsync(_chidiUserId, Role.HrManager);

        Guid ticketId = await RaiseAsync(provider, _benUserId);

        await AsAsync(provider, _adaUserId);
        await Service(provider).AssignAsync(ticketId, _adaId);
        await Service(provider).AssignAsync(ticketId, _chidiId);

        Assert.Empty(await NoticesAsync(NotificationKind.TicketAssigned, _adaUserId));
        Assert.Single(await NoticesAsync(NotificationKind.TicketAssigned, _chidiUserId));
    }

    [SkippableFact]
    public async Task SettlingATicketTakesBackTheAskOnIt()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid ticketId = await RaiseAsync(provider, _benUserId);

        await AsAsync(provider, _adaUserId);
        await Service(provider).AssignAsync(ticketId, _adaId);
        await Service(provider).SetStatusAsync(ticketId, TicketStatus.Resolved);

        Assert.Empty(await NoticesAsync(NotificationKind.TicketAssigned, _adaUserId));
    }

    [SkippableFact]
    public async Task ThePersonWhoRaisedItHearsWhenAnAgentReplies()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid ticketId = await RaiseAsync(provider, _benUserId);

        await AsAsync(provider, _adaUserId);
        Assert.True((await Service(provider).ReplyAsync(
            ticketId,
            new TicketReplyRequest { Body = "Looking into it now." },
            asAgent: true)).Succeeded);

        Notification notice = Assert.Single(
            await NoticesAsync(NotificationKind.TicketUpdated, _benUserId));

        Assert.Contains("new reply", notice.Body, StringComparison.Ordinal);

        // Their own screen. The console's queue is behind workspace.helpdesk, which the
        // person who raised the ticket has no reason to hold.
        Assert.Equal("/company/helpdesk", notice.Href);
    }

    [SkippableFact]
    public async Task ThePersonWhoRaisedItHearsWhenItsStatusChanges()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid ticketId = await RaiseAsync(provider, _benUserId);

        await AsAsync(provider, _adaUserId);
        await Service(provider).SetStatusAsync(ticketId, TicketStatus.Resolved);

        Notification notice = Assert.Single(
            await NoticesAsync(NotificationKind.TicketUpdated, _benUserId));

        Assert.Contains("marked resolved", notice.Body, StringComparison.Ordinal);
        Assert.Equal(NotificationSeverity.Success, notice.Severity);
    }

    // The thing the module is most careful about. An internal note is a note between
    // agents — the submitter's payload leaves it out — so a bell saying "there is a new
    // reply" would hand them the one fact the filtering exists to withhold.
    [SkippableFact]
    public async Task AnInternalNoteTellsThePersonWhoRaisedItNothing()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid ticketId = await RaiseAsync(provider, _benUserId);

        await AsAsync(provider, _adaUserId);
        Assert.True((await Service(provider).ReplyAsync(
            ticketId,
            new TicketReplyRequest { Body = "Payroll got this wrong twice.", IsInternalNote = true },
            asAgent: true)).Succeeded);

        Assert.Empty(await NoticesAsync(NotificationKind.TicketUpdated, _benUserId));
    }

    // The note stays private and the move does not. A ticket resolved alongside an
    // internal note still has to say it was resolved.
    [SkippableFact]
    public async Task ButAStatusChangeAlongsideOneStillTravels()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid ticketId = await RaiseAsync(provider, _benUserId);

        await AsAsync(provider, _adaUserId);
        await Service(provider).ReplyAsync(
            ticketId,
            new TicketReplyRequest
            {
                Body = "Fixed at our end.",
                IsInternalNote = true,
                Status = TicketStatus.Resolved,
            },
            asAgent: true);

        Notification notice = Assert.Single(
            await NoticesAsync(NotificationKind.TicketUpdated, _benUserId));

        Assert.Contains("marked resolved", notice.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("new reply", notice.Body, StringComparison.Ordinal);
    }

    [SkippableFact]
    public async Task SomebodyReplyingToTheirOwnTicketIsNotToldTheyReplied()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid ticketId = await RaiseAsync(provider, _benUserId);

        await Service(provider).ReplyAsync(
            ticketId,
            new TicketReplyRequest { Body = "Any news?" },
            asAgent: false);

        Assert.Empty(await NoticesAsync(NotificationKind.TicketUpdated, _benUserId));
    }

    // The reason this kind is re-raised rather than deduplicated. RaiseAsync treats
    // kind, recipient and subject as the identity of a notification, which is right for
    // a standing condition and wrong for a conversation: every reply after the first
    // would be a silent drop.
    [SkippableFact]
    public async Task ASecondReplyReplacesTheFirstRatherThanBeingSwallowed()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid ticketId = await RaiseAsync(provider, _benUserId);

        await AsAsync(provider, _adaUserId);

        await Service(provider).ReplyAsync(
            ticketId, new TicketReplyRequest { Body = "Looking into it." }, asAgent: true);

        await Service(provider).ReplyAsync(
            ticketId,
            new TicketReplyRequest { Body = "Sorted.", Status = TicketStatus.Resolved },
            asAgent: true);

        // One row, saying the latest thing — not two about one conversation, and not
        // one stuck on the first reply.
        Notification notice = Assert.Single(
            await NoticesAsync(NotificationKind.TicketUpdated, _benUserId));

        Assert.Contains("marked resolved", notice.Body, StringComparison.Ordinal);
    }

    [SkippableFact]
    public async Task ReopeningATicketPutsItBackInFrontOfTheQueue()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid ticketId = await RaiseAsync(provider, _benUserId);

        await AsAsync(provider, _adaUserId);
        await Service(provider).SetStatusAsync(ticketId, TicketStatus.Resolved);

        await AsAsync(provider, _benUserId);
        Assert.True((await Service(provider).ReopenMineAsync(ticketId)).Succeeded);

        Notification notice = Assert.Single(
            await NoticesAsync(NotificationKind.TicketRaised, _adaUserId));

        Assert.Contains("not resolved", notice.Body, StringComparison.Ordinal);
    }

    // An urgent ticket reads as a warning rather than as information, which is the
    // difference between a row somebody scans past and one they open.
    [SkippableTheory]
    [InlineData(TicketPriority.Urgent, NotificationSeverity.Warning)]
    [InlineData(TicketPriority.High, NotificationSeverity.Warning)]
    [InlineData(TicketPriority.Medium, NotificationSeverity.Info)]
    [InlineData(TicketPriority.Low, NotificationSeverity.Info)]
    public async Task HowLoudTheNoticeIsFollowsThePriority(
        TicketPriority priority,
        NotificationSeverity expected)
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await RaiseAsync(provider, _benUserId, priority);

        Notification notice = Assert.Single(
            await NoticesAsync(NotificationKind.TicketRaised, _adaUserId));

        Assert.Equal(expected, notice.Severity);
    }

    // A subject is allowed 200 characters on its own and the title column holds 200, so
    // "New ticket: " in front of a long one overflowed it by twelve. The insert threw,
    // and because notices are raised after the save and swallow their own failures, the
    // result was not an error anybody saw: the queue was simply never told, and only
    // ever about the tickets with the longest subjects.
    [SkippableFact]
    public async Task ATicketWithAVeryLongSubjectStillReachesTheQueue()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await AsAsync(provider, _benUserId);

        TicketResult raised = await Service(provider).RaiseAsync(
            new TicketRequest
            {
                Subject = new string('a', Tickets.LongestSubject),
                Description = "The tax code changed without notice.",
            },
            asAgent: false);

        Assert.True(raised.Succeeded, raised.Outcome.ToString());

        Notification notice = Assert.Single(
            await NoticesAsync(NotificationKind.TicketRaised, _adaUserId));

        Assert.True(
            notice.Title.Length <= Domain.Notifications.Notifications.LongestTitle,
            notice.Title);
        Assert.EndsWith("…", notice.Title, StringComparison.Ordinal);
    }

    // Somebody with a record and no login cannot be notified. Not an error — plenty of
    // staff have one and not the other — so the reply simply goes unannounced rather
    // than throwing on the agent who wrote it.
    [SkippableFact]
    public async Task AReplyToSomebodyWithNoAccountStillAnswersTheAgent()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid muteId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.Employees.Add(Person(muteId, "Dele", "Nwosu"));
            await seed.SaveChangesAsync();
        }

        await AsAsync(provider, _adaUserId);

        TicketResult raised = await Service(provider).RaiseAsync(
            new TicketRequest
            {
                Subject = "Payslip is wrong again",
                Description = "The tax code changed without notice.",
                SubmitterEmployeeId = muteId,
            },
            asAgent: true);

        Assert.True(raised.Succeeded);

        Assert.True((await Service(provider).ReplyAsync(
            raised.Ticket!.Id,
            new TicketReplyRequest { Body = "Corrected." },
            asAgent: true)).Succeeded);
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
        _ownerUserId = registration.UserId;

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

        // Ada runs the help desk. Ben and Chidi hold nothing, which is the self-service
        // portal — the footing somebody raising a ticket is actually on.
        await GiveAsync(_adaUserId, Role.HrAdmin);

        await AsAsync(provider, _benUserId);

        return provider;
    }

    private static IHelpdeskService Service(ServiceProvider provider) =>
        provider.GetRequiredService<IHelpdeskService>();

    private static Task AsAsync(ServiceProvider provider, Guid userId)
    {
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            userId.ToString();

        return Task.CompletedTask;
    }

    private async Task<Guid> RaiseAsync(
        ServiceProvider provider,
        Guid asUserId,
        TicketPriority priority = TicketPriority.Medium)
    {
        await AsAsync(provider, asUserId);

        TicketResult result = await Service(provider).RaiseAsync(
            new TicketRequest
            {
                Subject = "Payslip is wrong again",
                Description = "The tax code changed without notice.",
                Category = TicketCategory.Payroll,
                Priority = priority,
            },
            asAgent: false);

        Assert.True(result.Succeeded, result.Outcome.ToString());

        return result.Ticket!.Id;
    }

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

    // One of the levels registration already seeded, matched by the slug that survives
    // a tenant renaming it.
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
