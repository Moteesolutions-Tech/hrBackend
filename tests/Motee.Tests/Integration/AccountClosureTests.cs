using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Api.Jobs;
using Motee.Application.Auth;
using Motee.Application.Employees;
using Motee.Application.Exports;
using Motee.Application.Notifications;
using Motee.Application.Organisation;
using Motee.Application.Tenancy;
using Motee.Domain.Employees;
using Motee.Domain.Files;
using Motee.Domain.Organisation;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Identity;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// Closing a company account.
//
// The destructive one, and most of this is about the gates rather than the deletion:
// only the owner may ask, they type the company name out, the link goes to their own
// mailbox, and then it waits a month. Nothing is deleted until all four are true, and
// the only thing that can delete it is the nightly job.
//
// The catalogue assertion below is the one that matters most. A company that asks to be
// deleted and finds its payroll still on the system has been told something untrue, so
// the test does not check a list of tables somebody remembered to write down — it reads
// every table in the schema with a tenant_id column and insists not one of them still
// holds a row.
[Collection(PostgresCollection.Name)]
public class AccountClosureTests(PostgresFixture fixture)
{
    private static readonly DateTimeOffset Pinned =
        new(2026, 7, 1, 9, 0, 0, TimeSpan.Zero);

    private const string LinkPrefix = "https://app.test/close-account/";

    private const string ConfirmSubject = "Confirm closing";

    private readonly MovableClock _clock = new(Pinned);

    private readonly FakeStorage _storage = new();

    private readonly RecordingEmailSender _mail = new();

    private Guid _tenantId;
    private Guid _ownerUserId;

    private async Task<ServiceProvider> ArrangeAsync()
    {
        await fixture.ResetAsync();

        _tenantId = await RegisterAsync("Acme Corporation", "owner@acme.com");
        _ownerUserId = await OwnerOfAsync(_tenantId);

        ServiceProvider provider = fixture.BuildProvider(services =>
        {
            services.AddSingleton<TimeProvider>(_clock);
            services.AddSingleton<IFileStorage>(_storage);
            services.AddScoped<IEmailSender>(_ => _mail);
        });

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;

        ActAs(provider, _ownerUserId);

        return provider;
    }

