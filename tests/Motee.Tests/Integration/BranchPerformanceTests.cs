using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Branches;
using Motee.Application.Employees;
using Motee.Application.Organisation;
using Motee.Domain.Branches;
using Motee.Domain.Employees;
using Motee.Domain.Organisation;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Identity;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// Branch performance: the targets a company sets, and the reports it schedules on them.
//
// Two things are pinned hardest here, because both are the kind of fault that looks fine
// on screen and is only discovered from the consequences.
//
// The first is that a settings save *merges*. The screen changes one target and posts
// that one; replacing the dictionary would quietly reset the other nine to the product
// default, and a company that had carefully set attendance to 98 would find it back at 95
// after somebody adjusted the rating target. Nothing in the UI would show it.
//
// The second is when the next run date moves. It moves when the cadence changes and when
// a paused report is switched back on past its date — and it must *not* move when
// somebody edits the recipients. Adding a name on the Sunday before a Monday report would
// otherwise skip that Monday without telling anybody.
[Collection(PostgresCollection.Name)]
public class BranchPerformanceTests(PostgresFixture fixture)
{
    // A Tuesday, mid-month and mid-quarter on purpose: "next Monday", "the first of next
    // month" and "the start of next quarter" are each unambiguous from here, which they
    // would not be from the 1st or from a Monday.
    private static readonly DateOnly Pinned = new(2026, 6, 16);

    private readonly MovableClock _clock = new(
        new DateTimeOffset(Pinned.ToDateTime(new TimeOnly(8, 0)), TimeSpan.Zero));

    private Guid _tenantId;
    private Guid _ownerUserId;
    private Guid _departmentId;
    private Guid _lagosId;
    private Guid _abujaId;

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
        _ownerUserId = registration.UserId;

        ServiceProvider provider = fixture.BuildProvider(
            services => services.AddSingleton<TimeProvider>(_clock));

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            _ownerUserId.ToString();

        _departmentId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Operations", Code = "OPS" }))
            .Department!.Id;

        _lagosId = await BranchAsync(provider, "Lagos Island", "LGI");
        _abujaId = await BranchAsync(provider, "Abuja Central", "ABJ");

        return provider;
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static IBranchPerformanceService Performance(ServiceProvider provider) =>
        Resolve<IBranchPerformanceService>(provider);

    private static async Task<Guid> BranchAsync(
        ServiceProvider provider,
        string name,
        string code)
    {
        BranchResult result = await Resolve<IBranchService>(provider)
            .CreateAsync(new BranchRequest { Name = name, Code = code });

        Assert.True(result.Succeeded);

        return result.Branch!.Id;
    }

    private async Task<Guid> HireAsync(ServiceProvider provider, string first) =>
        (await Resolve<IEmployeeService>(provider).CreateAsync(new EmployeeRequest
        {
            FirstName = first,
            LastName = "Adeyemi",
            Email = $"{first.ToLowerInvariant()}@acme.com",
            Phone = "08012345678",
            JobTitle = "Branch Manager",
            DepartmentId = _departmentId,
            EmploymentType = EmploymentType.FullTime,
            Status = EmployeeStatus.Active,
            StartDate = new DateOnly(2021, 1, 10),
        })).Employee!.Id;

    // Straight onto the row, for the same reason the report delivery tests do it:
    // EmployeeLifecycle.CanMove refuses most of these as a transition, and what is under
    // test is who may receive a report at a given status, not how they got there.
    private async Task StatusAsync(Guid employeeId, EmployeeStatus status)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        Employee row = await seed.Employees.FirstAsync(employee => employee.Id == employeeId);

        row.Status = status;

