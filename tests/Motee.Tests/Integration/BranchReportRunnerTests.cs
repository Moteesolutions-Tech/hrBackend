using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Branches;
using Motee.Application.Employees;
using Motee.Application.Organisation;
using Motee.Domain.Authorization;
using Motee.Domain.Branches;
using Motee.Domain.Employees;
using Motee.Domain.Exports;
using Motee.Domain.Organisation;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Exports;
using Motee.Infrastructure.Identity;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// Scheduled branch reports actually going out.
//
// BranchPerformanceTests pins the schedules as rows a company edits. What is pinned here
// is what happens when one comes due, and the thing worth understanding before reading
// any of it: a report to four people is four exports, not one file with four links.
//
// Two of the four may manage one site each; one file cannot be both of their reports at
// once, and the version that would be produced instead is every branch in the company
// arriving in the inbox of somebody whose own screen shows them one. So each recipient's
// reach is resolved at send time — not at scheduling time, because access changes between
// March and November — and travels with their own export job.
[Collection(PostgresCollection.Name)]
public class BranchReportRunnerTests(PostgresFixture fixture)
{
    // A Monday, so a weekly report set for Monday is due today rather than next week.
    private static readonly DateOnly Pinned = new(2026, 6, 15);

    private readonly MovableClock _clock = new(
        new DateTimeOffset(Pinned.ToDateTime(new TimeOnly(8, 0)), TimeSpan.Zero));

    private Guid _tenantId;
    private Guid _ownerUserId;
    private Guid _departmentId;
    private Guid _lagosId;
    private Guid _abujaId;

    [SkippableFact]
    public async Task ADueScheduleQueuesOneExportPerRecipientAndLogsTheSend()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid ada = await HireAsync(provider, "Ada");
        Guid bisi = await HireAsync(provider, "Bisi");

        await AccountAsync(ada, "ada");
        await AccountAsync(bisi, "bisi");

        Guid scheduleId = await ScheduleAsync(provider, For(ada), For(bisi));

        BranchReportRunResult run = await Runner(provider).SendDueAsync(Pinned);

        Assert.Equal(1, run.Sent);
        Assert.Equal(2, run.Queued);
        Assert.Equal(0, run.Skipped);

        List<ExportJob> jobs = await JobsAsync();

        Assert.Equal(2, jobs.Count);
        Assert.All(jobs, job => Assert.Equal(ExportService.BranchReportKind, job.Kind));

        // Each under their own account, which is what makes the download theirs alone.
        Assert.Equal(
            ["ada@acme.com", "bisi@acme.com"],
            jobs.Select(job => job.RequestedByEmail).Order());

        Assert.All(jobs, job => Assert.NotNull(job.RequestedByUserId));
        Assert.All(jobs, job => Assert.Equal(scheduleId, job.ReportDeliveryId));

        BranchReportDelivery logged = await DeliveryAsync();