    private async Task<Guid> RegisterAsync(string company, string email)
    {
        RegisterTenantResult registration = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Owner",
            LastName = "Bello",
            Email = email,
            CompanyName = company,
            Password = "correct-horse",
            CountryCode = "NG",
        });

        Assert.True(registration.Succeeded, string.Join("; ", registration.Errors));

        return registration.TenantId;
    }

    private async Task<Guid> OwnerOfAsync(Guid tenantId)
    {
        await using MoteeDbContext read = fixture.CreateContext(tenantId);

        return await read.TenantMemberships
            .IgnoreQueryFilters()
            .Where(membership => membership.TenantId == tenantId && membership.IsOwner)
            .Select(membership => membership.UserId)
            .FirstAsync();
    }

    private static void ActAs(ServiceProvider provider, Guid userId) =>
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            userId.ToString();

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static CloseAccountRequest Ask(
        string name = "Acme Corporation",
        string? reason = null) => new()
    {
        ConfirmCompanyName = name,
        Reason = reason,
    };

    // The raw token exists in exactly one place — the email — because only its hash is
    // stored, so the test reads it the way the owner does.
    private string Token()
    {
        EmailMessage sent = _mail.Sent.Last(message =>
            message.Subject.StartsWith(ConfirmSubject, StringComparison.Ordinal));

        int at = sent.TextBody.IndexOf(LinkPrefix, StringComparison.Ordinal);

        Assert.True(at >= 0, sent.TextBody);

        return sent.TextBody[(at + LinkPrefix.Length)..].Split('\n', '\r', ' ')[0];
    }

    private async Task<TenantClosure> StoredAsync()
    {
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        return await read.TenantClosures
            .IgnoreQueryFilters()
            .Where(closure => closure.TenantId == _tenantId)
            .OrderByDescending(closure => closure.RequestedAt)
            .FirstAsync();
    }

    // Null when the company no longer exists at all, which is what a purge leaves.
    private async Task<string?> TenantStatusAsync(Guid tenantId)
    {
        await using MoteeDbContext read = fixture.CreateContext();

        return await read.Tenants
            .IgnoreQueryFilters()
            .Where(tenant => tenant.Id == tenantId)
            .Select(tenant => tenant.Status)
            .FirstOrDefaultAsync();
    }

    private async Task RunJobAsync(ServiceProvider provider)
    {
        using IServiceScope scope = provider.CreateScope();

        await new AccountClosureJob(
            scope.ServiceProvider.GetRequiredService<MoteeDbContext>(),
            _storage,
            _clock,
            NullLoggerFor<AccountClosureJob>()).RunAsync();
    }

    private static Microsoft.Extensions.Logging.ILogger<T> NullLoggerFor<T>() =>
        Microsoft.Extensions.Logging.Abstractions.NullLogger<T>.Instance;

    // Every table in the schema carrying a tenant_id, asked whether it still holds a row
    // for this company. Read from the catalogue rather than listed here, for the reason
    // the job itself is: a hand-kept list is one module away from leaving a company's
    // data behind, and the way anybody would find out is the company asking why its
    // payroll is still on the system.
    private async Task<List<string>> TablesStillHoldingAsync(Guid tenantId)
    {
        await using MoteeDbContext read = fixture.CreateContext();

        DbConnection connection = read.Database.GetDbConnection();

        await connection.OpenAsync();

        List<string> tables = [];

        await using (DbCommand catalogue = connection.CreateCommand())
        {
            catalogue.CommandText =
                """
                SELECT quote_ident(table_name)
                FROM information_schema.columns
                WHERE table_schema = 'public'
                  AND column_name = 'tenant_id'
                  AND table_name <> 'tenants'
                ORDER BY table_name
                """;

            await using DbDataReader reader = await catalogue.ExecuteReaderAsync();

            while (await reader.ReadAsync())
            {
                tables.Add(reader.GetString(0));
            }
        }

        // A catalogue read that came back with nothing would make every assertion here
        // pass while checking nothing at all.
        Assert.True(tables.Count > 50, $"Only {tables.Count} tenant-scoped tables found.");

        List<string> holding = [];

        foreach (string table in tables)
        {
            await using DbCommand count = connection.CreateCommand();

            // The name comes from information_schema and through quote_ident; the only
            // value is a parameter.
            count.CommandText = $"SELECT count(*) FROM {table} WHERE tenant_id = @tenant";

            DbParameter parameter = count.CreateParameter();
            parameter.ParameterName = "tenant";
            parameter.Value = tenantId;
            count.Parameters.Add(parameter);

            if (await count.ExecuteScalarAsync() is long rows && rows > 0)
            {
                holding.Add($"{table} ({rows})");
            }
        }

        return holding;
    }

    private async Task FileAsync(string key)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.StoredFiles.Add(new StoredFile
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            Purpose = FilePurpose.CompanyDocument,
            FileName = "handbook.pdf",
            ContentType = "application/pdf",
            SizeBytes = 2048,
            StorageKey = key,
            UploadedAt = Pinned,
        });

        await seed.SaveChangesAsync();

        _storage.Keys.Add(key);
    }

    [SkippableFact]
    public async Task AskingSendsALinkAndDeletesNothing()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        TenantClosureResult result = await Resolve<ITenantClosureService>(provider)
            .RequestAsync(Ask(reason: "Moving to a different system."));

        Assert.True(result.Succeeded, result.Outcome.ToString());
        Assert.Equal(TenantClosureStatus.AwaitingConfirmation, result.Closure!.Status);

        // No date yet. The clock starts when somebody has proved they meant it.
        Assert.Null(result.Closure.PurgeOn);
        Assert.False(result.Closure.IsClosing);

        // Nothing has changed about the company.
        Assert.NotEqual(TenantClosures.ClosingStatus, await TenantStatusAsync(_tenantId));
        Assert.NotEmpty(await TablesStillHoldingAsync(_tenantId));

        // And the link went to the owner's own address, which is the gate.
        EmailMessage sent = _mail.Sent.Last(message =>
            message.Subject.StartsWith(ConfirmSubject, StringComparison.Ordinal));

        Assert.Equal("owner@acme.com", sent.To);
        Assert.NotEmpty(Token());

        // The screen says which mailbox to look in without printing the address back at
        // whoever is reading it.
        Assert.Equal("o\u2022\u2022@acme.com", result.Closure.SentTo);
    }

    [SkippableFact]
    public async Task OnlyTheOwnerMayAsk()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ActAs(provider, Guid.NewGuid());

        // An HR admin with Settings access is not the person who decides a company stops
        // existing.
        Assert.Equal(
            ClosureOutcome.NotTheOwner,
            (await Resolve<ITenantClosureService>(provider).RequestAsync(Ask())).Outcome);

        Assert.Equal(
            ClosureOutcome.NotTheOwner,
            (await Resolve<ITenantClosureService>(provider).CancelAsync()).Outcome);

        // And no link went anywhere, so a refused attempt cannot be finished by somebody
        // reading the owner's inbox over their shoulder.
        Assert.DoesNotContain(
            _mail.Sent,
            message => message.Subject.StartsWith(ConfirmSubject, StringComparison.Ordinal));
    }

    [SkippableFact]
    public async Task TheCompanyNameHasToBeTypedOut()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            ClosureOutcome.NameDoesNotMatch,
            (await Resolve<ITenantClosureService>(provider).RequestAsync(Ask("Acme")))
                .Outcome);

        // A confirmation rather than a password: trimmed and case-insensitive, because
        // nothing is gained by also catching the shift key.
        Assert.True(
            (await Resolve<ITenantClosureService>(provider)
                .RequestAsync(Ask("  acme corporation ")))
                .Succeeded);
    }

    [SkippableFact]
    public async Task ConfirmingStartsTheClosingPeriod()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await Resolve<ITenantClosureService>(provider).RequestAsync(Ask());

        TenantClosureResult confirmed = await Resolve<ITenantClosureService>(provider)
            .ConfirmAsync(Token());

        Assert.True(confirmed.Succeeded, confirmed.Outcome.ToString());
        Assert.Equal(TenantClosureStatus.Scheduled, confirmed.Closure!.Status);
        Assert.True(confirmed.Closure.IsClosing);

        // Thirty days on the company's own calendar, counted from the confirmation
        // rather than the request.
        Assert.Equal(
            TenantClock.DayOf(Pinned, TenantClock.Nigeria).AddDays(TenantClosures.GraceDays),
            confirmed.Closure.PurgeOn);

        Assert.Equal(TenantClosures.ClosingStatus, await TenantStatusAsync(_tenantId));

        // And still nothing deleted. The company is closed, not gone.
        Assert.NotEmpty(await TablesStillHoldingAsync(_tenantId));
    }

    [SkippableFact]
    public async Task TheOwnerIsToldTheDate()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ITenantClosureService closures = Resolve<ITenantClosureService>(provider);

        await closures.RequestAsync(Ask());
        await closures.ConfirmAsync(Token());

        // A second mail rather than silence. The month to change their mind is the one
        // thing this process gives them, and nobody benefits from it going unmentioned.
        EmailMessage sent = _mail.Sent[^1];

        Assert.Equal("owner@acme.com", sent.To);
        Assert.Contains("31 July 2026", sent.Subject, StringComparison.Ordinal);
        Assert.Contains(
            "https://app.test/admin/settings", sent.TextBody, StringComparison.Ordinal);
    }

    [SkippableFact]
    public async Task CancellingPutsTheAccountBack()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ITenantClosureService closures = Resolve<ITenantClosureService>(provider);

        await closures.RequestAsync(Ask());
        await closures.ConfirmAsync(Token());

        TenantClosureResult cancelled = await Resolve<ITenantClosureService>(provider)
            .CancelAsync();

        Assert.True(cancelled.Succeeded, cancelled.Outcome.ToString());
        Assert.Equal(TenantClosureStatus.Cancelled, cancelled.Closure!.Status);
        Assert.False(cancelled.Closure.IsClosing);

        Assert.Equal("active", await TenantStatusAsync(_tenantId));

        // Nothing is in train any more, so the screen offers the button again rather
        // than a date.
        Assert.Null(await Resolve<ITenantClosureService>(provider).CurrentAsync());
    }

    [SkippableFact]
    public async Task OneClosureAtATime()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await Resolve<ITenantClosureService>(provider).RequestAsync(Ask());

        // Asking twice would send two links and leave both working.
        Assert.Equal(
            ClosureOutcome.AlreadyRequested,
            (await Resolve<ITenantClosureService>(provider).RequestAsync(Ask())).Outcome);
    }

    [SkippableFact]
    public async Task ALinkCannotBeUsedTwice()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await Resolve<ITenantClosureService>(provider).RequestAsync(Ask());

        string token = Token();

        Assert.True((await Resolve<ITenantClosureService>(provider).ConfirmAsync(token))
            .Succeeded);

        Assert.Equal(
            ClosureOutcome.TokenNotValid,
            (await Resolve<ITenantClosureService>(provider).ConfirmAsync(token)).Outcome);
    }

    [SkippableFact]
    public async Task AMadeUpLinkConfirmsNothing()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await Resolve<ITenantClosureService>(provider).RequestAsync(Ask());

        ITenantClosureService closures = Resolve<ITenantClosureService>(provider);

        Assert.Equal(
            ClosureOutcome.TokenNotValid,
            (await closures.ConfirmAsync("not-a-real-token")).Outcome);

        Assert.Equal(ClosureOutcome.TokenNotValid, (await closures.ConfirmAsync("")).Outcome);

        // And the real one still works, so a wrong guess has not burned it.
        Assert.Equal(TenantClosureStatus.AwaitingConfirmation, (await StoredAsync()).Status);
    }

    [SkippableFact]
    public async Task ALinkLeftAloneForTwoDaysStopsWorking()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await Resolve<ITenantClosureService>(provider).RequestAsync(Ask());

        string token = Token();

        _clock.Advance(TenantClosures.ConfirmWithin + TimeSpan.FromMinutes(1));

        Assert.Equal(
            ClosureOutcome.TokenNotValid,
            (await Resolve<ITenantClosureService>(provider).ConfirmAsync(token)).Outcome);

        // Lapsed rather than left waiting: asking again starts over, which is the safe
        // way for this one to fail.
        Assert.Equal(TenantClosureStatus.Expired, (await StoredAsync()).Status);
        Assert.NotEqual(TenantClosures.ClosingStatus, await TenantStatusAsync(_tenantId));

        Assert.True(
            (await Resolve<ITenantClosureService>(provider).RequestAsync(Ask())).Succeeded);
    }

    [SkippableFact]
    public async Task TheTokenIsNeverStoredInTheClear()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await Resolve<ITenantClosureService>(provider).RequestAsync(Ask());

        string token = Token();
        TenantClosure stored = await StoredAsync();

        // A token readable in the database is one an operator can use.
        Assert.NotEqual(token, stored.TokenHash);
        Assert.DoesNotContain(token, stored.TokenHash, StringComparison.Ordinal);
        Assert.Equal(64, stored.TokenHash.Length);
    }

    [SkippableFact]
    public async Task CancellingWithNothingInTrainSaysSo()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            ClosureOutcome.NothingInTrain,
            (await Resolve<ITenantClosureService>(provider).CancelAsync()).Outcome);
    }

    [SkippableFact]
    public async Task AReasonLongerThanTheLimitIsRefusedRatherThanTruncated()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            ClosureOutcome.ReasonTooLong,
            (await Resolve<ITenantClosureService>(provider)
                .RequestAsync(Ask(reason: new string('x', TenantClosures.LongestReason + 1))))
                .Outcome);
    }

    [SkippableFact]
    public async Task NobodyButTheOwnerSignsInWhileTheAccountIsClosing()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid departmentId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" }))
            .Department!.Id;

        Guid employeeId = (await Resolve<IEmployeeService>(provider).CreateAsync(
            new EmployeeRequest
            {
                FirstName = "Ada",
                LastName = "Okafor",
                Email = "ada@acme.com",
                Phone = "08012345678",
                JobTitle = "Engineer",
                DepartmentId = departmentId,
                EmploymentType = EmploymentType.FullTime,
                Status = EmployeeStatus.Active,
            })).Employee!.Id;

        Guid adaUserId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.Users.Add(new ApplicationUser
            {
                Id = adaUserId,
                FirstName = "Ada",
                LastName = "Okafor",
                Email = "ada-login@acme.com",
                NormalizedEmail = "ADA-LOGIN@ACME.COM",
                EmailConfirmed = true,
                CreatedAt = Pinned,
            });

            seed.TenantMemberships.Add(new TenantMembership
            {
                Id = Guid.NewGuid(),
                UserId = adaUserId,
                TenantId = _tenantId,
                EmployeeId = employeeId,
                Status = MembershipStatus.Active,
                CreatedAt = Pinned,
            });

            await seed.SaveChangesAsync();
        }

        Assert.NotNull(await Resolve<ISessionIssuer>(provider)
            .IssueAsync(adaUserId, _tenantId, null));

        ITenantClosureService closures = Resolve<ITenantClosureService>(provider);

        await closures.RequestAsync(Ask());
        await closures.ConfirmAsync(Token());

        // Everybody else is out. The month is a wind-down, not business as usual.
        Assert.Null(await Resolve<ISessionIssuer>(provider)
            .IssueAsync(adaUserId, _tenantId, null));

        // The owner is not, because they are the only one who can stop it — and a window
        // to change their mind they cannot reach is not a window.
        Assert.NotNull(await Resolve<ISessionIssuer>(provider)
            .IssueAsync(_ownerUserId, _tenantId, null));

        await Resolve<ITenantClosureService>(provider).CancelAsync();

        // And cancelling lets everybody back in, which suspending the memberships one by
        // one would not: un-suspending them would restore people who really were.
        Assert.NotNull(await Resolve<ISessionIssuer>(provider)
            .IssueAsync(adaUserId, _tenantId, null));
    }

    [SkippableFact]
    public async Task OnTheDayTheCompanyIsGoneFromEveryTableThatHeldIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await FileAsync("tenants/acme/handbook.pdf");

        // Registration alone fills a couple of dozen tables, so there is real data here
        // rather than one row.
        Assert.NotEmpty(await TablesStillHoldingAsync(_tenantId));

        ITenantClosureService closures = Resolve<ITenantClosureService>(provider);

        await closures.RequestAsync(Ask());
        await closures.ConfirmAsync(Token());

        _clock.Advance(TimeSpan.FromDays(TenantClosures.GraceDays + 1));

        await RunJobAsync(provider);

        Assert.Null(await TenantStatusAsync(_tenantId));

        List<string> left = await TablesStillHoldingAsync(_tenantId);

        Assert.True(left.Count == 0, $"Still holding rows: {string.Join(", ", left)}");

        // The objects too. A row with no object is a broken download; an object with no
        // row is a bill nobody can account for.
        Assert.DoesNotContain("tenants/acme/handbook.pdf", _storage.Keys);
    }

    [SkippableFact]
    public async Task NothingIsDeletedBeforeTheDay()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ITenantClosureService closures = Resolve<ITenantClosureService>(provider);

        await closures.RequestAsync(Ask());
        await closures.ConfirmAsync(Token());

        _clock.Advance(TimeSpan.FromDays(TenantClosures.GraceDays - 1));

        await RunJobAsync(provider);

        Assert.Equal(TenantClosures.ClosingStatus, await TenantStatusAsync(_tenantId));
        Assert.Equal(TenantClosureStatus.Scheduled, (await StoredAsync()).Status);
        Assert.NotEmpty(await TablesStillHoldingAsync(_tenantId));
    }

    [SkippableFact]
    public async Task ACancelledClosureIsNeverPurged()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ITenantClosureService closures = Resolve<ITenantClosureService>(provider);

        await closures.RequestAsync(Ask());
        await closures.ConfirmAsync(Token());
        await Resolve<ITenantClosureService>(provider).CancelAsync();

        _clock.Advance(TimeSpan.FromDays(TenantClosures.GraceDays + 10));

        await RunJobAsync(provider);

        // Changing their mind has to still mean something a month later, or the window
        // was never real.
        Assert.Equal("active", await TenantStatusAsync(_tenantId));
        Assert.NotEmpty(await TablesStillHoldingAsync(_tenantId));
    }

    [SkippableFact]
    public async Task ARequestNobodyAnsweredDeletesNothingEverAtAll()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await Resolve<ITenantClosureService>(provider).RequestAsync(Ask());

        _clock.Advance(TimeSpan.FromDays(TenantClosures.GraceDays + 10));

        await RunJobAsync(provider);

        // An unconfirmed request lapses. It never acquires a date, so it can never come
        // due — which is what makes the link, rather than the session, the proof.
        Assert.Equal(TenantClosureStatus.Expired, (await StoredAsync()).Status);
        Assert.NotEqual(TenantClosures.ClosingStatus, await TenantStatusAsync(_tenantId));
        Assert.NotEmpty(await TablesStillHoldingAsync(_tenantId));
    }

    [SkippableFact]
    public async Task OneCompanyClosingLeavesTheOthersAlone()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid other = await RegisterAsync("Beta Industries", "owner@beta.com");

        ITenantClosureService closures = Resolve<ITenantClosureService>(provider);

        await closures.RequestAsync(Ask());
        await closures.ConfirmAsync(Token());

        _clock.Advance(TimeSpan.FromDays(TenantClosures.GraceDays + 1));

        await RunJobAsync(provider);

        Assert.Null(await TenantStatusAsync(_tenantId));
        Assert.Empty(await TablesStillHoldingAsync(_tenantId));

        // The sweep deletes by tenant_id across every table it finds, and getting that
        // wrong would empty the schema for everybody.
        Assert.NotNull(await TenantStatusAsync(other));
        Assert.NotEmpty(await TablesStillHoldingAsync(other));
    }

    private sealed class RecordingEmailSender : IEmailSender
    {
        public List<EmailMessage> Sent { get; } = [];

        public Task SendAsync(EmailMessage message, CancellationToken cancellationToken = default)
        {
            Sent.Add(message);

            return Task.CompletedTask;
        }
    }

    private sealed class FakeStorage : IFileStorage
    {
        public HashSet<string> Keys { get; } = [];

        public Task SaveAsync(
            string key,
            Stream content,
            string contentType,
            CancellationToken cancellationToken = default)
        {
            Keys.Add(key);

            return Task.CompletedTask;
        }

        public Task<Stream?> OpenReadAsync(
            string key, CancellationToken cancellationToken = default) =>
            Task.FromResult<Stream?>(Keys.Contains(key) ? new MemoryStream() : null);

        public Task<string> GetDownloadUrlAsync(
            string key,
            TimeSpan validFor,
            string? downloadFileName = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult($"https://files.test/{key}");

        public Task DeleteAsync(string key, CancellationToken cancellationToken = default)
        {
            Keys.Remove(key);

            return Task.CompletedTask;
        }
    }
}