        await seed.SaveChangesAsync();
    }

    // An account for an employee, which is the second half of "can this person receive a
    // report": in post, and able to sign in to open it.
    private async Task AccountAsync(Guid employeeId, string handle)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        Guid userId = Guid.NewGuid();

        seed.Users.Add(new ApplicationUser
        {
            Id = userId,
            FirstName = handle,
            LastName = "Adeyemi",
            Email = $"{handle}@acme.com",
            NormalizedEmail = $"{handle.ToUpperInvariant()}@ACME.COM",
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
    }

    private async Task DeliveryAsync(
        Guid scheduleId,
        string scheduleName,
        DateTimeOffset sentAt,
        string period)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.BranchReportDeliveries.Add(new BranchReportDelivery
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            ScheduleId = scheduleId,
            ScheduleName = scheduleName,
            SentAt = sentAt,
            Recipients = ["Regional Manager"],
            PeriodLabel = period,
            BranchCount = 2,
            Trigger = BranchReportTrigger.Scheduled,
        });

        await seed.SaveChangesAsync();
    }

    private static BranchReportScheduleRequest WeeklyFor(
        params BranchReportRecipientRequest[] recipients) =>
        new()
        {
            Name = "Weekly Branch Performance Report",
            Frequency = BranchReportFrequency.Weekly,
            Weekday = BranchReportWeekday.Monday,
            SendAt = new TimeOnly(8, 0),
            Kpis = [BranchKpi.TaskCompletion, BranchKpi.Compliance],
            Recipients = recipients,
        };

    private static BranchReportRecipientRequest Outside(string email) =>
        new() { Name = "Regional Owner", Email = email };

    // ── targets ─────────────────────────────────────────────────────────────

    // Declared, not seeded. A company that has never opened the screen still has targets,
    // and a row of nulls would read as "target nought" on the seven indicators where
    // higher is better — which is the opposite of unset.
    [SkippableFact]
    public async Task TargetsStartAtTheProductDefaults()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        BranchPerformanceSettingsDto settings = await Performance(provider).SettingsAsync();

        Assert.Equal(10, settings.Targets.Count);
        Assert.Equal(90m, settings.Targets[BranchKpi.TaskCompletion]);
        Assert.Equal(95m, settings.Targets[BranchKpi.Attendance]);
        Assert.Equal(3.5m, settings.Targets[BranchKpi.Rating]);
        Assert.Null(settings.UpdatedAt);

        // The frontend's DEFAULT_SCORE_KPIS, in its order — the settings panel renders
        // the list in the order it comes back, so the order is part of the contract.
        Assert.Equal<BranchKpi>(
            [
                BranchKpi.TaskCompletion,
                BranchKpi.Compliance,
                BranchKpi.Training,
                BranchKpi.Attendance,
            ],
            settings.ScoreKpis);
    }

    // The fault this guards is invisible: the screen posts one target, and a save that
    // replaced the map would put the other nine back to default without a word.
    [SkippableFact]
    public async Task SavingOneTargetLeavesTheOthersAlone()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await Performance(provider).SaveSettingsAsync(new BranchPerformanceSettingsRequest
        {
            Targets = new Dictionary<BranchKpi, decimal> { [BranchKpi.Attendance] = 98m },
        });

        await Performance(provider).SaveSettingsAsync(new BranchPerformanceSettingsRequest
        {
            Targets = new Dictionary<BranchKpi, decimal> { [BranchKpi.Rating] = 4.2m },
        });

        BranchPerformanceSettingsDto settings = await Performance(provider).SettingsAsync();

        Assert.Equal(98m, settings.Targets[BranchKpi.Attendance]);
        Assert.Equal(4.2m, settings.Targets[BranchKpi.Rating]);
        Assert.Equal(90m, settings.Targets[BranchKpi.TaskCompletion]);
        Assert.NotNull(settings.UpdatedAt);
    }

    // Per indicator, because the units differ. One rule for all ten would either admit an
    // attendance figure of 150 or refuse an overdue-task count of 120.
    [SkippableTheory]
    [InlineData(BranchKpi.Attendance, 150)]
    [InlineData(BranchKpi.Compliance, 101)]
    [InlineData(BranchKpi.Rating, 7)]
    [InlineData(BranchKpi.Rating, 0)]
    [InlineData(BranchKpi.OverdueTasks, -1)]
    public async Task ATargetOutOfRangeIsRefusedAndNamesTheIndicator(
        BranchKpi kpi,
        int target)
    {
        await using ServiceProvider provider = await ArrangeAsync();

        BranchPerformanceResult result = await Performance(provider)
            .SaveSettingsAsync(new BranchPerformanceSettingsRequest
            {
                Targets = new Dictionary<BranchKpi, decimal> { [kpi] = target },
            });

        Assert.False(result.Succeeded);
        Assert.Equal(BranchReportRefusal.TargetOutOfRange, result.Refusal);
        Assert.Equal(kpi, result.Offending);
    }

    // A count has no ceiling worth enforcing short of the absurd: a hundred and twenty
    // overdue tasks is a real figure for a large site, and refusing it would be the
    // product telling a manager their own backlog is impossible.
    [SkippableFact]
    public async Task ACountTargetAboveAHundredIsAccepted()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        BranchPerformanceResult result = await Performance(provider)
            .SaveSettingsAsync(new BranchPerformanceSettingsRequest
            {
                Targets = new Dictionary<BranchKpi, decimal>
                {
                    [BranchKpi.OverdueTasks] = 120m,
                },
            });

        Assert.True(result.Succeeded);
        Assert.Equal(120m, result.Settings!.Targets[BranchKpi.OverdueTasks]);
    }

    // Nothing is written when one target in the batch is wrong. A save that applied four
    // of five and refused the fifth would leave the screen showing figures the company
    // never agreed to.
    [SkippableFact]
    public async Task NothingIsSavedWhenOneTargetInTheBatchIsWrong()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        BranchPerformanceResult result = await Performance(provider)
            .SaveSettingsAsync(new BranchPerformanceSettingsRequest
            {
                Targets = new Dictionary<BranchKpi, decimal>
                {
                    [BranchKpi.Attendance] = 97m,
                    [BranchKpi.Rating] = 9m,
                },
            });

        Assert.False(result.Succeeded);

        BranchPerformanceSettingsDto settings = await Performance(provider).SettingsAsync();

        Assert.Equal(95m, settings.Targets[BranchKpi.Attendance]);
        Assert.Null(settings.UpdatedAt);
    }

    // Null means "leave the score alone"; empty means "score on nothing". Only the second
    // is refused, and it has to be, because it renders as every branch scoring nought.
    [SkippableFact]
    public async Task AnEmptyHeadlineScoreIsRefused()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        BranchPerformanceResult result = await Performance(provider)
            .SaveSettingsAsync(new BranchPerformanceSettingsRequest { ScoreKpis = [] });

        Assert.False(result.Succeeded);
        Assert.Equal(BranchReportRefusal.NoScoreKpis, result.Refusal);
    }

    [SkippableFact]
    public async Task TheHeadlineScoreIsSavedWithoutDuplicates()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await Performance(provider).SaveSettingsAsync(new BranchPerformanceSettingsRequest
        {
            ScoreKpis = [BranchKpi.Attendance, BranchKpi.Rating, BranchKpi.Attendance],
        });

        BranchPerformanceSettingsDto settings = await Performance(provider).SettingsAsync();

        Assert.Equal<BranchKpi>([BranchKpi.Attendance, BranchKpi.Rating], settings.ScoreKpis);
    }

    // ── schedules ───────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task AScheduleIsStoredWithItsRecipientsAndNextRun()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid bola = await HireAsync(provider, "Bola");

        BranchReportResult result = await Performance(provider).SaveScheduleAsync(
            null,
            WeeklyFor(
                new BranchReportRecipientRequest { EmployeeId = bola },
                Outside("owner@franchise.example")) with
            {
                BranchIds = [_lagosId, _abujaId],
            });

        Assert.True(result.Succeeded, result.Refusal.ToString());

        BranchReportScheduleDto schedule = result.Schedule!;

        // Pinned is a Tuesday; the next Monday is the 22nd.
        Assert.Equal(new DateOnly(2026, 6, 22), schedule.NextRunOn);
        Assert.Equal(new TimeOnly(8, 0), schedule.SendAt);
        Assert.Equal(BranchReportFormat.Xlsx, schedule.Format);
        Assert.True(schedule.IsActive);
        Assert.Equal(2, schedule.BranchIds.Count);
        Assert.Equal("Owner Okafor", schedule.CreatedBy);
        Assert.Equal(2, schedule.Recipients.Count);
        Assert.Null(schedule.LastSentAt);

        Assert.Single(
            schedule.Recipients,
            recipient => recipient.EmployeeId == bola && !recipient.CanReceive);

        Assert.Single(
            schedule.Recipients,
            recipient => recipient.Email == "owner@franchise.example" && recipient.CanReceive);
    }

    // The exception the Report Studio refuses outright. A saved report can hold salaries
    // and an address has no permissions; a branch KPI summary is a different thing, and
    // the frontend confirmed outside recipients are wanted for it.
    [SkippableFact]
    public async Task AnOutsideAddressIsAcceptedWithoutAnEmployee()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        BranchReportResult result = await Performance(provider)
            .SaveScheduleAsync(null, WeeklyFor(Outside("regional@franchise.example")));

        Assert.True(result.Succeeded, result.Refusal.ToString());
        Assert.Null(result.Schedule!.Recipients[0].EmployeeId);
        Assert.True(result.Schedule.Recipients[0].CanReceive);
    }

    // "missing@tld" is the one worth naming: FluentValidation's own EmailAddress() takes
    // it, and no mail server would deliver to it. Blank is a different refusal, because a
    // recipient with neither a colleague nor an address has nowhere to send to at all.
    [SkippableTheory]
    [InlineData("not-an-address", BranchReportRefusal.RecipientAddressInvalid)]
    [InlineData("missing@tld", BranchReportRefusal.RecipientAddressInvalid)]
    [InlineData("two@at@signs.com", BranchReportRefusal.RecipientAddressInvalid)]
    [InlineData("  ", BranchReportRefusal.RecipientNeedsAnAddress)]
    public async Task ABadOutsideAddressIsRefused(
        string email,
        BranchReportRefusal expected)
    {
        await using ServiceProvider provider = await ArrangeAsync();

        BranchReportResult result = await Performance(provider)
            .SaveScheduleAsync(null, WeeklyFor(Outside(email)));

        Assert.False(result.Succeeded);
        Assert.Equal(expected, result.Refusal);
    }

    // Refused at setup rather than discovered on the first of the month, where it would
    // be a foreign key violation inside a background run nobody is watching.
    [SkippableFact]
    public async Task AnUnknownRecipientIsRefused()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid stranger = Guid.NewGuid();

        BranchReportResult result = await Performance(provider).SaveScheduleAsync(
            null,
            WeeklyFor(new BranchReportRecipientRequest { EmployeeId = stranger }));

        Assert.False(result.Succeeded);
        Assert.Equal(BranchReportRefusal.UnknownRecipient, result.Refusal);
        Assert.Equal(stranger.ToString(), result.Offending);
    }

    [SkippableFact]
    public async Task AnUnknownBranchIsRefused()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid nowhere = Guid.NewGuid();

        BranchReportResult result = await Performance(provider).SaveScheduleAsync(
            null,
            WeeklyFor(Outside("regional@franchise.example")) with
            {
                BranchIds = [_lagosId, nowhere],
            });

        Assert.False(result.Succeeded);
        Assert.Equal(BranchReportRefusal.UnknownBranch, result.Refusal);
        Assert.Equal(nowhere.ToString(), result.Offending);
    }

    [SkippableFact]
    public async Task EditingAScheduleThatDoesNotExistIsRefused()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        BranchReportResult result = await Performance(provider).SaveScheduleAsync(
            Guid.NewGuid(),
            WeeklyFor(Outside("regional@franchise.example")));

        Assert.False(result.Succeeded);
        Assert.Equal(BranchReportRefusal.ScheduleNotFound, result.Refusal);
    }

    // The one that would be found from the consequences. Somebody adds a name on the
    // Sunday before a Monday report; if the edit pushed the date a week out, that Monday
    // is silently skipped and the first anybody knows is a report that did not arrive.
    [SkippableFact]
    public async Task EditingTheRecipientsLeavesTheNextRunAlone()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        BranchReportScheduleDto created = (await Performance(provider)
            .SaveScheduleAsync(null, WeeklyFor(Outside("first@franchise.example"))))
            .Schedule!;

        // The Sunday before the Monday it is due on.
        _clock.Advance(TimeSpan.FromDays(5));

        BranchReportResult edited = await Performance(provider).SaveScheduleAsync(
            created.Id,
            WeeklyFor(Outside("first@franchise.example"), Outside("second@franchise.example")));

        Assert.True(edited.Succeeded, edited.Refusal.ToString());
        Assert.Equal(created.NextRunOn, edited.Schedule!.NextRunOn);
        Assert.Equal(2, edited.Schedule.Recipients.Count);
    }

    [SkippableFact]
    public async Task ChangingTheCadenceMovesTheNextRun()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        BranchReportScheduleDto created = (await Performance(provider)
            .SaveScheduleAsync(null, WeeklyFor(Outside("regional@franchise.example"))))
            .Schedule!;

        Assert.Equal(new DateOnly(2026, 6, 22), created.NextRunOn);

        BranchReportResult edited = await Performance(provider).SaveScheduleAsync(
            created.Id,
            WeeklyFor(Outside("regional@franchise.example")) with
            {
                Frequency = BranchReportFrequency.Monthly,
            });

        Assert.True(edited.Succeeded, edited.Refusal.ToString());
        Assert.Equal(new DateOnly(2026, 7, 1), edited.Schedule!.NextRunOn);
    }

    [SkippableFact]
    public async Task AQuarterlyScheduleIsDueAtTheStartOfTheNextQuarter()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        BranchReportResult result = await Performance(provider).SaveScheduleAsync(
            null,
            WeeklyFor(Outside("regional@franchise.example")) with
            {
                Frequency = BranchReportFrequency.Quarterly,
            });

        Assert.True(result.Succeeded, result.Refusal.ToString());
        Assert.Equal(new DateOnly(2026, 7, 1), result.Schedule!.NextRunOn);
    }

    // Replaced, not merged. Matching rows up one by one would be the same writes with
    // more ways to go wrong, and a recipient removed on the screen has to be gone.
    [SkippableFact]
    public async Task RecipientsAreReplacedWholesale()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        BranchReportScheduleDto created = (await Performance(provider).SaveScheduleAsync(
            null,
            WeeklyFor(Outside("first@franchise.example"), Outside("second@franchise.example"))))
            .Schedule!;

        Assert.Equal(2, created.Recipients.Count);

        BranchReportResult edited = await Performance(provider).SaveScheduleAsync(
            created.Id,
            WeeklyFor(Outside("third@franchise.example")));

        Assert.True(edited.Succeeded, edited.Refusal.ToString());

        BranchReportRecipientDto only = Assert.Single(edited.Schedule!.Recipients);

        Assert.Equal("third@franchise.example", only.Email);

        await using MoteeDbContext check = fixture.CreateContext(_tenantId);

        Assert.Equal(1, await check.BranchReportRecipients.CountAsync());
    }

    // InPost rather than Active exactly, which is the same pair the Report Studio's
    // recipients are judged on: probation, sick leave and notice are all still
    // employment, and the two screens must not disagree about who receives a report.
    [SkippableTheory]
    [InlineData(EmployeeStatus.Probation, true)]
    [InlineData(EmployeeStatus.OnLeave, true)]
    [InlineData(EmployeeStatus.Offboarding, true)]
    [InlineData(EmployeeStatus.Inactive, false)]
    [InlineData(EmployeeStatus.Pending, false)]
    public async Task WhetherAColleagueCanReceiveFollowsTheirStanding(
        EmployeeStatus status,
        bool expected)
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid bola = await HireAsync(provider, "Bola");

        await AccountAsync(bola, "bola");
        await StatusAsync(bola, status);

        BranchReportResult result = await Performance(provider).SaveScheduleAsync(
            null,
            WeeklyFor(new BranchReportRecipientRequest { EmployeeId = bola }));

        Assert.True(result.Succeeded, result.Refusal.ToString());
        Assert.Equal(expected, result.Schedule!.Recipients[0].CanReceive);
    }

    // ── pausing and resuming ────────────────────────────────────────────────

    [SkippableFact]
    public async Task PausingLeavesTheNextRunAlone()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        BranchReportScheduleDto created = (await Performance(provider)
            .SaveScheduleAsync(null, WeeklyFor(Outside("regional@franchise.example"))))
            .Schedule!;

        BranchReportResult paused = await Performance(provider)
            .SetScheduleActiveAsync(created.Id, false);

        Assert.True(paused.Succeeded, paused.Refusal.ToString());
        Assert.False(paused.Schedule!.IsActive);
        Assert.Equal(created.NextRunOn, paused.Schedule.NextRunOn);
    }

    // Switching off and straight back on the same afternoon must not cost the company a
    // run. The date has not gone by, so there is nothing to move.
    [SkippableFact]
    public async Task ResumingBeforeTheDateKeepsTheRun()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        BranchReportScheduleDto created = (await Performance(provider)
            .SaveScheduleAsync(null, WeeklyFor(Outside("regional@franchise.example"))))
            .Schedule!;

        await Performance(provider).SetScheduleActiveAsync(created.Id, false);

        BranchReportResult resumed = await Performance(provider)
            .SetScheduleActiveAsync(created.Id, true);

        Assert.True(resumed.Succeeded, resumed.Refusal.ToString());
        Assert.True(resumed.Schedule!.IsActive);
        Assert.Equal(created.NextRunOn, resumed.Schedule.NextRunOn);
    }

    // The resume defect, and the reason this method exists at all. A report paused in
    // June and switched back on in September is stored as due in June; without this it
    // fires on the next sweep and sends a June period in September.
    [SkippableFact]
    public async Task ResumingAfterTheDateHasGoneByMovesTheNextRunForward()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        BranchReportScheduleDto created = (await Performance(provider)
            .SaveScheduleAsync(null, WeeklyFor(Outside("regional@franchise.example"))))
            .Schedule!;

        await Performance(provider).SetScheduleActiveAsync(created.Id, false);

        // Three months on, well past the stored date.
        _clock.Advance(TimeSpan.FromDays(90));

        BranchReportResult resumed = await Performance(provider)
            .SetScheduleActiveAsync(created.Id, true);

        Assert.True(resumed.Succeeded, resumed.Refusal.ToString());
        Assert.True(resumed.Schedule!.NextRunOn > created.NextRunOn);

        // Ninety days on from the pinned Tuesday is Monday 14 September. A weekly report
        // due on a Monday is next due strictly after today, so the 21st, not the 14th —
        // the same rule that stops a report that has just run from running again.
        Assert.Equal(new DateOnly(2026, 9, 21), resumed.Schedule.NextRunOn);
    }

    [SkippableFact]
    public async Task PausingAScheduleThatDoesNotExistIsRefused()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        BranchReportResult result = await Performance(provider)
            .SetScheduleActiveAsync(Guid.NewGuid(), false);

        Assert.False(result.Succeeded);
        Assert.Equal(BranchReportRefusal.ScheduleNotFound, result.Refusal);
    }

    // ── the log ─────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task DeliveriesComeBackNewestFirstAndFilterBySchedule()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        BranchReportScheduleDto weekly = (await Performance(provider)
            .SaveScheduleAsync(null, WeeklyFor(Outside("regional@franchise.example"))))
            .Schedule!;

        BranchReportScheduleDto monthly = (await Performance(provider).SaveScheduleAsync(
            null,
            WeeklyFor(Outside("regional@franchise.example")) with
            {
                Name = "Monthly Branch Performance Report",
                Frequency = BranchReportFrequency.Monthly,
            })).Schedule!;

        await DeliveryAsync(
            weekly.Id, weekly.Name, _clock.GetUtcNow().AddDays(-7), "1–7 June 2026");

        await DeliveryAsync(
            weekly.Id, weekly.Name, _clock.GetUtcNow().AddDays(-1), "8–14 June 2026");

        await DeliveryAsync(
            monthly.Id, monthly.Name, _clock.GetUtcNow().AddDays(-3), "May 2026");

        IReadOnlyList<BranchReportDeliveryDto> all = await Performance(provider)
            .DeliveriesAsync();

        Assert.Equal(3, all.Count);
        Assert.Equal("8–14 June 2026", all[0].PeriodLabel);
        Assert.Equal("May 2026", all[1].PeriodLabel);
        Assert.Equal("1–7 June 2026", all[2].PeriodLabel);

        IReadOnlyList<BranchReportDeliveryDto> mine = await Performance(provider)
            .DeliveriesAsync(weekly.Id);

        Assert.Equal(2, mine.Count);
        Assert.All(mine, delivery => Assert.Equal(weekly.Id, delivery.ScheduleId));
    }

    // The reason a delivery copies the schedule's name instead of joining to it. Somebody
    // deletes a report in March and February's send still has to read correctly; a row
    // pointing at a schedule that no longer exists would show a blank in the one place
    // that is meant to be a record of what happened.
    [SkippableFact]
    public async Task DeletingAScheduleKeepsWhatItAlreadySent()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        BranchReportScheduleDto created = (await Performance(provider)
            .SaveScheduleAsync(null, WeeklyFor(Outside("regional@franchise.example"))))
            .Schedule!;

        await DeliveryAsync(
            created.Id, created.Name, _clock.GetUtcNow().AddDays(-7), "1–7 June 2026");

        Assert.True(await Performance(provider).DeleteScheduleAsync(created.Id));
        Assert.Null(await Performance(provider).ScheduleAsync(created.Id));
        Assert.Empty(await Performance(provider).SchedulesAsync());

        BranchReportDeliveryDto kept = Assert.Single(
            await Performance(provider).DeliveriesAsync());

        Assert.Equal("Weekly Branch Performance Report", kept.ScheduleName);
        Assert.Equal(created.Id, kept.ScheduleId);
    }

    // Deleting the schedule takes its recipients with it — they are rows about that
    // schedule and nothing else — which is the one thing that does cascade.
    [SkippableFact]
    public async Task DeletingAScheduleTakesItsRecipients()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        BranchReportScheduleDto created = (await Performance(provider).SaveScheduleAsync(
            null,
            WeeklyFor(Outside("first@franchise.example"), Outside("second@franchise.example"))))
            .Schedule!;

        Assert.True(await Performance(provider).DeleteScheduleAsync(created.Id));

        await using MoteeDbContext check = fixture.CreateContext(_tenantId);

        Assert.Equal(0, await check.BranchReportRecipients.CountAsync());
    }

    [SkippableFact]
    public async Task DeletingAScheduleThatDoesNotExistSaysSo()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.False(await Performance(provider).DeleteScheduleAsync(Guid.NewGuid()));
    }

    // ── tenancy ─────────────────────────────────────────────────────────────

    // These four tables are new, and three of them carry no foreign key to anything —
    // which means nothing but the query filter keeps one company's schedules out of
    // another's list. Worth asserting rather than assuming.
    [SkippableFact]
    public async Task AnotherCompanysSchedulesAndTargetsAreNotVisible()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await Performance(provider).SaveScheduleAsync(
            null, WeeklyFor(Outside("regional@franchise.example")));

        await Performance(provider).SaveSettingsAsync(new BranchPerformanceSettingsRequest
        {
            Targets = new Dictionary<BranchKpi, decimal> { [BranchKpi.Attendance] = 99m },
        });

        RegisterTenantResult other = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Other",
            LastName = "Owner",
            Email = "owner@beta.com",
            CompanyName = "Beta Limited",
            Password = "correct-horse",
            CountryCode = "NG",
        });

        Assert.True(other.Succeeded, string.Join("; ", other.Errors));

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = other.TenantId;
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            other.UserId.ToString();

        Assert.Empty(await Performance(provider).SchedulesAsync());
        Assert.Empty(await Performance(provider).DeliveriesAsync());

        BranchPerformanceSettingsDto theirs = await Performance(provider).SettingsAsync();

        Assert.Equal(95m, theirs.Targets[BranchKpi.Attendance]);
        Assert.Null(theirs.UpdatedAt);
    }
}
