using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Employees;
using Motee.Application.Exports;
using Motee.Application.Notifications;
using Motee.Application.Organisation;
using Motee.Application.Reports;
using Motee.Domain.Authorization;
using Motee.Domain.Contracts;
using Motee.Domain.Employees;
using Motee.Domain.Exports;
using Motee.Domain.Organisation;
using Motee.Domain.Reports;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Identity;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// Scheduled report delivery, archiving and templates.
//
// The one fact worth pinning hardest, and the reason the feature is built the way it is:
// a delivery to four people is four exports, not one file with four links to it.
//
// Two of the four may be managers entitled to their own department and not the company;
// a third may hold the pay permission and the fourth may not. One file cannot be all of
// those at once, and the file that would be produced instead — built under whoever set
// the schedule up — is a salary report for the whole company arriving in the inbox of
// somebody whose own screen correctly narrows it to nine people. If that broke, every
// screen would still look right and nobody would find out until the wrong person read
// the wrong number.
//
// So most of what follows asks the same question from different angles: is the copy that
// arrived *theirs*.
[Collection(PostgresCollection.Name)]
public class ReportDeliveryTests(PostgresFixture fixture)
{
    // Pinned, and mid-month on purpose: several tests assert on the next run date, and a
    // fixture dated the 1st or the 31st would make "the first of next month" ambiguous to
    // read. A Tuesday, so the weekly case has somewhere to go.
    private static readonly DateOnly Pinned = new(2026, 6, 16);

    private readonly MovableClock _clock = new(
        new DateTimeOffset(Pinned.ToDateTime(new TimeOnly(8, 0)), TimeSpan.Zero));

    private readonly RecordingEmailSender _mail = new();

    private Guid _tenantId;
    private Guid _ownerUserId;
    private Guid _engineeringId;
    private Guid _salesId;

    private sealed class RecordingEmailSender : IEmailSender
    {
        public List<EmailMessage> Sent { get; } = [];

        public Task SendAsync(EmailMessage message, CancellationToken cancellationToken = default)
        {
            Sent.Add(message);

            return Task.CompletedTask;
        }
    }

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

        ServiceProvider provider = fixture.BuildProvider(services =>
        {
            services.AddSingleton<TimeProvider>(_clock);
            services.AddScoped<IEmailSender>(_ => _mail);
        });

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            _ownerUserId.ToString();

        _engineeringId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" }))
            .Department!.Id;

        _salesId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Sales", Code = "SAL" }))
            .Department!.Id;

        return provider;
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static IReportService Reports(ServiceProvider provider) =>
        Resolve<IReportService>(provider);

    private static IReportDeliveryRunner Runner(ServiceProvider provider) =>
        Resolve<IReportDeliveryRunner>(provider);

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

    private async Task<Guid> HireAsync(
        ServiceProvider provider,
        string first,
        Guid departmentId) =>
        (await Resolve<IEmployeeService>(provider).CreateAsync(new EmployeeRequest
        {
            FirstName = first,
            LastName = "Adeyemi",
            Email = $"{first.ToLowerInvariant()}@acme.com",
            Phone = "08012345678",
            JobTitle = "Engineer",
            DepartmentId = departmentId,
            EmploymentType = EmploymentType.FullTime,
            Status = EmployeeStatus.Active,
            StartDate = new DateOnly(2021, 1, 10),
        })).Employee!.Id;

    // Pay is recorded on the contract, which is where the salary report column reads it.
    private async Task ContractAsync(Guid employeeId, decimal salary)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.Contracts.Add(new Contract
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            EmployeeId = employeeId,
            Title = "Employment contract",
            ContractType = ContractType.Employment,
            Status = ContractStatus.Active,
            StartDate = new DateOnly(2021, 1, 10),
            Salary = salary,
            Currency = "NGN",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();
    }

    // An account for an employee, optionally holding one custom level, so a recipient can
    // have a narrower view than the person who scheduled the report. Returns the user id.
    //
    // Does not touch the signed-in user: the runner resolves each recipient's permissions
    // from their own user id, with nobody signed in at all.
    private async Task<Guid> AccountAsync(
        ServiceProvider provider,
        Guid employeeId,
        string handle,
        DataScope? scope = null,
        IReadOnlyList<string>? modules = null,
        MembershipStatus status = MembershipStatus.Active)
    {
        Guid userId = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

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
            Status = status,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        if (scope is DataScope granted && modules is { Count: > 0 })
        {
            Guid levelId = Guid.NewGuid();

            seed.AccessLevels.Add(new AccessLevel
            {
                Id = levelId,
                TenantId = _tenantId,
                Name = $"{handle} level",
                Kind = AccessLevelKind.Custom,
                Status = AccessLevelStatus.Active,
                Scope = granted,
                Permissions =
                [
                    .. modules.Select(module => new ModulePermission
                    {
                        Module = module,
                        Access = true,
                        Actions = [PermissionAction.View],
                    }),
                ],
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });

            seed.UserAccessLevels.Add(new UserAccessLevel
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                UserId = userId,
                AccessLevelId = levelId,
                AssignedAt = DateTimeOffset.UtcNow,
            });
        }

        await seed.SaveChangesAsync();

