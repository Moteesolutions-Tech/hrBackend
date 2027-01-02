using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Approvals;
using Motee.Domain.Authorization;
using Motee.Application.Auth;
using Motee.Application.Common;
using Motee.Application.Leave;
using Motee.Domain.Approvals;
using Motee.Domain.Employees;
using Motee.Domain.Leave;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// Booking time off: the policy rules that decide whether it can be booked, and the way a
// request's days stop being reserved once somebody refuses it.
[Collection(PostgresCollection.Name)]
public class LeaveRequestTests(PostgresFixture fixture)
{
    // Pinned, because a balance belongs to a leave year and these ranges are
    // measured from "today". The widest of them reaches 57 days out, so once
    // the calendar passed mid-November the second booking in
    // DaysAlreadyBookedCountAgainstTheNextRequest landed in January — a fresh
    // leave year with nothing booked against it — and a request the test
    // expects to be refused for an insufficient balance was allowed.
    //
    // March keeps every range inside one leave year whatever day the suite
    // runs on.
    private static readonly DateOnly Pinned = new(2026, 3, 2);

    private readonly MovableClock _clock = new(
        new DateTimeOffset(Pinned.ToDateTime(new TimeOnly(8, 0)), TimeSpan.Zero));

    private Guid _tenantId;
    private Guid _employeeId;
    private Guid _managerId;
    private readonly Guid _managerUserId = Guid.NewGuid();
    private Guid _annualTypeId;
    private Guid _sickTypeId;