        Assert.Equal(scheduleId, logged.ScheduleId);
        Assert.Equal(BranchReportTrigger.Scheduled, logged.Trigger);
        Assert.Equal(2, logged.Recipients.Count);
        Assert.Contains("Ada Adeyemi", logged.Recipients);
    }

    // Moved on from today, not from the date it was due: a company whose instance was
    // down for a fortnight gets one report when it comes back rather than two.
    [SkippableFact]
    public async Task TheScheduleMovesOnAndIsNotDueAgainTheSameDay()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid ada = await HireAsync(provider, "Ada");
        await AccountAsync(ada, "ada");

        await ScheduleAsync(provider, For(ada));

        Assert.Equal(1, (await Runner(provider).SendDueAsync(Pinned)).Queued);

        // The following Monday, and not before.
        BranchReportSchedule after = await ScheduleRowAsync();

        Assert.Equal(Pinned.AddDays(7), after.NextRunOn);
        Assert.NotNull(after.LastSentAt);

        Assert.Equal(0, (await Runner(provider).SendDueAsync(Pinned)).Queued);
        Assert.Single(await JobsAsync());
    }

    // A schedule whose whole list has left must not stay due for ever, re-reading the
    // same nothing every hour — but it has not run, so LastSentAt does not move.
    [SkippableFact]
    public async Task AScheduleNobodyCanReceiveStillMovesOnButIsNotMarkedSent()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid ada = await HireAsync(provider, "Ada");
        await AccountAsync(ada, "ada");
        await StatusAsync(ada, EmployeeStatus.Inactive);

        await ScheduleAsync(provider, For(ada));

        BranchReportRunResult run = await Runner(provider).SendDueAsync(Pinned);

        Assert.Equal(0, run.Sent);
        Assert.Equal(0, run.Queued);
        Assert.Equal(1, run.Skipped);

        BranchReportSchedule after = await ScheduleRowAsync();

        Assert.Equal(Pinned.AddDays(7), after.NextRunOn);
        Assert.Null(after.LastSentAt);

        // Nothing went, so there is nothing in the log. A delivery row claiming a send
        // that did not happen is the first thing somebody reads when asking why no report
        // arrived.
        Assert.Empty(await DeliveriesAsync());
    }

    // A leaver stays on the list until somebody tidies it, and the report should stop
    // reaching them the day they go rather than the day the list is tidied. In post, not
    // Active exactly: probation, sick leave and notice are all still employment.
    [SkippableTheory]
    [InlineData(EmployeeStatus.Probation, true)]
    [InlineData(EmployeeStatus.OnLeave, true)]
    [InlineData(EmployeeStatus.Offboarding, true)]
    [InlineData(EmployeeStatus.Inactive, false)]
    [InlineData(EmployeeStatus.Deleted, false)]
    public async Task WhoIsStillInPostDecidesWhoReceivesIt(EmployeeStatus status, bool receives)
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid ada = await HireAsync(provider, "Ada");
        await AccountAsync(ada, "ada");
        await StatusAsync(ada, status);

        await ScheduleAsync(provider, For(ada));

        Assert.Equal(receives ? 1 : 0, (await Runner(provider).SendDueAsync(Pinned)).Queued);
    }

    // No account means no sign-in, and an employee's copy is a link that needs one — so
    // there is nothing to send rather than something to send badly.
    [SkippableFact]
    public async Task AnEmployeeWithNoAccountIsPassedOver()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid ada = await HireAsync(provider, "Ada");

        await ScheduleAsync(provider, For(ada));

        Assert.Equal(1, (await Runner(provider).SendDueAsync(Pinned)).Skipped);
        Assert.Empty(await JobsAsync());
    }

    // The exception C8 refuses: an address with nobody behind it. Their job carries no
    // delivery id and no user, which is what makes the finished-export mail send a signed
    // storage link rather than a link into an app they cannot sign in to.
    [SkippableFact]
    public async Task AnOutsideAddressIsSentAsAnUnownedExport()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await ScheduleAsync(provider, Outside("regional@franchise.example"));

        Assert.Equal(1, (await Runner(provider).SendDueAsync(Pinned)).Queued);

        ExportJob job = Assert.Single(await AllJobsAsync());

        Assert.Equal("regional@franchise.example", job.RequestedByEmail);
        Assert.Null(job.RequestedByUserId);
        Assert.Null(job.ReportDeliveryId);
        Assert.Equal(ExportService.BranchReportKind, job.Kind);
    }

    // "Every branch the recipient may see" has no answer for somebody with no account, so
    // it is refused rather than answered with the whole company.
    [SkippableFact]
    public async Task AnOutsideAddressOnASchedulseNamingNoBranchesIsRefused()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await ScheduleAsync(provider, [], Outside("regional@franchise.example"));

        BranchReportRunResult run = await Runner(provider).SendDueAsync(Pinned);

        Assert.Equal(0, run.Queued);
        Assert.Equal(1, run.Skipped);
    }

    // Send now: out of turn, and the next run stays where it was. The first of the month
    // is still the first of the month.
    [SkippableFact]
    public async Task SendNowDeliversWithoutMovingTheNextRun()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid ada = await HireAsync(provider, "Ada");
        await AccountAsync(ada, "ada");

        Guid scheduleId = await ScheduleAsync(provider, For(ada));

        DateOnly wasDueOn = (await ScheduleRowAsync()).NextRunOn;

        BranchReportRunResult run = await Runner(provider).SendNowAsync(scheduleId);

        Assert.Equal(1, run.Sent);
        Assert.Equal(1, run.Queued);
        Assert.False(run.NotFound);

        BranchReportSchedule after = await ScheduleRowAsync();

        Assert.Equal(wasDueOn, after.NextRunOn);
        Assert.NotNull(after.LastSentAt);

        // Logged as a hand send, so "it went out on the 15th" and "somebody sent it by
        // hand because the 15th did not go out" stay different stories.
        Assert.Equal(BranchReportTrigger.Manual, (await DeliveryAsync()).Trigger);
    }

    // Pausing stops it going out by itself. Being asked for it by name is not it going
    // out by itself, and refusing would leave somebody resuming a report — which moves
    // its next run — just to send one copy.
    [SkippableFact]
    public async Task SendNowWorksOnAPausedSchedule()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid ada = await HireAsync(provider, "Ada");
        await AccountAsync(ada, "ada");

        Guid scheduleId = await ScheduleAsync(provider, For(ada));

        Assert.True(
            (await Performance(provider).SetScheduleActiveAsync(scheduleId, false)).Succeeded);

        // Nothing goes out by itself.
        Assert.Equal(0, (await Runner(provider).SendDueAsync(Pinned)).Queued);

        // And it still sends when asked.
        Assert.Equal(1, (await Runner(provider).SendNowAsync(scheduleId)).Queued);
    }

    // Not merely narrowed — excluded. Somebody who may no longer read the branch module
    // at all gets nothing, not a file of every branch and not an empty one.
    [SkippableFact]
    public async Task ARecipientWhoCannotReadBranchesAtAllGetsNothing()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid ada = await HireAsync(provider, "Ada");
        await AccountAsync(ada, "ada", branchModule: false);

        await ScheduleAsync(provider, For(ada));

        Assert.Equal(1, (await Runner(provider).SendDueAsync(Pinned)).Skipped);
        Assert.Empty(await JobsAsync());
    }

    // Their own reach, resolved at send time, travels with their own export job. This is
    // the whole reason a report to four people is four files.
    [SkippableFact]
    public async Task EachRecipientsOwnReachTravelsWithTheirCopy()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid ada = await HireAsync(provider, "Ada");
        Guid bisi = await HireAsync(provider, "Bisi");

        await AccountAsync(ada, "ada", DataScope.Branches(_lagosId));
        await AccountAsync(bisi, "bisi");

        await ScheduleAsync(provider, For(ada), For(bisi));

        Assert.Equal(2, (await Runner(provider).SendDueAsync(Pinned)).Queued);

        List<ExportJob> jobs = await JobsAsync();

        // Ada manages Lagos, so the schedule's two branches are narrowed to her one. The
        // alternative is the whole region in the inbox of somebody whose own screen shows
        // them a single site.
        ExportJob hers = jobs.Single(job => job.RequestedByEmail == "ada@acme.com");

        Assert.Contains(_lagosId.ToString(), hers.Filters, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(
            _abujaId.ToString(), hers.Filters, StringComparison.OrdinalIgnoreCase);

        // Bisi reaches everybody, so hers carries both.
        ExportJob theirs = jobs.Single(job => job.RequestedByEmail == "bisi@acme.com");

        Assert.Contains(_lagosId.ToString(), theirs.Filters, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(_abujaId.ToString(), theirs.Filters, StringComparison.OrdinalIgnoreCase);
    }

    // Named branches, none of them theirs. Nothing to send rather than a file of whatever
    // they happen to reach, which is not the report that was scheduled.
    [SkippableFact]
    public async Task ARecipientWhoReachesNoneOfTheNamedBranchesGetsNothing()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid ada = await HireAsync(provider, "Ada");
        await AccountAsync(ada, "ada", DataScope.Branches(_abujaId));

        await ScheduleAsync(provider, [_lagosId], For(ada));

        Assert.Equal(1, (await Runner(provider).SendDueAsync(Pinned)).Skipped);
        Assert.Empty(await JobsAsync());
    }

    [SkippableFact]
    public async Task SendNowOnAScheduleThatDoesNotExistIsNotFound()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        BranchReportRunResult run = await Runner(provider).SendNowAsync(Guid.NewGuid());

        Assert.True(run.NotFound);
        Assert.Equal(0, run.Queued);
    }

    // A report not due today is not sent today. The whole point of NextRunOn.
    [SkippableFact]
    public async Task AScheduleThatIsNotDueIsLeftAlone()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid ada = await HireAsync(provider, "Ada");
        await AccountAsync(ada, "ada");

        await ScheduleAsync(provider, For(ada));

        // The day before it is due.
        Assert.Equal(0, (await Runner(provider).SendDueAsync(Pinned.AddDays(-1))).Queued);
        Assert.Empty(await JobsAsync());
    }

    // ── seeding ──────────────────────────────────────────────────────────────

    private async Task<ServiceProvider> ArrangeAsync()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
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

    private static IBranchReportRunner Runner(ServiceProvider provider) =>
        Resolve<IBranchReportRunner>(provider);

    private static BranchReportRecipientRequest For(Guid employeeId) =>
        new() { EmployeeId = employeeId };

    private static BranchReportRecipientRequest Outside(string email) =>
        new() { Name = "Regional Owner", Email = email };

    private Task<Guid> ScheduleAsync(
        ServiceProvider provider,
        params BranchReportRecipientRequest[] recipients) =>
        ScheduleAsync(provider, [_lagosId, _abujaId], recipients);

    private async Task<Guid> ScheduleAsync(
        ServiceProvider provider,
        IReadOnlyList<Guid> branchIds,
        params BranchReportRecipientRequest[] recipients)
    {
        BranchReportResult result = await Performance(provider).SaveScheduleAsync(
            null,
            new BranchReportScheduleRequest
            {
                Name = "Weekly Branch Performance Report",
                Frequency = BranchReportFrequency.Weekly,
                Weekday = BranchReportWeekday.Monday,
                SendAt = new TimeOnly(8, 0),
                BranchIds = branchIds,
                Kpis = [BranchKpi.TaskCompletion, BranchKpi.Compliance],
                Format = BranchReportFormat.Csv,
                Recipients = recipients,
            });

        Assert.True(result.Succeeded, result.Refusal.ToString());

        // Saved as due today. SaveScheduleAsync sets the next run to the Monday after the
        // save, which from a Monday is a week away — and a report that cannot be made due
        // cannot be tested for being sent.
        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            BranchReportSchedule row = await seed.BranchReportSchedules
                .FirstAsync(schedule => schedule.Id == result.Schedule!.Id);

            row.NextRunOn = Pinned;

            await seed.SaveChangesAsync();
        }

        return result.Schedule!.Id;
    }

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
            BranchId = _lagosId,
            EmploymentType = EmploymentType.FullTime,
            Status = EmployeeStatus.Active,
            StartDate = new DateOnly(2021, 1, 10),
        })).Employee!.Id;

    // Straight onto the row. EmployeeLifecycle.CanMove refuses most of these as a
    // transition, and what is under test is who may receive a report at a given status,
    // not how they arrived at it.
    private async Task StatusAsync(Guid employeeId, EmployeeStatus status)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        Employee row = await seed.Employees.FirstAsync(employee => employee.Id == employeeId);

        row.Status = status;

        await seed.SaveChangesAsync();
    }

    // An account for an employee, which is the second half of "can this person receive a
    // report": in post, able to sign in to open it, and holding enough of the branch
    // module to be sent anything at all.
    //
    // The level reaches every branch by default. How much of the company lands in the
    // file is BranchFiguresServiceTests' business; what is pinned here is who is sent one.
    //
    // Not an owner membership: the database refuses one that names an employee, and an
    // owner is an account on the company rather than somebody on the payroll.
    private async Task AccountAsync(
        Guid employeeId,
        string handle,
        DataScope? scope = null,
        bool branchModule = true)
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

        Guid levelId = Guid.NewGuid();

        seed.AccessLevels.Add(new AccessLevel
        {
            Id = levelId,
            TenantId = _tenantId,
            Name = $"{handle} level",
            Kind = AccessLevelKind.Custom,
            Status = AccessLevelStatus.Active,
            Scope = scope ?? DataScope.Everything,
            Permissions =
            [
                new ModulePermission
                {
                    // Switchable, so a recipient who may not read branches at all can be
                    // tested: they get nothing rather than an empty file.
                    Module = branchModule ? "organization.branches" : "talent.training",
                    Access = true,
                    Actions = [PermissionAction.View],
                },
            ],
            CreatedAt = _clock.GetUtcNow(),
            UpdatedAt = _clock.GetUtcNow(),
        });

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

    private async Task<BranchReportSchedule> ScheduleRowAsync()
    {
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        return await read.BranchReportSchedules.AsNoTracking().FirstAsync();
    }

    private async Task<BranchReportDelivery> DeliveryAsync()
    {
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        return await read.BranchReportDeliveries.AsNoTracking().FirstAsync();
    }

    private async Task<List<BranchReportDelivery>> DeliveriesAsync()
    {
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        return await read.BranchReportDeliveries.AsNoTracking().ToListAsync();
    }

    // The jobs that belong to a schedule. An outside address's job has no delivery id, so
    // AllJobsAsync is what reads those.
    private async Task<List<ExportJob>> JobsAsync()
    {
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        return await read.ExportJobs
            .AsNoTracking()
            .Where(job => job.ReportDeliveryId != null)
            .OrderBy(job => job.CreatedAt)
            .ToListAsync();
    }

    private async Task<List<ExportJob>> AllJobsAsync()
    {
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        return await read.ExportJobs
            .AsNoTracking()
            .OrderBy(job => job.CreatedAt)
            .ToListAsync();
    }
}