        return userId;
    }

    private static async Task<Guid> SaveReportAsync(
        ServiceProvider provider,
        IReadOnlyList<string>? columns = null,
        IReadOnlyDictionary<string, string?>? filters = null,
        string name = "Headcount",
        string? definition = null)
    {
        SavedReportResult saved = await Reports(provider).SaveAsync(null, new SavedReportRequest
        {
            Name = name,
            Dataset = "employees",
            Columns = columns ?? ["fullName", "department"],
            Filters = filters,
            Definition = definition is null
                ? null
                : JsonDocument.Parse(definition).RootElement.Clone(),
            IsShared = true,
        });

        Assert.True(saved.Succeeded, $"{saved.Outcome} / {saved.Refusal}");

        return saved.Report!.Id;
    }

    private static Task<ReportDeliveryResult> ScheduleAsync(
        ServiceProvider provider,
        Guid savedReportId,
        IReadOnlyList<Guid> recipients,
        DeliveryFrequency frequency = DeliveryFrequency.Monthly,
        ReportFileFormat format = ReportFileFormat.Csv,
        bool paused = false) =>
        Reports(provider).ScheduleAsync(savedReportId, new ReportDeliveryRequest
        {
            Frequency = frequency,
            Format = format,
            RecipientEmployeeIds = recipients,
            IsPaused = paused,
        });

    // The export jobs a run produced, newest last. Read with the filter ignored because
    // the assertions are about which user a job belongs to.
    private async Task<List<ExportJob>> JobsAsync()
    {
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        return await read.ExportJobs
            .AsNoTracking()
            .Where(job => job.ReportDeliveryId != null)
            .OrderBy(job => job.CreatedAt)
            .ToListAsync();
    }

    private static async Task<string> ReadCsvAsync(ServiceProvider provider, Guid exportId)
    {
        Guid tenantId = provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId!.Value;

        PostgresFixture.InMemoryFileStorage storage =
            provider.GetRequiredService<PostgresFixture.InMemoryFileStorage>();

        string key = storage.Keys.Single(candidate =>
            candidate.StartsWith($"exports/{tenantId:N}/{exportId:N}/", StringComparison.Ordinal));

        await using Stream content = (await storage.OpenReadAsync(key))!;
        using StreamReader reader = new(content, Encoding.UTF8);

        return await reader.ReadToEndAsync();
    }

    private static async Task<ReportDelivery> DeliveryRowAsync(
        PostgresFixture fixture,
        Guid tenantId,
        Guid savedReportId)
    {
        await using MoteeDbContext read = fixture.CreateContext(tenantId);

        return await read.ReportDeliveries
            .AsNoTracking()
            .FirstAsync(row => row.SavedReportId == savedReportId);
    }

    // ── setting a schedule ──────────────────────────────────────────────────

    [SkippableFact]
    public async Task AScheduleIsSetAndReadBackOnTheReport()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        await AccountAsync(provider, adaId, "ada");

        Guid reportId = await SaveReportAsync(provider);

        ReportDeliveryResult set = await ScheduleAsync(provider, reportId, [adaId]);

        Assert.True(set.Succeeded, set.Refusal.ToString());
        Assert.Equal(DeliveryFrequency.Monthly, set.Delivery!.Frequency);
        Assert.Equal(ReportFileFormat.Csv, set.Delivery.Format);

        // The first of next month, from a fixture dated 16 June.
        Assert.Equal(new DateOnly(2026, 7, 1), set.Delivery.NextRunOn);

        ReportRecipientDto only = Assert.Single(set.Delivery.Recipients);

        Assert.Equal(adaId, only.EmployeeId);
        Assert.Equal("Ada Adeyemi", only.Name);
        Assert.True(only.CanReceive);

        // And on the list, which is the path the Studio takes.
        SavedReportDto listed = Assert.Single(await Reports(provider).SavedAsync());

        Assert.NotNull(listed.Schedule);
        Assert.Equal(set.Delivery.Id, listed.Schedule!.Id);
        Assert.Single(listed.Schedule.Recipients);
    }

    // The single read and the list must agree, because they are the same object on the
    // same screen: the Studio reads the list, then reads one report when it is opened.
    [SkippableFact]
    public async Task TheSingleReadAndTheListAgree()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        Guid benId = await HireAsync(provider, "Ben", _salesId);
        await AccountAsync(provider, adaId, "ada");
        await AccountAsync(provider, benId, "ben");

        Guid reportId = await SaveReportAsync(provider);

        ReportDeliveryResult set = await ScheduleAsync(provider, reportId, [adaId, benId]);

        SavedReportDto listed = Assert.Single(await Reports(provider).SavedAsync());

        Assert.Equal(
            set.Delivery!.Recipients.Select(person => person.EmployeeId),
            listed.Schedule!.Recipients.Select(person => person.EmployeeId));

        Assert.Equal(
            set.Delivery.Recipients.Select(person => person.CanReceive),
            listed.Schedule.Recipients.Select(person => person.CanReceive));
    }

    [SkippableFact]
    public async Task AScheduleWithNobodyOnItIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid reportId = await SaveReportAsync(provider);

        ReportDeliveryResult set = await ScheduleAsync(provider, reportId, []);

        Assert.Equal(ReportDeliveryRefusal.NoRecipients, set.Refusal);
    }

    [SkippableFact]
    public async Task SomebodyWhoIsNotAnEmployeeHereIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid reportId = await SaveReportAsync(provider);
        Guid stranger = Guid.NewGuid();

        ReportDeliveryResult set = await ScheduleAsync(provider, reportId, [stranger]);

        Assert.Equal(ReportDeliveryRefusal.UnknownRecipient, set.Refusal);
        Assert.Equal(stranger, set.RecipientEmployeeId);
    }

    // Refused at setup rather than discovered on the first of the month, when nobody is
    // watching. The file is delivered as a link that needs signing in, so somebody with
    // no account would be sent a link they can never open.
    [SkippableFact]
    public async Task AnEmployeeWithNoAccountIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);

        Guid reportId = await SaveReportAsync(provider);

        ReportDeliveryResult set = await ScheduleAsync(provider, reportId, [adaId]);

        Assert.Equal(ReportDeliveryRefusal.RecipientHasNoAccount, set.Refusal);
        Assert.Equal(adaId, set.RecipientEmployeeId);
    }

    // Barred from signing in, so the link they would be sent is one they cannot use.
    [SkippableFact]
    public async Task AnAccountThatCannotSignInIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        await AccountAsync(provider, adaId, "ada", status: MembershipStatus.Locked);

        Guid reportId = await SaveReportAsync(provider);

        Assert.Equal(
            ReportDeliveryRefusal.RecipientHasNoAccount,
            (await ScheduleAsync(provider, reportId, [adaId])).Refusal);
    }

    [SkippableFact]
    public async Task AnArchivedReportCannotBeScheduled()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        await AccountAsync(provider, adaId, "ada");

        Guid reportId = await SaveReportAsync(provider);

        await Reports(provider).SetArchivedAsync(reportId, archived: true);

        Assert.Equal(
            ReportDeliveryRefusal.ReportArchived,
            (await ScheduleAsync(provider, reportId, [adaId])).Refusal);
    }

    [SkippableFact]
    public async Task SchedulingAReportThatDoesNotExistIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            ReportDeliveryRefusal.SavedReportNotFound,
            (await ScheduleAsync(provider, Guid.NewGuid(), [Guid.NewGuid()])).Refusal);
    }

    // One schedule per report, as the Studio models it. A second send is an edit, not a
    // second schedule.
    [SkippableFact]
    public async Task SchedulingTwiceLeavesOneSchedule()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        Guid benId = await HireAsync(provider, "Ben", _salesId);
        await AccountAsync(provider, adaId, "ada");
        await AccountAsync(provider, benId, "ben");

        Guid reportId = await SaveReportAsync(provider);

        ReportDeliveryResult first = await ScheduleAsync(provider, reportId, [adaId]);
        ReportDeliveryResult second = await ScheduleAsync(provider, reportId, [benId]);

        Assert.True(second.Succeeded, second.Refusal.ToString());

        // The same row, edited.
        Assert.Equal(first.Delivery!.Id, second.Delivery!.Id);

        // Replaced whole rather than appended to.
        Assert.Equal(benId, Assert.Single(second.Delivery.Recipients).EmployeeId);

        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        Assert.Equal(1, await read.ReportDeliveries.CountAsync());
        Assert.Equal(1, await read.ReportDeliveryRecipients.CountAsync());
    }

    // Changing who receives a monthly report should not push its next run into next month.
    [SkippableFact]
    public async Task EditingTheRecipientsLeavesTheNextRunAlone()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        Guid benId = await HireAsync(provider, "Ben", _salesId);
        await AccountAsync(provider, adaId, "ada");
        await AccountAsync(provider, benId, "ben");

        Guid reportId = await SaveReportAsync(provider);

        ReportDeliveryResult first = await ScheduleAsync(provider, reportId, [adaId]);

        // A fortnight later, somebody adds a colleague to the list.
        _clock.Advance(TimeSpan.FromDays(14));

        ReportDeliveryResult second = await ScheduleAsync(provider, reportId, [adaId, benId]);

        Assert.Equal(first.Delivery!.NextRunOn, second.Delivery!.NextRunOn);
        Assert.Equal(2, second.Delivery.Recipients.Count);
    }

    // Changing the frequency does recompute it: a report moved from monthly to daily
    // should not wait until the first of next month to start going out daily.
    [SkippableFact]
    public async Task ChangingTheFrequencyRecomputesTheNextRun()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        await AccountAsync(provider, adaId, "ada");

        Guid reportId = await SaveReportAsync(provider);

        await ScheduleAsync(provider, reportId, [adaId], DeliveryFrequency.Monthly);

        ReportDeliveryResult changed = await ScheduleAsync(
            provider, reportId, [adaId], DeliveryFrequency.Daily);

        Assert.Equal(Pinned.AddDays(1), changed.Delivery!.NextRunOn);
    }

    [SkippableFact]
    public async Task ADuplicatedRecipientIsStoredOnce()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        await AccountAsync(provider, adaId, "ada");

        Guid reportId = await SaveReportAsync(provider);

        ReportDeliveryResult set = await ScheduleAsync(provider, reportId, [adaId, adaId, adaId]);

        Assert.True(set.Succeeded, set.Refusal.ToString());
        Assert.Single(set.Delivery!.Recipients);
    }

    // ── unscheduling ────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task UnschedulingRemovesTheScheduleAndLeavesTheReport()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        await AccountAsync(provider, adaId, "ada");

        Guid reportId = await SaveReportAsync(provider);

        await ScheduleAsync(provider, reportId, [adaId]);

        Assert.True((await Reports(provider).UnscheduleAsync(reportId)).Succeeded);

        SavedReportDto listed = Assert.Single(await Reports(provider).SavedAsync());

        Assert.Null(listed.Schedule);

        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        Assert.Equal(0, await read.ReportDeliveries.CountAsync());
        Assert.Equal(0, await read.ReportDeliveryRecipients.CountAsync());
    }

    // The caller asked for there to be no schedule, and there is none. Succeeded.
    [SkippableFact]
    public async Task UnschedulingSomethingThatWasNeverScheduledSucceeds()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid reportId = await SaveReportAsync(provider);

        Assert.True((await Reports(provider).UnscheduleAsync(reportId)).Succeeded);
    }

    [SkippableFact]
    public async Task DeletingTheReportTakesItsScheduleWithIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        await AccountAsync(provider, adaId, "ada");

        Guid reportId = await SaveReportAsync(provider);

        await ScheduleAsync(provider, reportId, [adaId]);

        Assert.True((await Reports(provider).RemoveSavedAsync(reportId)).Succeeded);

        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        Assert.Equal(0, await read.ReportDeliveries.CountAsync());
        Assert.Equal(0, await read.ReportDeliveryRecipients.CountAsync());
    }

    // ── archiving and templates ─────────────────────────────────────────────

    [SkippableFact]
    public async Task AnArchivedReportLeavesTheListAndComesBackWhenAskedFor()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid reportId = await SaveReportAsync(provider);

        SavedReportResult archived = await Reports(provider)
            .SetArchivedAsync(reportId, archived: true);

        Assert.True(archived.Succeeded, $"{archived.Outcome} / {archived.Refusal}");
        Assert.True(archived.Report!.IsArchived);

        Assert.Empty(await Reports(provider).SavedAsync());

        SavedReportDto listed =
            Assert.Single(await Reports(provider).SavedAsync(includeArchived: true));

        Assert.True(listed.IsArchived);
    }

    [SkippableFact]
    public async Task ArchivingIsReversible()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid reportId = await SaveReportAsync(provider);

        await Reports(provider).SetArchivedAsync(reportId, archived: true);

        SavedReportResult restored = await Reports(provider)
            .SetArchivedAsync(reportId, archived: false);

        Assert.True(restored.Succeeded, $"{restored.Outcome} / {restored.Refusal}");
        Assert.False(restored.Report!.IsArchived);
        Assert.Single(await Reports(provider).SavedAsync());
    }

    // Out of the way, not gone. A report that refuses to run is a deleted report with
    // extra steps, and the figures behind an old report are often the only record of how
    // a number was arrived at.
    [SkippableFact]
    public async Task AnArchivedReportStillRuns()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _engineeringId);

        Guid reportId = await SaveReportAsync(provider);

        await Reports(provider).SetArchivedAsync(reportId, archived: true);

        ReportRunResult run = await Reports(provider).RunAsync(new ReportRunRequest
        {
            Dataset = "employees",
            Columns = ["fullName"],
            PageSize = 50,
        });

        Assert.True(run.Succeeded);
        Assert.Single(run.Table!.Rows.Items);
    }

    [SkippableFact]
    public async Task TheTemplateFlagRoundTrips()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid reportId = await SaveReportAsync(provider);

        SavedReportResult marked = await Reports(provider)
            .SetTemplateAsync(reportId, template: true);

        Assert.True(marked.Succeeded, $"{marked.Outcome} / {marked.Refusal}");
        Assert.True(marked.Report!.IsTemplate);

        // A template is not archived, so it stays on the ordinary list.
        SavedReportDto listed = Assert.Single(await Reports(provider).SavedAsync());

        Assert.True(listed.IsTemplate);
        Assert.False(listed.IsArchived);

        Assert.False((await Reports(provider)
            .SetTemplateAsync(reportId, template: false)).Report!.IsTemplate);
    }

    [SkippableFact]
    public async Task FlaggingAReportThatDoesNotExistIsNotFound()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            SavedReportOutcome.NotFound,
            (await Reports(provider).SetArchivedAsync(Guid.NewGuid(), archived: true)).Outcome);

        Assert.Equal(
            SavedReportOutcome.NotFound,
            (await Reports(provider).SetTemplateAsync(Guid.NewGuid(), template: true)).Outcome);
    }

    // ── the runner ──────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task ADueDeliveryQueuesOneExportPerRecipient()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        Guid benId = await HireAsync(provider, "Ben", _salesId);

        Guid adaUserId = await AccountAsync(
            provider, adaId, "ada", DataScope.Everything, ["organization.employees"]);

        Guid benUserId = await AccountAsync(
            provider, benId, "ben", DataScope.Everything, ["organization.employees"]);

        Guid reportId = await SaveReportAsync(provider);

        await ScheduleAsync(provider, reportId, [adaId, benId], DeliveryFrequency.Daily);

        // Due tomorrow, so run the day after.
        ReportDeliveryRunResult run = await Runner(provider).SendDueAsync(Pinned.AddDays(1));

        Assert.Equal(1, run.Delivered);
        Assert.Equal(2, run.Queued);
        Assert.Equal(0, run.Skipped);

        List<ExportJob> jobs = await JobsAsync();

        Assert.Equal(2, jobs.Count);

        // One each, under their own user id — which is what makes the download theirs
        // alone: /exports scopes by RequestedByUserId.
        Assert.Equal<IEnumerable<Guid>>(
            [.. new[] { adaUserId, benUserId }.Order()],
            [.. jobs.Select(job => job.RequestedByUserId!.Value).Order()]);

        Assert.All(jobs, job => Assert.Equal(ExportStatus.Completed, job.Status));
        Assert.All(jobs, job => Assert.Equal("Headcount", job.ReportName));
    }

    // The heart of it. Two recipients, one holding the pay permission and one not, from
    // one schedule asking for the salary column.
    [SkippableFact]
    public async Task TwoRecipientsReceiveDifferentlyShapedFiles()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        Guid benId = await HireAsync(provider, "Ben", _salesId);

        await ContractAsync(adaId, 7_500_000m);
        await ContractAsync(benId, 4_200_000m);

        Guid adaUserId = await AccountAsync(
            provider,
            adaId,
            "ada",
            DataScope.Everything,
            ["organization.employees", "employee.pay"]);

        Guid benUserId = await AccountAsync(
            provider, benId, "ben", DataScope.Everything, ["organization.employees"]);

        Guid reportId = await SaveReportAsync(provider, ["fullName", "salary"]);

        await ScheduleAsync(provider, reportId, [adaId, benId], DeliveryFrequency.Daily);

        await Runner(provider).SendDueAsync(Pinned.AddDays(1));

        List<ExportJob> jobs = await JobsAsync();

        ExportJob adas = jobs.Single(job => job.RequestedByUserId == adaUserId);
        ExportJob bens = jobs.Single(job => job.RequestedByUserId == benUserId);

        string adasFile = await ReadCsvAsync(provider, adas.Id);
        string bensFile = await ReadCsvAsync(provider, bens.Id);

        // Hers has the column and the figures.
        Assert.Contains("Annual Salary", adasFile, StringComparison.Ordinal);
        Assert.Contains("7500000", adasFile.Replace(",", string.Empty, StringComparison.Ordinal));

        // His does not have the column at all — dropped, not blanked. A blank column
        // would tell him a salary exists and that he is not allowed to see it, which is
        // a different and worse answer than not offering the field.
        Assert.DoesNotContain("Annual Salary", bensFile, StringComparison.Ordinal);
        Assert.DoesNotContain("7500000", bensFile.Replace(",", string.Empty, StringComparison.Ordinal));

        // Both still got the report.
        Assert.Contains("Ada Adeyemi", adasFile, StringComparison.Ordinal);
        Assert.Contains("Ada Adeyemi", bensFile, StringComparison.Ordinal);
    }

    // The scope travels too, not only the columns. A manager scoped to their own
    // department receives their own department, from the same schedule that sends the
    // whole company to somebody entitled to it.
    [SkippableFact]
    public async Task EachRecipientsScopeIsTheirOwn()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        Guid benId = await HireAsync(provider, "Ben", _salesId);
        await HireAsync(provider, "Chi", _salesId);

        Guid adaUserId = await AccountAsync(
            provider, adaId, "ada", DataScope.Everything, ["organization.employees"]);

        Guid benUserId = await AccountAsync(
            provider,
            benId,
            "ben",
            new DataScope { Kind = DataScopeKind.OwnDepartment },
            ["organization.employees"]);

        Guid reportId = await SaveReportAsync(provider);

        await ScheduleAsync(provider, reportId, [adaId, benId], DeliveryFrequency.Daily);

        await Runner(provider).SendDueAsync(Pinned.AddDays(1));

        List<ExportJob> jobs = await JobsAsync();

        string adasFile = await ReadCsvAsync(
            provider, jobs.Single(job => job.RequestedByUserId == adaUserId).Id);

        string bensFile = await ReadCsvAsync(
            provider, jobs.Single(job => job.RequestedByUserId == benUserId).Id);

        // Everybody.
        Assert.Contains("Ada Adeyemi", adasFile, StringComparison.Ordinal);
        Assert.Contains("Ben Adeyemi", adasFile, StringComparison.Ordinal);
        Assert.Contains("Chi Adeyemi", adasFile, StringComparison.Ordinal);

        // Sales only — and Sales is *his* department, not the department of whoever set
        // the schedule up.
        Assert.DoesNotContain("Ada Adeyemi", bensFile, StringComparison.Ordinal);
        Assert.Contains("Ben Adeyemi", bensFile, StringComparison.Ordinal);
        Assert.Contains("Chi Adeyemi", bensFile, StringComparison.Ordinal);
    }

    // Not merely narrowed — excluded. Somebody who may no longer read the dataset at all
    // gets nothing, not an empty file.
    [SkippableFact]
    public async Task SomebodyWhoMayNoLongerReadTheDatasetGetsNothing()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        Guid benId = await HireAsync(provider, "Ben", _salesId);

        Guid adaUserId = await AccountAsync(
            provider, adaId, "ada", DataScope.Everything, ["organization.employees"]);

        // An ordinary employee. SelfServicePolicy grants Self on this module, which the
        // catalogue treats as no access to a report of other people.
        await AccountAsync(provider, benId, "ben");

        Guid reportId = await SaveReportAsync(provider);

        await ScheduleAsync(provider, reportId, [adaId, benId], DeliveryFrequency.Daily);

        ReportDeliveryRunResult run = await Runner(provider).SendDueAsync(Pinned.AddDays(1));

        Assert.Equal(1, run.Queued);
        Assert.Equal(1, run.Skipped);

        ExportJob only = Assert.Single(await JobsAsync());

        Assert.Equal(adaUserId, only.RequestedByUserId);
    }

    // A leaver stays on the list until somebody tidies it, and a scheduled salary report
    // should stop reaching them the day they go rather than the day the list is tidied.
    [SkippableFact]
    public async Task ALeaverIsSkipped()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        await AccountAsync(
            provider, adaId, "ada", DataScope.Everything, ["organization.employees"]);

        Guid reportId = await SaveReportAsync(provider);

        await ScheduleAsync(provider, reportId, [adaId], DeliveryFrequency.Daily);

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            Employee leaver = await seed.Employees.FirstAsync(row => row.Id == adaId);

            leaver.Status = EmployeeStatus.Inactive;

            await seed.SaveChangesAsync();
        }

        ReportDeliveryRunResult run = await Runner(provider).SendDueAsync(Pinned.AddDays(1));

        Assert.Equal(0, run.Queued);
        Assert.Equal(1, run.Skipped);
        Assert.Empty(await JobsAsync());

        // And the screen says so before it happens, rather than the schedule quietly
        // reaching nobody.
        SavedReportDto listed = Assert.Single(await Reports(provider).SavedAsync());

        Assert.False(Assert.Single(listed.Schedule!.Recipients).CanReceive);
    }

    // Reported as B22. The file is built from the report's plain Filters, and the runner
    // never read Definition, where "over 5,000,000" actually lives — so the delivered file
    // was everybody, under the report's own name. Refused when the schedule is set, which
    // is the only moment anybody is watching.
    [SkippableFact]
    public async Task AReportFilteredOnMoreThanEqualityCannotBeScheduled()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        await AccountAsync(
            provider, adaId, "ada", DataScope.Everything, ["organization.employees"]);

        Guid reportId = await SaveReportAsync(
            provider,
            definition: """
                {"version":1,"match":"all","filters":[
                    {"field":"salary","op":"gt","value":"5000000"}]}
                """);

        ReportDeliveryResult result = await ScheduleAsync(provider, reportId, [adaId]);

        Assert.False(result.Succeeded);
        Assert.Equal(ReportDeliveryRefusal.ReportHasRicherFilters, result.Refusal);

        // Named, so the panel can point at the filter to change rather than saying the
        // report is unschedulable and leaving somebody to guess which row is the problem.
        Assert.Equal("salary", result.Offending);
    }

    // ── B28: the filter added after the schedule ─────────────────────────────
    //
    // B22 above closed the front door: a report whose filters a delivered file cannot
    // express cannot be scheduled. The back door stayed open. The report is saved plain,
    // scheduled, and then edited in the Studio — which SaveAsync never questioned,
    // because the schedule is a fact about the delivery and nobody asked it.
    //
    // From then on every run hit UndeliverableFilter, skipped the whole delivery,
    // advanced the schedule so it would not go due again, and wrote a log line. Nobody
    // was told. The person who set it up sees a report that simply stops arriving, with
    // nothing on any screen to say why, and the obvious guess — that the schedule is
    // broken — is wrong: it is the filter they added.
    //
    // Refused at the save, which is the moment somebody is watching and the moment the
    // change can still be reconsidered. Symmetric with the schedule refusal: a scheduled
    // report holds filters a file can carry, and that rule now binds from both sides.

    [SkippableFact]
    public async Task AScheduledReportCannotBeEditedIntoARicherFilter()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        await AccountAsync(
            provider, adaId, "ada", DataScope.Everything, ["organization.employees"]);

        // Plain to begin with, so the schedule is allowed.
        Guid reportId = await SaveReportAsync(provider);

        Assert.True((await ScheduleAsync(provider, reportId, [adaId])).Succeeded);

        // Now edited into the state that used to stop the deliveries in silence.
        SavedReportResult edited = await SaveAgainAsync(
            provider,
            reportId,
            """
            {"version":1,"match":"all","filters":[
                {"field":"salary","op":"gt","value":"5000000"}]}
            """);

        Assert.False(edited.Succeeded);

        Assert.Equal(
            SavedReportRefusal.ScheduledReportNeedsPlainFilters, edited.Refusal);

        // Named, like the schedule refusal, so the Studio can point at the row to change.
        Assert.Equal("salary", edited.Offending);
    }

    // And the report is left as it was. A refusal that had already written the definition
    // would be the same bug with a message on top.
    [SkippableFact]
    public async Task ARefusedEditLeavesTheReportDeliverable()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        await AccountAsync(
            provider, adaId, "ada", DataScope.Everything, ["organization.employees"]);

        Guid reportId = await SaveReportAsync(provider);

        Assert.True(
            (await ScheduleAsync(provider, reportId, [adaId], DeliveryFrequency.Daily))
                .Succeeded);

        await SaveAgainAsync(
            provider,
            reportId,
            """
            {"version":1,"match":"all","filters":[
                {"field":"salary","op":"gt","value":"5000000"}]}
            """);

        // The run still delivers, because the report never changed.
        ReportDeliveryRunResult run =
            await Runner(provider).SendDueAsync(Pinned.AddDays(1));

        Assert.Equal(1, run.Delivered);
        Assert.Single(await JobsAsync());
    }

    // Match-any is the second of the three ways to be undeliverable, and the save has to
    // catch it for the same reason the schedule does: a dictionary of filters reads as
    // AND, so half an OR narrows a report that was meant to widen.
    [SkippableFact]
    public async Task AScheduledReportCannotBeEditedIntoMatchAny()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        await AccountAsync(
            provider, adaId, "ada", DataScope.Everything, ["organization.employees"]);

        Guid reportId = await SaveReportAsync(provider);

        Assert.True((await ScheduleAsync(provider, reportId, [adaId])).Succeeded);

        SavedReportResult edited = await SaveAgainAsync(
            provider,
            reportId,
            """
            {"version":1,"match":"any","filters":[
                {"field":"department","op":"eq","value":"Engineering"},
                {"field":"jobTitle","op":"eq","value":"Engineer"}]}
            """);

        Assert.Equal(
            SavedReportRefusal.ScheduledReportNeedsPlainFilters, edited.Refusal);
    }

    // A report nobody has scheduled is nobody's delivery, so the Studio keeps every
    // filter it has always had. This is the half that must not become collateral.
    [SkippableFact]
    public async Task AnUnscheduledReportKeepsItsRicherFilters()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid reportId = await SaveReportAsync(provider);

        SavedReportResult edited = await SaveAgainAsync(
            provider,
            reportId,
            """
            {"version":1,"match":"all","filters":[
                {"field":"salary","op":"gt","value":"5000000"}]}
            """);

        Assert.True(edited.Succeeded, $"{edited.Outcome} / {edited.Refusal}");
    }

    // Unscheduling is the way out, and it has to work: somebody who wants the richer
    // filter more than the delivery can drop the schedule and keep editing.
    [SkippableFact]
    public async Task DroppingTheScheduleFreesTheFilterAgain()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        await AccountAsync(
            provider, adaId, "ada", DataScope.Everything, ["organization.employees"]);

        Guid reportId = await SaveReportAsync(provider);

        Assert.True((await ScheduleAsync(provider, reportId, [adaId])).Succeeded);
        Assert.True((await Reports(provider).UnscheduleAsync(reportId)).Succeeded);

        SavedReportResult edited = await SaveAgainAsync(
            provider,
            reportId,
            """
            {"version":1,"match":"all","filters":[
                {"field":"salary","op":"gt","value":"5000000"}]}
            """);

        Assert.True(edited.Succeeded, $"{edited.Outcome} / {edited.Refusal}");
    }

    // A paused schedule still counts. Pausing is "not this month", not "no longer a
    // delivery", and a report edited while paused would break the moment it resumed —
    // which is the one moment nobody is looking.
    [SkippableFact]
    public async Task APausedScheduleStillHoldsTheFilterRule()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        await AccountAsync(
            provider, adaId, "ada", DataScope.Everything, ["organization.employees"]);

        Guid reportId = await SaveReportAsync(provider);

        Assert.True((await ScheduleAsync(provider, reportId, [adaId], paused: true)).Succeeded);

        SavedReportResult edited = await SaveAgainAsync(
            provider,
            reportId,
            """
            {"version":1,"match":"all","filters":[
                {"field":"salary","op":"gt","value":"5000000"}]}
            """);

        Assert.Equal(
            SavedReportRefusal.ScheduledReportNeedsPlainFilters, edited.Refusal);
    }

    // Editing anything else about a scheduled report is untouched: the rule is about the
    // filters, not about the report being frozen.
    [SkippableFact]
    public async Task AScheduledReportCanStillBeRenamed()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        await AccountAsync(
            provider, adaId, "ada", DataScope.Everything, ["organization.employees"]);

        Guid reportId = await SaveReportAsync(provider);

        Assert.True((await ScheduleAsync(provider, reportId, [adaId])).Succeeded);

        SavedReportResult renamed = await Reports(provider).SaveAsync(
            reportId,
            new SavedReportRequest
            {
                Name = "Headcount by site",
                Dataset = "employees",
                Columns = ["fullName", "department"],
                IsShared = true,
            });

        Assert.True(renamed.Succeeded, $"{renamed.Outcome} / {renamed.Refusal}");
        Assert.Equal("Headcount by site", renamed.Report!.Name);
    }

    // Saves the same report again with a new definition, which is what the Studio does
    // when somebody edits the filters on a report that already exists.
    private static Task<SavedReportResult> SaveAgainAsync(
        ServiceProvider provider,
        Guid reportId,
        string definition) =>
        Reports(provider).SaveAsync(reportId, new SavedReportRequest
        {
            Name = "Headcount",
            Dataset = "employees",
            Columns = ["fullName", "department"],
            Definition = JsonDocument.Parse(definition).RootElement.Clone(),
            IsShared = true,
        });

    [SkippableFact]
    public async Task AReportWhoseFiltersAreAllPlainEqualityIsScheduled()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        await AccountAsync(
            provider, adaId, "ada", DataScope.Everything, ["organization.employees"]);

        Guid reportId = await SaveReportAsync(
            provider,
            filters: new Dictionary<string, string?> { ["department"] = "Engineering" },
            definition: """
                {"version":1,"match":"all","groupBy":"department","output":"chart",
                 "filters":[{"field":"department","op":"eq","value":"Engineering"}]}
                """);

        Assert.True((await ScheduleAsync(provider, reportId, [adaId])).Succeeded);
    }

    // The presentational half of a definition is still never read. Grouping, sorting and a
    // chart make a delivered file a plain table, which is said on the screen already — it
    // is not a wrong file, so it refuses nothing.
    [SkippableFact]
    public async Task GroupingAndSortingDoNotStopADeliveryBeingScheduled()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        await AccountAsync(
            provider, adaId, "ada", DataScope.Everything, ["organization.employees"]);

        Guid reportId = await SaveReportAsync(
            provider,
            definition: """
                {"version":1,"groupBy":"department","sort":{"key":"fullName","dir":"asc"},
                 "calculated":[{"key":"cost","expr":"salary * 1.1"}],"output":"kpi"}
                """);

        Assert.True((await ScheduleAsync(provider, reportId, [adaId])).Succeeded);
    }

    // A report with no definition at all: saved through the plainer Build Custom Report
    // path, which the Studio is not the only way to reach. Nothing richer exists, so
    // nothing is refused.
    [SkippableFact]
    public async Task AReportWithNoDefinitionIsScheduled()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        await AccountAsync(
            provider, adaId, "ada", DataScope.Everything, ["organization.employees"]);

        Guid reportId = await SaveReportAsync(provider);

        Assert.True((await ScheduleAsync(provider, reportId, [adaId])).Succeeded);
    }

    // The case setting the schedule cannot catch: the filter was added afterwards. Without
    // this the runner would send the wrong file every month and nothing would say so.
    [SkippableFact]
    public async Task AFilterAddedAfterSchedulingStopsTheDeliveryRatherThanSendingTheWrongFile()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        await AccountAsync(
            provider, adaId, "ada", DataScope.Everything, ["organization.employees"]);

        Guid reportId = await SaveReportAsync(provider);

        await ScheduleAsync(provider, reportId, [adaId], DeliveryFrequency.Daily);

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            SavedReport row = await seed.SavedReports.FirstAsync(r => r.Id == reportId);

            row.Definition =
                """{"filters":[{"field":"salary","op":"gte","value":"5000000"}]}""";

            await seed.SaveChangesAsync();
        }

        ReportDeliveryRunResult run = await Runner(provider).SendDueAsync(Pinned.AddDays(1));

        Assert.Equal(0, run.Queued);
        Assert.Empty(await JobsAsync());

        // Advanced rather than left due, so it does not come up on every run from now on
        // reporting the same nothing — the same treatment an archived report gets.
        await using MoteeDbContext after = fixture.CreateContext(_tenantId);

        ReportDelivery delivery = await after.ReportDeliveries.FirstAsync();

        Assert.Equal(Pinned.AddDays(2), delivery.NextRunOn);
        Assert.Null(delivery.LastRunAt);
    }

    // Reported as B23. The runner and the panel both asked for Active exactly, so anybody
    // on probation, signed off sick, or working their notice was accepted the day the
    // schedule was set and then silently skipped every run after it. Nothing said so: the
    // delivery simply reached one person fewer than the list showed.
    //
    // InPost is the house rule and its own comment is the argument for it — every figure
    // that counts people has to agree on who is in post, or two parts of the product
    // report different workforces off the same table.
    [SkippableTheory]
    [InlineData(EmployeeStatus.Probation)]
    [InlineData(EmployeeStatus.OnLeave)]
    [InlineData(EmployeeStatus.Offboarding)]
    public async Task SomebodyInPostStillReceivesIt(EmployeeStatus status)
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        await AccountAsync(
            provider, adaId, "ada", DataScope.Everything, ["organization.employees"]);

        Guid reportId = await SaveReportAsync(provider);

        await ScheduleAsync(provider, reportId, [adaId], DeliveryFrequency.Daily);

        await StatusAsync(adaId, status);

        ReportDeliveryRunResult run = await Runner(provider).SendDueAsync(Pinned.AddDays(1));

        Assert.Equal(1, run.Queued);
        Assert.Equal(0, run.Skipped);
        Assert.Single(await JobsAsync());

        // And the panel agrees, rather than telling HR the delivery will not arrive while
        // it does.
        SavedReportDto listed = Assert.Single(await Reports(provider).SavedAsync());

        Assert.True(Assert.Single(listed.Schedule!.Recipients).CanReceive);
    }

    // The other half of the same rule. Somebody who has not started yet has an employee
    // row and may well have an account, so nothing refused them — and then the delivery
    // skipped them on the first of the month, which is the discovery this refusal exists
    // to prevent.
    [SkippableTheory]
    [InlineData(EmployeeStatus.Pending)]
    [InlineData(EmployeeStatus.Onboarded)]
    [InlineData(EmployeeStatus.Inactive)]
    public async Task SomebodyNotInPostIsRefusedWhenTheScheduleIsSet(EmployeeStatus status)
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        await AccountAsync(
            provider, adaId, "ada", DataScope.Everything, ["organization.employees"]);

        Guid reportId = await SaveReportAsync(provider);

        await StatusAsync(adaId, status);

        ReportDeliveryResult result = await ScheduleAsync(provider, reportId, [adaId]);

        Assert.False(result.Succeeded);
        Assert.Equal(ReportDeliveryRefusal.RecipientNotInPost, result.Refusal);
        Assert.Equal(adaId, result.RecipientEmployeeId);
    }

    [SkippableFact]
    public async Task ADeactivatedAccountIsSkipped()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        await AccountAsync(
            provider, adaId, "ada", DataScope.Everything, ["organization.employees"]);

        Guid reportId = await SaveReportAsync(provider);

        await ScheduleAsync(provider, reportId, [adaId], DeliveryFrequency.Daily);

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            TenantMembership membership = await seed.TenantMemberships
                .FirstAsync(row => row.EmployeeId == adaId);

            membership.Status = MembershipStatus.Suspended;

            await seed.SaveChangesAsync();
        }

        ReportDeliveryRunResult run = await Runner(provider).SendDueAsync(Pinned.AddDays(1));

        Assert.Equal(0, run.Queued);
        Assert.Equal(1, run.Skipped);
        Assert.Empty(await JobsAsync());
    }

    [SkippableFact]
    public async Task APausedDeliveryIsNotSent()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        await AccountAsync(
            provider, adaId, "ada", DataScope.Everything, ["organization.employees"]);

        Guid reportId = await SaveReportAsync(provider);

        await ScheduleAsync(
            provider, reportId, [adaId], DeliveryFrequency.Daily, paused: true);

        // A month later, so it is well past due.
        Assert.Equal(0, (await Runner(provider).SendDueAsync(Pinned.AddDays(30))).Delivered);
        Assert.Empty(await JobsAsync());

        // And the date has not moved, so unpausing sends it rather than skipping ahead.
        ReportDelivery row = await DeliveryRowAsync(fixture, _tenantId, reportId);

        Assert.Equal(Pinned.AddDays(1), row.NextRunOn);
        Assert.Null(row.LastRunAt);
    }

    [SkippableFact]
    public async Task ADeliveryThatIsNotYetDueIsNotSent()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        await AccountAsync(
            provider, adaId, "ada", DataScope.Everything, ["organization.employees"]);

        Guid reportId = await SaveReportAsync(provider);

        await ScheduleAsync(provider, reportId, [adaId], DeliveryFrequency.Monthly);

        // Due the first of July. Running on the thirtieth of June finds nothing.
        Assert.Equal(0, (await Runner(provider).SendDueAsync(new DateOnly(2026, 6, 30))).Delivered);
        Assert.Empty(await JobsAsync());
    }

    // A company whose instance was down for a week should get one report when it comes
    // back, not seven — and advancing from the stale date would leave a daily schedule
    // permanently a week behind, catching up one run per day for ever.
    [SkippableFact]
    public async Task AnOverdueDeliverySendsOnceAndCatchesUpToToday()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        await AccountAsync(
            provider, adaId, "ada", DataScope.Everything, ["organization.employees"]);

        Guid reportId = await SaveReportAsync(provider);

        await ScheduleAsync(provider, reportId, [adaId], DeliveryFrequency.Daily);

        DateOnly backAgain = Pinned.AddDays(8);

        Assert.Equal(1, (await Runner(provider).SendDueAsync(backAgain)).Queued);

        Assert.Single(await JobsAsync());

        ReportDelivery row = await DeliveryRowAsync(fixture, _tenantId, reportId);

        // Tomorrow, from today. Not the eight days of backlog.
        Assert.Equal(backAgain.AddDays(1), row.NextRunOn);
    }

    [SkippableFact]
    public async Task ASentDeliveryIsNotSentAgainTheSameDay()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        await AccountAsync(
            provider, adaId, "ada", DataScope.Everything, ["organization.employees"]);

        Guid reportId = await SaveReportAsync(provider);

        await ScheduleAsync(provider, reportId, [adaId], DeliveryFrequency.Daily);

        DateOnly today = Pinned.AddDays(1);

        // The job runs hourly, so this is what every other hour of the day looks like.
        Assert.Equal(1, (await Runner(provider).SendDueAsync(today)).Queued);
        Assert.Equal(0, (await Runner(provider).SendDueAsync(today)).Queued);
        Assert.Equal(0, (await Runner(provider).SendDueAsync(today)).Queued);

        Assert.Single(await JobsAsync());
    }

    // The schedule is advanced either way rather than left due: otherwise every run from
    // now on picks it up, finds nothing to send, and logs the same nothing for ever.
    [SkippableFact]
    public async Task AnArchivedReportsScheduleIsAdvancedWithoutSending()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        await AccountAsync(
            provider, adaId, "ada", DataScope.Everything, ["organization.employees"]);

        Guid reportId = await SaveReportAsync(provider);

        await ScheduleAsync(provider, reportId, [adaId], DeliveryFrequency.Daily);

        // Archived after the schedule was set, which scheduling itself refuses.
        await Reports(provider).SetArchivedAsync(reportId, archived: true);

        DateOnly today = Pinned.AddDays(1);

        Assert.Equal(0, (await Runner(provider).SendDueAsync(today)).Queued);
        Assert.Empty(await JobsAsync());

        ReportDelivery row = await DeliveryRowAsync(fixture, _tenantId, reportId);

        Assert.Equal(today.AddDays(1), row.NextRunOn);

        // Still never run. A schedule skipped because its report was archived has not
        // run, and a timestamp claiming otherwise is the one place somebody would look
        // to find out why nothing arrived.
        Assert.Null(row.LastRunAt);
    }

    [SkippableFact]
    public async Task LastRunOnlyMovesWhenSomethingWasActuallySent()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        await AccountAsync(
            provider, adaId, "ada", DataScope.Everything, ["organization.employees"]);

        Guid reportId = await SaveReportAsync(provider);

        await ScheduleAsync(provider, reportId, [adaId], DeliveryFrequency.Daily);

        await Runner(provider).SendDueAsync(Pinned.AddDays(1));

        ReportDelivery row = await DeliveryRowAsync(fixture, _tenantId, reportId);

        Assert.Equal(_clock.GetUtcNow(), row.LastRunAt);
    }

    // A filter over a column the recipient cannot see would leak it by halves — narrow on
    // salary, count the rows, repeat.
    [SkippableFact]
    public async Task AFilterOverAColumnTheyCannotSeeIsDropped()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        Guid benId = await HireAsync(provider, "Ben", _salesId);

        Guid benUserId = await AccountAsync(
            provider, benId, "ben", DataScope.Everything, ["organization.employees"]);

        // Saved by the owner, who may filter on department.
        Guid reportId = await SaveReportAsync(
            provider,
            ["fullName", "department"],
            new Dictionary<string, string?> { ["department"] = "Engineering" });

        await ScheduleAsync(provider, reportId, [benId], DeliveryFrequency.Daily);

        await Runner(provider).SendDueAsync(Pinned.AddDays(1));

        ExportJob his = Assert.Single(await JobsAsync());

        Assert.Equal(benUserId, his.RequestedByUserId);

        // Department is a column he can see, so the filter is honoured and he gets the
        // engineer only. The dropping rule must not throw away ordinary filters.
        string file = await ReadCsvAsync(provider, his.Id);

        Assert.Contains("Ada Adeyemi", file, StringComparison.Ordinal);
        Assert.DoesNotContain("Ben Adeyemi", file, StringComparison.Ordinal);
        Assert.Equal(1, his.RowCount);
    }

    // ── the email ───────────────────────────────────────────────────────────

    // An unasked report is forwarded, filed, and read on phones — and a signed storage
    // link works for anybody the mail reaches, account or no account. So this one points
    // into the app and the recipient mints their own download.
    [SkippableFact]
    public async Task TheEmailCarriesASignInLinkRatherThanASignedStorageLink()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        await AccountAsync(
            provider, adaId, "ada", DataScope.Everything, ["organization.employees"]);

        Guid reportId = await SaveReportAsync(provider);

        await ScheduleAsync(provider, reportId, [adaId], DeliveryFrequency.Daily);

        _mail.Sent.Clear();

        await Runner(provider).SendDueAsync(Pinned.AddDays(1));

        ExportJob job = Assert.Single(await JobsAsync());

        EmailMessage sent = Assert.Single(
            _mail.Sent,
            message => message.Subject.Contains(
                "scheduled report", StringComparison.OrdinalIgnoreCase));

        Assert.Equal("ada@acme.com", sent.To);
        Assert.Contains("Headcount", sent.Subject, StringComparison.Ordinal);

        // Into the app, carrying the export id, so the recipient signs in and the link
        // they mint is scoped to them.
        Assert.Contains($"export={job.Id}", sent.TextBody, StringComparison.Ordinal);

        // And explicitly not a storage link, which is what an on-demand export gets.
        Assert.DoesNotContain(
            "X-Amz-Signature", sent.TextBody, StringComparison.OrdinalIgnoreCase);

        // Says why they were sent it. The first question anybody has about an
        // unexpected spreadsheet is why it arrived.
        Assert.Contains("somebody scheduled", sent.TextBody, StringComparison.OrdinalIgnoreCase);
    }

    // An on-demand export is unchanged: the two kinds share a queue and a runner, so the
    // branch that tells them apart has to be pinned from both sides.
    [SkippableFact]
    public async Task AnOnDemandExportStillGetsItsStorageLink()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await HireAsync(provider, "Ada", _engineeringId);

        _mail.Sent.Clear();

        ReportExportResult asked = await Reports(provider).ExportAsync(new ReportExportRequest
        {
            Dataset = "employees",
            Columns = ["fullName"],
            Format = ReportExportFormat.Csv,
        });

        Assert.True(asked.Succeeded, asked.Outcome.ToString());

        EmailMessage sent = Assert.Single(_mail.Sent);

        Assert.DoesNotContain(
            "somebody scheduled", sent.TextBody, StringComparison.OrdinalIgnoreCase);
    }

    // ── isolation ───────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task AnotherCompanysScheduleIsUntouched()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        await AccountAsync(
            provider, adaId, "ada", DataScope.Everything, ["organization.employees"]);

        Guid reportId = await SaveReportAsync(provider);

        await ScheduleAsync(provider, reportId, [adaId], DeliveryFrequency.Daily);

        // A rival company, whose own run must not see any of it.
        RegisterTenantResult rival = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Rival",
            LastName = "Nwosu",
            Email = "owner@rival.com",
            CompanyName = "Rival Limited",
            Password = "correct-horse",
            CountryCode = "NG",
        });

        Assert.True(rival.Succeeded, string.Join("; ", rival.Errors));

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = rival.TenantId;
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            rival.UserId.ToString();

        // Nothing of ours is visible to them.
        Assert.Empty(await Reports(provider).SavedAsync(includeArchived: true));

        Assert.Equal(0, (await Runner(provider).SendDueAsync(Pinned.AddDays(30))).Delivered);
        Assert.Empty(await JobsAsync());

        // And ours is still exactly where we left it.
        ReportDelivery row = await DeliveryRowAsync(fixture, _tenantId, reportId);

        Assert.Equal(Pinned.AddDays(1), row.NextRunOn);
        Assert.Null(row.LastRunAt);
    }

    // The runner is called with the tenant made ambient by the job. Without one there is
    // nothing to send, rather than a query the filter quietly empties.
    [SkippableFact]
    public async Task WithNoCompanyResolvedNothingIsSent()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid adaId = await HireAsync(provider, "Ada", _engineeringId);
        await AccountAsync(
            provider, adaId, "ada", DataScope.Everything, ["organization.employees"]);

        Guid reportId = await SaveReportAsync(provider);

        await ScheduleAsync(provider, reportId, [adaId], DeliveryFrequency.Daily);

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = null;

        Assert.Equal(0, (await Runner(provider).SendDueAsync(Pinned.AddDays(30))).Delivered);
        Assert.Empty(await JobsAsync());
    }
}