    private async Task<ServiceProvider> ArrangeAsync(decimal annualDays = 25m)
    {
        await fixture.ResetAsync();

        RegisterTenantResult registration = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Ada",
            LastName = "Okafor",
            Email = "ada@acme.com",
            CompanyName = "Acme Corporation",
            Password = "correct-horse",
            CountryCode = "GB",
        });

        Assert.True(registration.Succeeded, string.Join("; ", registration.Errors));

        _tenantId = registration.TenantId;

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            _annualTypeId = await seed.LeaveTypes
                .Where(type => type.Code == "annual").Select(type => type.Id).FirstAsync();

            _sickTypeId = await seed.LeaveTypes
                .Where(type => type.Code == "sick").Select(type => type.Id).FirstAsync();

            // The seeded UK figure is 28; tests want a round number they can do sums
            // against without the statutory value quietly changing what they mean.
            LeavePolicy annual = await seed.LeavePolicies
                .FirstAsync(policy => policy.LeaveTypeId == _annualTypeId);

            annual.DaysPerYear = annualDays;
            annual.AccruesMonthly = false;

            // The seeded UK calendar is real, so whether a test date lands on a bank
            // holiday depends on when the suite is run — a Summer Bank Holiday Monday
            // would silently change what a range costs. Cleared here so the arithmetic
            // below is deterministic; tests that care add a holiday explicitly, and the
            // seeding itself is covered by LeaveSeedTests.
            seed.PublicHolidays.RemoveRange(seed.PublicHolidays);

            _employeeId = Guid.NewGuid();
            _managerId = Guid.NewGuid();

            // Somebody for the seeded chain's line-manager step to land on.
            //
            // Needed since an optional step with nobody to do it is skipped rather than
            // handed to the owner: without a manager, and with nobody holding HR Manager,
            // both seeded steps skip and the booking is approved the moment it is made.
            // That is the right answer for a company in that state and the wrong fixture
            // for a test about a request somebody still has to decide — every amendment
            // test here needs one that is Pending.
            //
            // SomebodyWhoReportsToNobodyStillGetsTheirLeaveToAnApprover clears this,
            // because that case is the whole point of it.
            seed.Employees.Add(new Employee
            {
                Id = _managerId,
                TenantId = _tenantId,
                FirstName = "Dupe",
                LastName = "Ilesanmi",
                Email = "dupe@acme.com",
                Status = EmployeeStatus.Active,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });

            seed.Users.Add(new Motee.Infrastructure.Identity.ApplicationUser
            {
                Id = _managerUserId,
                FirstName = "Dupe",
                LastName = "Ilesanmi",
                Email = "dupe@acme.com",
                NormalizedEmail = "DUPE@ACME.COM",
                EmailConfirmed = true,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            seed.TenantMemberships.Add(new Motee.Domain.Tenants.TenantMembership
            {
                Id = Guid.NewGuid(),
                UserId = _managerUserId,
                TenantId = _tenantId,
                EmployeeId = _managerId,
                Status = Motee.Domain.Tenants.MembershipStatus.Active,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            seed.Employees.Add(new Employee
            {
                Id = _employeeId,
                TenantId = _tenantId,
                FirstName = "Ben",
                LastName = "Adeyemi",
                Email = "ben@acme.com",
                Status = EmployeeStatus.Active,
                StartDate = new DateOnly(2020, 1, 1),
                ManagerId = _managerId,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });

            await seed.SaveChangesAsync();
        }

        ServiceProvider provider = fixture.BuildProvider(
            services => services.AddSingleton<TimeProvider>(_clock));
        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;

        return provider;
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    // Far enough out to clear the 14-day notice the seeded annual policy asks for.
    private static DateOnly SoonEnough(int addDays = 30) =>
        Pinned.AddDays(addDays);

    private Task<LeaveRequestResult> BookAsync(
        ServiceProvider provider,
        DateOnly start,
        DateOnly end,
        Guid? typeId = null,
        bool halfDay = false) =>
        Resolve<ILeaveRequestService>(provider).SubmitAsync(new LeaveRequestSubmission
        {
            EmployeeId = _employeeId,
            LeaveTypeId = typeId ?? _annualTypeId,
            StartDate = start,
            EndDate = end,
            IsHalfDay = halfDay,
            Reason = "Holiday",
        });

    // The approval carries what the request is, in leave's own words.
    //
    // The engine cannot work this out: it stores a subject type and an id and never
    // interprets them. Without this the submissions register has a row per request and
    // no column saying what any of them is for — which is what HR scans the list to
    // find. The leave type's name rather than "Leave request", because compassionate
    // leave and annual leave are decided differently.
    [SkippableFact]
    public async Task TheApprovalSaysWhichLeaveAndWhen()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync(annualDays: 10m);

        await ChainAsync(provider);

        DateOnly monday = NextMonday(SoonEnough());

        LeaveRequestResult booked = await BookAsync(provider, monday, monday.AddDays(4));

        Assert.True(booked.Succeeded, booked.Outcome.ToString());

        ApprovalDto approval = booked.Request!.Approval!;

        Assert.Equal("Annual Leave", approval.Title);

        // The dates and the cost, which is what the approver decides on. Snapshotted,
        // so a later amendment cannot rewrite what they were shown.
        Assert.Equal(
            $"{monday:d MMM}–{monday.AddDays(4):d MMM} · 5 days",
            approval.Summary);
    }

    [SkippableFact]
    public async Task AHalfDayApprovalSaysSo()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync(annualDays: 10m);

        await ChainAsync(provider);

        DateOnly monday = NextMonday(SoonEnough());

        LeaveRequestResult booked = await BookAsync(provider, monday, monday, halfDay: true);

        Assert.True(booked.Succeeded, booked.Outcome.ToString());

        Assert.Equal($"{monday:d MMM} · half day", booked.Request!.Approval!.Summary);
    }

    // Leave used to be approved on submission here, because a fresh tenant had no leave
    // chain and LeaveRequestService reads that as "this company has no approval process".
    // Registration seeds one now, so a booking is Pending and somebody has to decide it —
    // which was the point: every holiday self-approving with no approver named is not an
    // approval process, it only looks like one in the history.
    [SkippableFact]
    public async Task LeaveCanBeBookedAndCostsWorkingDaysOnly()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        // A Monday, through the following Friday: twelve calendar days, ten working.
        DateOnly monday = NextMonday(SoonEnough());

        LeaveRequestResult booked = await BookAsync(provider, monday, monday.AddDays(11));

        Assert.True(booked.Succeeded, $"{booked.Outcome}: {booked.Reason}");
        Assert.Equal(10m, booked.Request!.TotalDays);
        Assert.Equal(LeaveRequestStatus.Pending, booked.Request.Status);
    }

    // The day-one case, and the one that decided the seeded chain's shape.
    //
    // This employee reports to nobody and nobody holds HR Manager — which is every
    // employee of every company on its first afternoon. Both seeded steps are optional, so
    // both are skipped and the booking is granted on submission. The owner used to catch
    // the HR step instead, which made them the approver of every holiday in the company
    // until somebody was appointed; "optional" is supposed to mean the step can be
    // skipped, and handing it to somebody is not skipping it.
    //
    // Nothing irreversible happens when leave is granted, which is why this is the right
    // trade for leave and not for the money chains — their Finance steps are required, so
    // they still reach the owner.
    [SkippableFact]
    public async Task SomebodyWhoReportsToNobodyHasTheirLeaveGrantedOnSubmission()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            Employee subject = await seed.Employees.FirstAsync(item => item.Id == _employeeId);
            subject.ManagerId = null;

            await seed.SaveChangesAsync();
        }

        DateOnly monday = NextMonday(SoonEnough());

        LeaveRequestResult booked = await BookAsync(provider, monday, monday);

        Assert.True(booked.Succeeded, $"{booked.Outcome}: {booked.Reason}");

        // Not stuck, and not waiting on anybody: there is nobody to wait for.
        Assert.False(booked.Request!.Approval!.IsBlocked);
        Assert.Null(booked.Request.Approval.CurrentStep);
        Assert.Equal(ApprovalStatus.Approved, booked.Request.Approval.Status);

        // And the booking itself says so. The approval settling at submission used to
        // tell nobody — only DecideAsync notified the module that owns the subject — so
        // the chain read Approved while the leave it was about stayed Pending for ever,
        // with its days reserved against a balance nobody was ever going to release.
        Assert.Equal(LeaveRequestStatus.Approved, booked.Request.Status);
        Assert.NotNull(booked.Request.DecidedAt);
    }

    // The frontend charges people for bank holidays. This is the case that proves the
    // backend does not.
    [SkippableFact]
    public async Task PublicHolidaysInsideTheRangeAreNotCharged()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        DateOnly monday = NextMonday(SoonEnough());

        // Put a company holiday in the middle of the week they are away.
        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.PublicHolidays.Add(new PublicHoliday
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                Date = monday.AddDays(2),
                Name = "Founders' Day",
                CreatedAt = DateTimeOffset.UtcNow,
            });

            await seed.SaveChangesAsync();
        }

        LeaveRequestResult booked = await BookAsync(provider, monday, monday.AddDays(4));

        // Monday to Friday is five working days, less the one the office is shut.
        Assert.True(booked.Succeeded, $"{booked.Outcome}: {booked.Reason}");
        Assert.Equal(4m, booked.Request!.TotalDays);
    }

    [SkippableFact]
    public async Task AHalfDayCostsHalf()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        DateOnly monday = NextMonday(SoonEnough());

        LeaveRequestResult booked = await BookAsync(provider, monday, monday, halfDay: true);

        Assert.True(booked.Succeeded, $"{booked.Outcome}: {booked.Reason}");
        Assert.Equal(0.5m, booked.Request!.TotalDays);
    }

    // The seeded annual policy asks for fourteen days' notice.
    [SkippableFact]
    public async Task LeaveBookedAtTooShortNoticeIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        DateOnly soon = NextMonday(SoonEnough(3));

        LeaveRequestResult booked = await BookAsync(provider, soon, soon);

        Assert.Equal(LeaveRequestOutcome.InsufficientNotice, booked.Outcome);

        // The message says the numbers, because "insufficient notice" alone leaves
        // somebody guessing how much would have been enough.
        Assert.Contains("14 days", booked.Reason!, StringComparison.Ordinal);
    }

    // Nobody gives notice of falling ill, and recording last week's absence is ordinary.
    [SkippableFact]
    public async Task SickLeaveCanBeRecordedAfterTheFact()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        DateOnly lastWeek = NextMonday(Pinned.AddDays(-10));

        LeaveRequestResult booked = await BookAsync(
            provider, lastWeek, lastWeek, typeId: _sickTypeId);

        Assert.True(booked.Succeeded, $"{booked.Outcome}: {booked.Reason}");
    }

    [SkippableFact]
    public async Task MoreDaysThanAreLeftIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync(annualDays: 5m);

        DateOnly monday = NextMonday(SoonEnough());

        LeaveRequestResult booked = await BookAsync(provider, monday, monday.AddDays(11));

        Assert.Equal(LeaveRequestOutcome.InsufficientBalance, booked.Outcome);
        Assert.Contains("5", booked.Reason!, StringComparison.Ordinal);
    }

    [SkippableFact]
    public async Task DaysAlreadyBookedCountAgainstTheNextRequest()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync(annualDays: 10m);

        DateOnly monday = NextMonday(SoonEnough());

        Assert.True((await BookAsync(provider, monday, monday.AddDays(4))).Succeeded);

        // Five taken, five left. Monday to the Monday a week later is six working days.
        LeaveRequestResult second = await BookAsync(
            provider, monday.AddDays(14), monday.AddDays(21));

        Assert.Equal(LeaveRequestOutcome.InsufficientBalance, second.Outcome);
    }

    // The claim that pending days are reserved, tested against a chain that actually
    // holds a request open. With no workflow configured a request is approved on
    // submission, so the test above cannot tell the two states apart — and "pending days
    // reserve" is the half that stops somebody booking the same days twice while an
    // approver is still thinking.
    [SkippableFact]
    public async Task DaysAwaitingADecisionAreReserved()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync(annualDays: 10m);

        await ChainAsync(provider);

        DateOnly monday = NextMonday(SoonEnough());

        LeaveRequestResult first = await BookAsync(provider, monday, monday.AddDays(4));

        Assert.True(first.Succeeded, $"{first.Outcome}: {first.Reason}");
        Assert.Equal(LeaveRequestStatus.Pending, first.Request!.Status);

        Assert.Equal(
            5m,
            (await Resolve<ILeaveBalanceService>(provider)
                .ForAsync(_employeeId, _annualTypeId, monday))!.Pending);

        LeaveRequestResult second = await BookAsync(
            provider, monday.AddDays(14), monday.AddDays(21));

        Assert.Equal(LeaveRequestOutcome.InsufficientBalance, second.Outcome);
    }

    // Refusing a request has to give the days back, and the engine is what tells the
    // leave module that somebody refused it.
    [SkippableFact]
    public async Task RejectingARequestReleasesItsDays()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync(annualDays: 10m);

        Guid managerUserId = await ChainAsync(provider);

        DateOnly monday = NextMonday(SoonEnough());

        LeaveRequestResult booked = await BookAsync(provider, monday, monday.AddDays(4));
        Assert.Equal(LeaveRequestStatus.Pending, booked.Request!.Status);

        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            managerUserId.ToString();

        ApprovalResult decided = await Resolve<IApprovalService>(provider)
            .DecideAsync(booked.Request.Approval!.Id, ApprovalStepStatus.Rejected, "No cover");

        Assert.True(decided.Succeeded, decided.Outcome.ToString());

        LeaveRequestDto? after = await Resolve<ILeaveRequestService>(provider)
            .GetAsync(booked.Request.Id, Viewer.Everything);

        Assert.Equal(LeaveRequestStatus.Rejected, after!.Status);

        // The whole point: a refusal must not leave days reserved for ever.
        Assert.Equal(
            10m,
            (await Resolve<ILeaveBalanceService>(provider)
                .ForAsync(_employeeId, _annualTypeId, monday))!.Available);
    }

    // A leave chain with a line manager who can actually act. Returns their user id so a
    // test can decide as them.
    // ── amending a request nobody has decided ───────────────────────────────
    //
    // Previously the only way to fix a typo in a date was cancel and rebook, which loses
    // the request and its place in the queue. Amending keeps the row; what it must not do
    // is change what an approver already decided on, so it stops the moment anybody has.

    [SkippableFact]
    public async Task APendingRequestIsAmendedBeforeAnybodyDecides()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        DateOnly monday = NextMonday(SoonEnough());

        LeaveRequestResult booked = await BookAsync(provider, monday, monday.AddDays(4));
        Assert.Equal(5m, booked.Request!.TotalDays);

        LeaveRequestResult amended = await Resolve<ILeaveRequestService>(provider)
            .AmendAsync(booked.Request.Id, new LeaveRequestAmendment
            {
                LeaveTypeId = _annualTypeId,
                StartDate = monday,
                EndDate = monday.AddDays(2),
                Reason = "Shorter trip",
            });

        Assert.True(amended.Succeeded, $"{amended.Outcome} {amended.Reason}");

        // Same row, new dates, still waiting.
        Assert.Equal(booked.Request.Id, amended.Request!.Id);
        Assert.Equal(3m, amended.Request.TotalDays);
        Assert.Equal(monday.AddDays(2), amended.Request.EndDate);
        Assert.Equal(LeaveRequestStatus.Pending, amended.Request.Status);
    }

    // The request being amended is Pending, so its own days are already reserved and it
    // already overlaps itself. Counting either against the amendment would refuse every
    // edit that keeps the same dates or lengthens them — which is most of them.
    [SkippableFact]
    public async Task AmendingDoesNotCountTheRequestsOwnDaysOrDatesAgainstIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync(annualDays: 10m);

        DateOnly monday = NextMonday(SoonEnough());

        // Six of ten days, so a naive check sees 6 + 8 = 14 and refuses.
        LeaveRequestResult booked = await BookAsync(provider, monday, monday.AddDays(7));
        Assert.Equal(6m, booked.Request!.TotalDays);

        LeaveRequestResult amended = await Resolve<ILeaveRequestService>(provider)
            .AmendAsync(booked.Request.Id, new LeaveRequestAmendment
            {
                LeaveTypeId = _annualTypeId,
                StartDate = monday,
                EndDate = monday.AddDays(9),
            });

        Assert.True(amended.Succeeded, $"{amended.Outcome} {amended.Reason}");
        Assert.Equal(8m, amended.Request!.TotalDays);
    }

    // Somebody else's booking still blocks it. The exemption is for this request alone,
    // not for the overlap rule.
    [SkippableFact]
    public async Task AmendingOnToOtherBookedLeaveIsStillRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        DateOnly monday = NextMonday(SoonEnough());

        LeaveRequestResult first = await BookAsync(provider, monday, monday.AddDays(2));
        await BookAsync(provider, monday.AddDays(14), monday.AddDays(16), _sickTypeId);

        LeaveRequestResult amended = await Resolve<ILeaveRequestService>(provider)
            .AmendAsync(first.Request!.Id, new LeaveRequestAmendment
            {
                LeaveTypeId = _annualTypeId,
                StartDate = monday.AddDays(14),
                EndDate = monday.AddDays(16),
            });

        Assert.Equal(LeaveRequestOutcome.Overlaps, amended.Outcome);
    }

    // The hard rule. An approver decided on five days in March; changing it underneath
    // them to two weeks in August is a forgery, however convenient.
    [SkippableFact]
    public async Task ARequestSomebodyHasDecidedCannotBeAmended()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync(annualDays: 20m);

        // Two steps, so approving the first leaves the request still Pending. With a
        // one-step chain the whole request goes Approved and the coarser status guard
        // answers first — which is correct, but tests the other rule.
        Guid managerUserId = await ChainAsync(provider, steps: 2);

        DateOnly monday = NextMonday(SoonEnough());

        LeaveRequestResult booked = await BookAsync(provider, monday, monday.AddDays(4));

        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            managerUserId.ToString();

        await Resolve<IApprovalService>(provider)
            .DecideAsync(booked.Request!.Approval!.Id, ApprovalStepStatus.Approved, "Fine");

        // Still waiting on step two, so the status guard lets it through to the one
        // under test.
        Assert.Equal(
            LeaveRequestStatus.Pending,
            (await Resolve<ILeaveRequestService>(provider)
                .GetAsync(booked.Request.Id, Viewer.Everything))!.Status);

        LeaveRequestResult amended = await Resolve<ILeaveRequestService>(provider)
            .AmendAsync(booked.Request.Id, new LeaveRequestAmendment
            {
                LeaveTypeId = _annualTypeId,
                StartDate = monday,
                EndDate = monday.AddDays(2),
            });

        Assert.Equal(LeaveRequestOutcome.AlreadyDecided, amended.Outcome);
    }

    // Once it is approved there is no window left. Cancel and rebook is the route.
    [SkippableFact]
    public async Task ApprovedLeaveCannotBeAmended()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid managerUserId = await ChainAsync(provider);

        DateOnly monday = NextMonday(SoonEnough());

        LeaveRequestResult booked = await BookAsync(provider, monday, monday.AddDays(2));

        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            managerUserId.ToString();

        await Resolve<IApprovalService>(provider)
            .DecideAsync(booked.Request!.Approval!.Id, ApprovalStepStatus.Approved, "Fine");

        Assert.Equal(
            LeaveRequestStatus.Approved,
            (await Resolve<ILeaveRequestService>(provider)
                .GetAsync(booked.Request.Id, Viewer.Everything))!.Status);

        LeaveRequestResult amended = await Resolve<ILeaveRequestService>(provider)
            .AmendAsync(booked.Request.Id, new LeaveRequestAmendment
            {
                LeaveTypeId = _annualTypeId,
                StartDate = monday,
                EndDate = monday.AddDays(1),
            });

        Assert.Equal(LeaveRequestOutcome.NotAmendable, amended.Outcome);
    }

    // The policy rules are not waived for an amendment: the notice period, the maximum
    // consecutive days and the blackouts all still apply.
    [SkippableFact]
    public async Task AnAmendmentIsStillHeldToThePolicy()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        DateOnly monday = NextMonday(SoonEnough());

        LeaveRequestResult booked = await BookAsync(provider, monday, monday.AddDays(2));

        // Tomorrow, against a policy asking for 14 days' notice.
        LeaveRequestResult amended = await Resolve<ILeaveRequestService>(provider)
            .AmendAsync(booked.Request!.Id, new LeaveRequestAmendment
            {
                LeaveTypeId = _annualTypeId,
                StartDate = Pinned.AddDays(1),
                EndDate = Pinned.AddDays(1),
            });

        Assert.Equal(LeaveRequestOutcome.InsufficientNotice, amended.Outcome);
    }

    // ── an employee fixing their own request ────────────────────────────────
    //
    // SelfServicePolicy grants leave View and Create to every employee, not Edit. So
    // booking works for anybody and amending did not, which made the new PUT reachable
    // only by people who hold a leave access level — not the person whose leave it is.
    //
    // The fix follows the pattern the expenses comment in SelfServicePolicy names:
    // a route of its own that checks the request is theirs, rather than widening the
    // policy to Edit and handing every employee the whole module.

    [SkippableFact]
    public async Task AnEmployeeAmendsTheirOwnPendingRequest()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ActAsAsync(provider, _employeeId);

        DateOnly monday = NextMonday(SoonEnough());

        LeaveRequestResult booked = await BookAsync(provider, monday, monday.AddDays(4));

        LeaveRequestResult amended = await Resolve<ILeaveRequestService>(provider)
            .AmendMineAsync(booked.Request!.Id, new LeaveRequestAmendment
            {
                LeaveTypeId = _annualTypeId,
                StartDate = monday,
                EndDate = monday.AddDays(2),
                Reason = "Shorter trip",
            });

        Assert.True(amended.Succeeded, $"{amended.Outcome} {amended.Reason}");
        Assert.Equal(3m, amended.Request!.TotalDays);
    }

    // Somebody else's. Not found rather than forbidden: saying "that is not yours"
    // confirms whose it is.
    [SkippableFact]
    public async Task AnEmployeeCannotAmendSomebodyElsesRequest()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        DateOnly monday = NextMonday(SoonEnough());

        LeaveRequestResult booked = await BookAsync(provider, monday, monday.AddDays(4));

        Guid colleagueId = await ColleagueAsync();
        await ActAsAsync(provider, colleagueId);

        Assert.Equal(
            LeaveRequestOutcome.NotFound,
            (await Resolve<ILeaveRequestService>(provider).AmendMineAsync(
                booked.Request!.Id,
                new LeaveRequestAmendment
                {
                    LeaveTypeId = _annualTypeId,
                    StartDate = monday,
                    EndDate = monday.AddDays(1),
                })).Outcome);
    }

    // Cancelling had the same gap, and has had it all along: an employee could book
    // leave and then not withdraw it.
    [SkippableFact]
    public async Task AnEmployeeCancelsTheirOwnRequest()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ActAsAsync(provider, _employeeId);

        DateOnly monday = NextMonday(SoonEnough());

        LeaveRequestResult booked = await BookAsync(provider, monday, monday.AddDays(4));

        LeaveRequestResult cancelled = await Resolve<ILeaveRequestService>(provider)
            .CancelMineAsync(booked.Request!.Id, "Plans changed");

        Assert.True(cancelled.Succeeded, $"{cancelled.Outcome} {cancelled.Reason}");
        Assert.Equal(LeaveRequestStatus.Cancelled, cancelled.Request!.Status);
    }

    // Leave that has begun is not a plan any more, it is time off that was taken.
    //
    // Cancelling restores the days, so without this an employee could come back from a
    // week away and hand themselves the week back. Nothing checked the dates at all,
    // so leave that had entirely finished could be cancelled too.
    [SkippableFact]
    public async Task AnEmployeeCannotCancelTheirOwnLeaveOnceItHasStarted()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ActAsAsync(provider, _employeeId);

        DateOnly monday = NextMonday(SoonEnough());

        LeaveRequestResult booked = await BookAsync(provider, monday, monday.AddDays(4));

        // Into the first morning of it.
        _clock.Advance(monday.ToDateTime(new TimeOnly(9, 0)) - _clock.GetUtcNow());

        Assert.Equal(
            LeaveRequestOutcome.AlreadyStarted,
            (await Resolve<ILeaveRequestService>(provider)
                .CancelMineAsync(booked.Request!.Id)).Outcome);
    }

    // HR keeps the power, deliberately. Somebody recalled from holiday, or an absence
    // being converted to sickness, is a real thing that happens midweek — and it is HR
    // adjusting a record rather than an employee rewriting their own balance.
    [SkippableFact]
    public async Task HrCanStillCancelLeaveThatHasAlreadyStarted()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await ActAsAsync(provider, _employeeId);

        DateOnly monday = NextMonday(SoonEnough());

        LeaveRequestResult booked = await BookAsync(provider, monday, monday.AddDays(4));

        _clock.Advance(monday.ToDateTime(new TimeOnly(9, 0)) - _clock.GetUtcNow());

        LeaveRequestResult cancelled = await Resolve<ILeaveRequestService>(provider)
            .CancelAsync(booked.Request!.Id, "Recalled from leave");

        Assert.True(cancelled.Succeeded, $"{cancelled.Outcome} {cancelled.Reason}");
        Assert.Equal(LeaveRequestStatus.Cancelled, cancelled.Request!.Status);
    }

    [SkippableFact]
    public async Task AnEmployeeCannotCancelSomebodyElsesRequest()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        DateOnly monday = NextMonday(SoonEnough());

        LeaveRequestResult booked = await BookAsync(provider, monday, monday.AddDays(4));

        Guid colleagueId = await ColleagueAsync();
        await ActAsAsync(provider, colleagueId);

        Assert.Equal(
            LeaveRequestOutcome.NotFound,
            (await Resolve<ILeaveRequestService>(provider)
                .CancelMineAsync(booked.Request!.Id)).Outcome);
    }

    // An account with no employee record — the owner is permanently in this state — has
    // no leave of its own to fix.
    [SkippableFact]
    public async Task AnAccountWithNoEmployeeRecordHasNoLeaveToAmend()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        DateOnly monday = NextMonday(SoonEnough());

        LeaveRequestResult booked = await BookAsync(provider, monday, monday.AddDays(4));

        await ActAsAsync(provider, employeeId: null);

        Assert.Equal(
            LeaveRequestOutcome.NoEmployeeRecord,
            (await Resolve<ILeaveRequestService>(provider)
                .CancelMineAsync(booked.Request!.Id)).Outcome);
    }

    private async Task<Guid> ColleagueAsync()
    {
        Guid colleagueId = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.Employees.Add(new Employee
        {
            Id = colleagueId,
            TenantId = _tenantId,
            FirstName = "Dayo",
            LastName = "Bello",
            Email = "dayo@acme.com",
            Status = EmployeeStatus.Active,
            StartDate = new DateOnly(2021, 1, 1),
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();

        return colleagueId;
    }

    // Signs the provider in as the account behind an employee. null is the owner's
    // shape: an account on the company that is nobody on the payroll.
    private async Task ActAsAsync(ServiceProvider provider, Guid? employeeId)
    {
        Guid userId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.Users.Add(new Motee.Infrastructure.Identity.ApplicationUser
            {
                Id = userId,
                FirstName = "Signed",
                LastName = "In",
                Email = $"user-{userId:N}@acme.com",
                NormalizedEmail = $"USER-{userId:N}@ACME.COM",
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
        }

        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            userId.ToString();
    }

    // steps: how many approvals the chain asks for, all landing on the same manager. Two
    // is how a test reaches a request that has one approval and is still waiting.
    private async Task<Guid> ChainAsync(ServiceProvider provider, int steps = 1)
    {
        Guid managerId = Guid.NewGuid();
        Guid managerUserId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.Employees.Add(new Employee
            {
                Id = managerId,
                TenantId = _tenantId,
                FirstName = "Cara",
                LastName = "Nwosu",
                Email = "cara@acme.com",
                Status = EmployeeStatus.Active,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });

            seed.Users.Add(new Motee.Infrastructure.Identity.ApplicationUser
            {
                Id = managerUserId,
                FirstName = "Cara",
                LastName = "Nwosu",
                Email = "cara@acme.com",
                NormalizedEmail = "CARA@ACME.COM",
                EmailConfirmed = true,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            // Ties this account to the company: ICurrentEmployee reads the membership.
            seed.TenantMemberships.Add(new Motee.Domain.Tenants.TenantMembership
            {
                Id = Guid.NewGuid(),
                UserId = managerUserId,
                TenantId = _tenantId,
                EmployeeId = managerId,
                Status = Motee.Domain.Tenants.MembershipStatus.Active,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            Employee subject = await seed.Employees.FirstAsync(e => e.Id == _employeeId);
            subject.ManagerId = managerId;

            await seed.SaveChangesAsync();
        }

        // A second step goes to somebody else, not to the manager again.
        //
        // It used to be two line-manager steps, which both resolved to the same person —
        // and a step whose only possible approver has already approved an earlier one now
        // completes itself rather than asking them twice. So a chain built that way is
        // finished by a single decision, and a test that needs one approval given and the
        // request still waiting has to ask two different people.
        Guid? reviewerLevelId = steps > 1 ? await ReviewerAsync() : null;

        ApprovalTemplateResult created = await Resolve<IApprovalTemplateService>(provider)
            .CreateAsync(new ApprovalTemplateRequest
            {
                DocumentType = ApprovalDocumentTypes.LeaveRequest,
                Name = "Leave approval",
                IsDefault = true,
                Steps =
                [
                    new ApprovalTemplateStepRequest
                    {
                        Label = "Manager review",
                        Approver = ApproverResolver.LineManager,
                        Required = true,
                    },
                    .. reviewerLevelId is Guid level
                        ?
                        [
                            new ApprovalTemplateStepRequest
                            {
                                Label = "HR review",
                                Approver = ApproverResolver.Role,
                                RoleId = level,
                                Required = true,
                            },
                        ]
                        : Array.Empty<ApprovalTemplateStepRequest>(),
                ],
            });

        Assert.True(created.Succeeded, created.Outcome.ToString());

        return managerUserId;
    }

    // Somebody other than the line manager who can answer a second step: one access
    // level, held by one person who is nobody's manager here.
    private async Task<Guid> ReviewerAsync()
    {
        Guid levelId = Guid.NewGuid();
        Guid reviewerEmployeeId = Guid.NewGuid();
        Guid reviewerUserId = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.AccessLevels.Add(new AccessLevel
        {
            Id = levelId,
            TenantId = _tenantId,
            Name = "HR Review",
            Status = AccessLevelStatus.Active,
            Kind = AccessLevelKind.Custom,
            Scope = DataScope.Everything,
            Permissions = [],
        });

        seed.Employees.Add(new Employee
        {
            Id = reviewerEmployeeId,
            TenantId = _tenantId,
            FirstName = "Femi",
            LastName = "Adeleke",
            Email = "femi@acme.com",
            Status = EmployeeStatus.Active,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

        seed.Users.Add(new Motee.Infrastructure.Identity.ApplicationUser
        {
            Id = reviewerUserId,
            FirstName = "Femi",
            LastName = "Adeleke",
            Email = "femi@acme.com",
            NormalizedEmail = "FEMI@ACME.COM",
            EmailConfirmed = true,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        seed.TenantMemberships.Add(new Motee.Domain.Tenants.TenantMembership
        {
            Id = Guid.NewGuid(),
            UserId = reviewerUserId,
            TenantId = _tenantId,
            EmployeeId = reviewerEmployeeId,
            Status = Motee.Domain.Tenants.MembershipStatus.Active,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        seed.UserAccessLevels.Add(new UserAccessLevel
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            UserId = reviewerUserId,
            AccessLevelId = levelId,
            AssignedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();

        return levelId;
    }

    [SkippableFact]
    public async Task LeaveOverlappingExistingLeaveIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        DateOnly monday = NextMonday(SoonEnough());

        Assert.True((await BookAsync(provider, monday, monday.AddDays(4))).Succeeded);

        LeaveRequestResult clash = await BookAsync(
            provider, monday.AddDays(2), monday.AddDays(6));

        Assert.Equal(LeaveRequestOutcome.Overlaps, clash.Outcome);
    }

    [SkippableFact]
    public async Task ARangeOfOnlyWeekendsIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        DateOnly saturday = NextMonday(SoonEnough()).AddDays(-2);

        LeaveRequestResult booked = await BookAsync(provider, saturday, saturday.AddDays(1));

        Assert.Equal(LeaveRequestOutcome.NoWorkingDays, booked.Outcome);
    }

    [SkippableFact]
    public async Task AHalfDayAcrossARangeIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        DateOnly monday = NextMonday(SoonEnough());

        LeaveRequestResult booked = await BookAsync(
            provider, monday, monday.AddDays(4), halfDay: true);

        Assert.Equal(LeaveRequestOutcome.InvalidDates, booked.Outcome);
    }

    // Cancelling gives the days back. Without it somebody's balance is permanently down
    // for a holiday they never took.
    [SkippableFact]
    public async Task CancellingReturnsTheDays()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync(annualDays: 10m);

        DateOnly monday = NextMonday(SoonEnough());

        LeaveRequestResult booked = await BookAsync(provider, monday, monday.AddDays(4));
        Assert.True(booked.Succeeded);

        ILeaveBalanceService balances = Resolve<ILeaveBalanceService>(provider);

        Assert.Equal(
            5m,
            (await balances.ForAsync(_employeeId, _annualTypeId, monday))!.Available);

        LeaveRequestResult cancelled = await Resolve<ILeaveRequestService>(provider)
            .CancelAsync(booked.Request!.Id, "Trip called off");

        Assert.True(cancelled.Succeeded, cancelled.Outcome.ToString());
        Assert.Equal(LeaveRequestStatus.Cancelled, cancelled.Request!.Status);

        Assert.Equal(
            10m,
            (await balances.ForAsync(_employeeId, _annualTypeId, monday))!.Available);
    }

    // The quote is what the form shows while somebody is still picking dates. It has to
    // give the same answer the submission will, or the form lies.
    [SkippableFact]
    public async Task TheQuoteAgreesWithWhatSubmittingWouldDo()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync(annualDays: 10m);

        DateOnly monday = NextMonday(SoonEnough());

        ILeaveRequestService leave = Resolve<ILeaveRequestService>(provider);

        LeaveQuoteDto quote = await leave.QuoteAsync(new LeaveQuoteRequest
        {
            EmployeeId = _employeeId,
            LeaveTypeId = _annualTypeId,
            StartDate = monday,
            EndDate = monday.AddDays(4),
        }, Viewer.Everything);

        Assert.Empty(quote.Problems);
        Assert.Equal(5m, quote.TotalDays);
        Assert.Equal(10m, quote.AvailableBefore);
        Assert.Equal(5m, quote.AvailableAfter);

        LeaveRequestResult booked = await BookAsync(provider, monday, monday.AddDays(4));

        Assert.True(booked.Succeeded);
        Assert.Equal(quote.TotalDays, booked.Request!.TotalDays);
    }

    // Why ten calendar days cost six. Listed rather than summarised, because "4 days
    // excluded" invites somebody to check and find nothing to check against.
    [SkippableFact]
    public async Task TheQuoteExplainsTheDaysThatCostNothing()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        DateOnly monday = NextMonday(SoonEnough());

        LeaveQuoteDto quote = await Resolve<ILeaveRequestService>(provider)
            .QuoteAsync(new LeaveQuoteRequest
            {
                EmployeeId = _employeeId,
                LeaveTypeId = _annualTypeId,
                StartDate = monday,
                EndDate = monday.AddDays(11),
            }, Viewer.Everything);

        // One weekend falls inside a twelve-day range.
        Assert.Equal(2, quote.NonWorkingDays.Count);
        Assert.All(quote.NonWorkingDays, day => Assert.Equal("Weekend", day.Reason));
    }

    // Somebody contracted for Monday, Wednesday and Friday. A week off costs them three
    // days, not five.
    //
    // Their allowance is already pro-rated to three fifths by the same schedule, so
    // charging the full week took the part-time reduction twice and left them with about
    // half the time off a full-timer gets from the same policy.
    [SkippableFact]
    public async Task APartTimerIsChargedOnlyForTheDaysTheyWork()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await OnAThreeDayWeekAsync();

        DateOnly monday = NextMonday(SoonEnough());

        LeaveQuoteDto quote = await Resolve<ILeaveRequestService>(provider)
            .QuoteAsync(new LeaveQuoteRequest
            {
                EmployeeId = _employeeId,
                LeaveTypeId = _annualTypeId,
                StartDate = monday,
                EndDate = monday.AddDays(4),
            }, Viewer.Everything);

        Assert.Equal(3m, quote.TotalDays);

        // And it says why, in words that do not read as a mistake on their own screen.
        Assert.Equal(2, quote.NonWorkingDays.Count);
        Assert.All(
            quote.NonWorkingDays,
            day => Assert.Equal("Not a working day for you", day.Reason));
    }

    // The range is a working week and none of it is theirs.
    [SkippableFact]
    public async Task ARangeOutsideTheirPatternIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await OnAThreeDayWeekAsync();

        DateOnly tuesday = NextMonday(SoonEnough()).AddDays(1);

        LeaveRequestResult booked = await BookAsync(provider, tuesday, tuesday);

        Assert.Equal(LeaveRequestOutcome.NoWorkingDays, booked.Outcome);
    }

    // ── the scheme's booking rules ──────────────────────────────────────────
    //
    // A leave scheme carries four of them — notice, the longest unbroken stretch,
    // whether half days may be taken, and whether the balance may go below zero. All
    // four were saved, returned in the scheme DTO and shown on the settings screen, and
    // not one of them was ever read when a request was validated. A company set
    // twenty-eight days' notice, saw twenty-eight on the screen, and leave booked
    // tomorrow went through.
    //
    // Where the policy has the same setting, the scheme may only make an existing rule
    // stricter — it cannot invent one the policy switched off. That matters most for
    // sickness: a policy with no notice requirement means "you cannot give notice for
    // this", and a scheme-wide twenty-eight days must not make being ill a planning
    // exercise.

    [SkippableFact]
    public async Task TheSchemesNoticeIsEnforcedWhenItIsStricterThanThePolicys()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        // The seeded annual policy asks for 14 days; the scheme asks for 28.
        await OnASchemeAsync(provider, minNoticeDays: 28);

        DateOnly inThreeWeeks = NextMonday(Pinned.AddDays(21));

        LeaveRequestResult booked = await BookAsync(provider, inThreeWeeks, inThreeWeeks);

        Assert.Equal(LeaveRequestOutcome.InsufficientNotice, booked.Outcome);
        Assert.Contains("28", booked.Reason!, StringComparison.Ordinal);
    }

    // The policy's own figure still answers where the scheme is silent, so turning this
    // on has not replaced one rule with the other.
    [SkippableFact]
    public async Task ASchemeSilentOnNoticeLeavesThePolicysInForce()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await OnASchemeAsync(provider, minNoticeDays: 0);

        DateOnly tomorrow = Pinned.AddDays(1);

        LeaveRequestResult booked = await BookAsync(provider, tomorrow, tomorrow);

        Assert.Equal(LeaveRequestOutcome.InsufficientNotice, booked.Outcome);
        Assert.Contains("14", booked.Reason!, StringComparison.Ordinal);
    }

    // Today is not notice.
    //
    // The check read StartDate > today, which excluded the first day from the rule
    // altogether: a fortnight's notice could be satisfied by asking on the morning.
    [SkippableFact]
    public async Task LeaveStartingTodayDoesNotSatisfyTheNoticeRule()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        // The seeded annual policy asks for 14 days. Pinned is a Monday, so this is a
        // working day and the refusal can only be about notice.
        LeaveRequestResult booked = await BookAsync(provider, Pinned, Pinned);

        Assert.Equal(LeaveRequestOutcome.InsufficientNotice, booked.Outcome);
    }

    // Same hole, the other side of it: a past date skipped the rule too. Backdating is
    // meant to be protected by a policy asking for no notice, not by any date at all
    // escaping a policy that does.
    [SkippableFact]
    public async Task BackdatedLeaveDoesNotEscapeANoticeRule()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        DateOnly lastFriday = Pinned.AddDays(-3);

        LeaveRequestResult booked = await BookAsync(provider, lastFriday, lastFriday);

        Assert.Equal(LeaveRequestOutcome.InsufficientNotice, booked.Outcome);
    }

    // The rule that protects backdated sickness. The sick policy asks for no notice,
    // which is a statement that notice does not apply to it — so a scheme-wide figure
    // must not reach it.
    [SkippableFact]
    public async Task TheSchemesNoticeDoesNotReachALeaveTypeThePolicyExempts()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await OnASchemeAsync(provider, minNoticeDays: 28);

        // The Friday before. Pinned is a Monday, so "yesterday" is a weekend and would
        // be refused for costing nothing, which is a different rule entirely.
        DateOnly lastFriday = Pinned.AddDays(-3);

        LeaveRequestResult booked = await BookAsync(
            provider, lastFriday, lastFriday, typeId: _sickTypeId);

        Assert.True(booked.Succeeded, booked.Outcome.ToString());
    }

    [SkippableFact]
    public async Task TheSchemeCanForbidHalfDays()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await OnASchemeAsync(provider, allowHalfDays: false);

        DateOnly monday = NextMonday(SoonEnough());

        LeaveRequestResult booked = await BookAsync(
            provider, monday, monday, halfDay: true);

        Assert.Equal(LeaveRequestOutcome.InvalidDates, booked.Outcome);

        Assert.Contains(
            "half day", booked.Reason!, StringComparison.OrdinalIgnoreCase);
    }

    // The one that relaxes rather than tightens: the scheme says the balance may go
    // below zero, so asking for more than is left is a decision for the approver.
    [SkippableFact]
    public async Task TheSchemeCanAllowTheBalanceToGoNegative()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync(annualDays: 5m);

        await OnASchemeAsync(provider, annualDays: 5m, allowNegativeBalance: true);

        DateOnly monday = NextMonday(SoonEnough());

        LeaveRequestResult booked = await BookAsync(provider, monday, monday.AddDays(11));

        Assert.True(booked.Succeeded, $"{booked.Outcome}: {booked.Reason}");
    }

    // And without it, the same request is refused — so the test above is about the
    // setting rather than about the balance check having gone missing.
    [SkippableFact]
    public async Task WithoutThatTheBalanceStillRefuses()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync(annualDays: 5m);

        await OnASchemeAsync(provider, annualDays: 5m);

        DateOnly monday = NextMonday(SoonEnough());

        LeaveRequestResult booked = await BookAsync(provider, monday, monday.AddDays(11));

        Assert.Equal(LeaveRequestOutcome.InsufficientBalance, booked.Outcome);
    }

    // Enrols the fixture's employee on a scheme carrying the booking rules under test.
    // Built through the service rather than by hand, so it is the same scheme a company
    // could configure on the settings screen.
    private async Task OnASchemeAsync(
        ServiceProvider provider,
        int minNoticeDays = 0,
        int maxConsecutiveDays = 0,
        bool allowHalfDays = true,
        bool allowNegativeBalance = false,
        decimal annualDays = 30m)
    {
        LeaveSchemeResult created = await Resolve<ILeaveSchemeService>(provider)
            .CreateAsync(new LeaveSchemeRequest
            {
                Name = "Standard Leave Scheme",
                Status = LeaveSchemeStatus.Active,
                MinNoticeDays = minNoticeDays,
                MaxConsecutiveDays = maxConsecutiveDays,
                AllowHalfDays = allowHalfDays,
                AllowNegativeBalance = allowNegativeBalance,
                Entitlements =
                [
                    new LeaveSchemeEntitlement
                    {
                        LeaveTypeId = _annualTypeId,
                        Amount = annualDays,
                    },
                ],
            });

        Assert.True(created.Succeeded, created.Outcome.ToString());

        LeaveSchemeResult assigned = await Resolve<ILeaveSchemeService>(provider)
            .AssignAsync(new AssignLeaveSchemeRequest
            {
                EmployeeId = _employeeId,
                SchemeId = created.Scheme!.Id,
                EffectiveFrom = new DateOnly(2026, 1, 1),
            });

        Assert.True(assigned.Succeeded, assigned.Outcome.ToString());
    }

    // Puts the fixture's employee on a Monday/Wednesday/Friday schedule.
    private async Task OnAThreeDayWeekAsync()
    {
        Guid scheduleId = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.WorkSchedules.Add(new Domain.Attendance.WorkSchedule
        {
            Id = scheduleId,
            TenantId = _tenantId,
            Name = "Part-time",
            Days = new Dictionary<DayOfWeek, Domain.Attendance.WorkingHours>
            {
                [DayOfWeek.Monday] = new(new TimeOnly(9, 0), new TimeOnly(17, 0)),
                [DayOfWeek.Wednesday] = new(new TimeOnly(9, 0), new TimeOnly(17, 0)),
                [DayOfWeek.Friday] = new(new TimeOnly(9, 0), new TimeOnly(17, 0)),
            },
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

        // Saved before the employee points at it: there is no navigation property for EF
        // to order the two by, so one round trip writes the foreign key first.
        await seed.SaveChangesAsync();

        Employee employee = await seed.Employees.FirstAsync(
            candidate => candidate.Id == _employeeId);

        employee.WorkScheduleId = scheduleId;

        await seed.SaveChangesAsync();
    }

    // ── where they can be reached ───────────────────────────────────────────
    //
    // A number and an address for the duration, which is the one thing a leave form asks
    // for that nothing in the record answers: the phone on their profile is the one they
    // leave behind, and the address is where they live rather than where they will be.
    // Both optional — most leave needs neither — and both kept with the request rather
    // than on the employee, because they are true for one trip and not afterwards.

    [SkippableFact]
    public async Task ARequestCanSayWhereToReachThem()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        DateOnly monday = NextMonday(SoonEnough());

        LeaveRequestResult booked = await Resolve<ILeaveRequestService>(provider)
            .SubmitAsync(new LeaveRequestSubmission
            {
                EmployeeId = _employeeId,
                LeaveTypeId = _annualTypeId,
                StartDate = monday,
                EndDate = monday.AddDays(4),
                Reason = "Holiday",
                ContactPhone = "08098765432",
                ContactAddress = "14 Marina Road, Lagos",
            });

        Assert.True(booked.Succeeded, booked.Outcome.ToString());
        Assert.Equal("08098765432", booked.Request!.ContactPhone);
        Assert.Equal("14 Marina Road, Lagos", booked.Request.ContactAddress);

        // And on the way back out, which is where an approver reads them.
        LeaveRequestDto reread = (await Resolve<ILeaveRequestService>(provider)
            .GetAsync(booked.Request.Id, Viewer.Everything))!;

        Assert.Equal("08098765432", reread.ContactPhone);
        Assert.Equal("14 Marina Road, Lagos", reread.ContactAddress);
    }

    [SkippableFact]
    public async Task ARequestWithoutThemIsStillAccepted()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        DateOnly monday = NextMonday(SoonEnough());

        LeaveRequestResult booked = await BookAsync(provider, monday, monday.AddDays(4));

        Assert.True(booked.Succeeded, booked.Outcome.ToString());
        Assert.Null(booked.Request!.ContactPhone);
        Assert.Null(booked.Request.ContactAddress);
    }

    private static DateOnly NextMonday(DateOnly from)
    {
        DateOnly day = from;

        while (day.DayOfWeek != DayOfWeek.Monday)
        {
            day = day.AddDays(1);
        }

        return day;
    }
}
