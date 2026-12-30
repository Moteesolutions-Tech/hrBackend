using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Employees;
using Motee.Application.Organisation;
using Motee.Application.Recruitment;
using Motee.Domain.Employees;
using Motee.Domain.Organisation;
using Motee.Domain.Recruitment;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// The log of what was said to an applicant.
//
// Two things are pinned harder than the rest. The author comes from the session and never
// from the request — the client carries a display name on its own model, and trusting it
// would mean an audit entry whose author is whatever the sender typed. And a bulk log
// writes one row per applicant, because "sent the rejection to everybody still at
// screening" is one action and logging it one at a time is how it ends up not logged.
[Collection(PostgresCollection.Name)]
public class CandidateCommunicationServiceTests(PostgresFixture fixture)
{
    private static readonly DateOnly Today = new(2026, 6, 16);

    private readonly MovableClock _clock = new(
        new DateTimeOffset(Today.ToDateTime(new TimeOnly(9, 0)), TimeSpan.Zero));

    private Guid _tenantId;
    private Guid _ownerUserId;
    private Guid _departmentId;
    private Guid _managerId;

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
        _ownerUserId = registration.UserId;

        ServiceProvider provider = fixture.BuildProvider(
            services => services.AddSingleton<TimeProvider>(_clock));

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            _ownerUserId.ToString();

        _departmentId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" }))
            .Department!.Id;

        _managerId = (await Resolve<IEmployeeService>(provider).CreateAsync(new EmployeeRequest
        {
            FirstName = "Cara",
            LastName = "Okafor",
            Email = "cara@acme.com",
            Phone = "08012345678",
            JobTitle = "Engineering Manager",
            DepartmentId = _departmentId,
            EmploymentType = EmploymentType.FullTime,
            Status = EmployeeStatus.Active,
        })).Employee!.Id;

        return provider;
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static ICandidateCommunicationService Log(ServiceProvider provider) =>
        Resolve<ICandidateCommunicationService>(provider);

    private async Task<Guid> OpenRoleAsync(ServiceProvider provider)
    {
        IVacancyService vacancies = Resolve<IVacancyService>(provider);

        VacancyResult created = await vacancies.CreateAsync(new VacancyRequest
        {
            PositionTitle = "Senior Engineer",
            DepartmentId = _departmentId,
            HiringManagerId = _managerId,
            EmploymentType = EmploymentType.FullTime,
            Openings = 1,
            JobDescription = "Build and run the platform.",
        });

        Assert.True(created.Succeeded, created.Outcome.ToString());

        VacancyResult published = await vacancies.PublishAsync(created.Vacancy!.Id);

        Assert.True(published.Succeeded, published.Outcome.ToString());

        return published.Vacancy!.Id;
    }

    private static async Task<Guid> ApplyAsync(
        ServiceProvider provider, Guid vacancyId, string first = "Chidi")
    {
        CandidateResult applied = await Resolve<ICandidateService>(provider)
            .CreateAsync(new CandidateRequest
            {
                VacancyId = vacancyId,
                FirstName = first,
                LastName = "Eze",
                Email = $"{first.ToLowerInvariant()}@example.com",
                Phone = "08098765432",
                Source = "linkedin",
            });

        Assert.True(applied.Succeeded, applied.Outcome.ToString());

        return applied.Candidate!.Id;
    }

    private static LogCommunicationRequest Message(
        IReadOnlyList<Guid> candidateIds,
        CommunicationChannel channel = CommunicationChannel.Email,
        string? subject = "An update",
        string body = "We are holding the role until July.",
        DateOnly? saidOn = null) => new()
        {
            CandidateIds = candidateIds,
            Channel = channel,
            Subject = subject,
            Body = body,
            SaidOn = saidOn,
        };

    // ── writing one ─────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task AMessageIsLoggedAndReadBack()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid chidi = await ApplyAsync(provider, await OpenRoleAsync(provider));

        CommunicationResult logged = await Log(provider).LogAsync(Message([chidi]));

        Assert.True(logged.Succeeded, logged.Refusal.ToString());

        CandidateCommunicationDto written = Assert.Single(logged.Logged);

        Assert.Equal(chidi, written.CandidateId);
        Assert.Equal(CommunicationChannel.Email, written.Channel);
        Assert.Equal("An update", written.Subject);
        Assert.Equal("We are holding the role until July.", written.Body);

        // Defaulted to the company's own today, because logging a call as you finish it
        // is the common case and asking for the date again is friction.
        Assert.Equal(Today, written.SaidOn);

        CandidateCommunicationDto read =
            Assert.Single(await Log(provider).ForCandidateAsync(chidi));

        Assert.Equal(written.Id, read.Id);
    }

    // The author is the one field in an audit record that has to be beyond the author's
    // reach, so it is resolved from the account rather than copied from the request.
    [SkippableFact]
    public async Task TheAuthorComesFromTheSession()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid chidi = await ApplyAsync(provider, await OpenRoleAsync(provider));

        await Log(provider).LogAsync(Message([chidi]));

        CandidateCommunicationDto read =
            Assert.Single(await Log(provider).ForCandidateAsync(chidi));

        Assert.Equal("Ada Okafor", read.By);

        await using MoteeDbContext check = fixture.CreateContext(_tenantId);

        CandidateCommunication row = await check.CandidateCommunications
            .AsNoTracking()
            .FirstAsync(entry => entry.CandidateId == chidi);

        Assert.Equal(_ownerUserId, row.LoggedByUserId);
    }

    [SkippableTheory]
    [InlineData(CommunicationChannel.Email)]
    [InlineData(CommunicationChannel.Phone)]
    [InlineData(CommunicationChannel.Note)]
    public async Task EveryChannelRoundTrips(CommunicationChannel channel)
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid chidi = await ApplyAsync(provider, await OpenRoleAsync(provider));

        await Log(provider).LogAsync(Message([chidi], channel));

        Assert.Equal(
            channel,
            Assert.Single(await Log(provider).ForCandidateAsync(chidi)).Channel);
    }

    // A phone call has no subject, and the client's own form marks it optional.
    [SkippableFact]
    public async Task ACallWithNoSubjectIsFine()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid chidi = await ApplyAsync(provider, await OpenRoleAsync(provider));

        CommunicationResult logged = await Log(provider).LogAsync(
            Message([chidi], CommunicationChannel.Phone, subject: null));

        Assert.True(logged.Succeeded, logged.Refusal.ToString());
        Assert.Null(Assert.Single(logged.Logged).Subject);
    }

    // Writing up Friday's calls on Monday is the normal case.
    [SkippableFact]
    public async Task BackdatingIsAllowed()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid chidi = await ApplyAsync(provider, await OpenRoleAsync(provider));

        CommunicationResult logged = await Log(provider).LogAsync(
            Message([chidi], saidOn: Today.AddDays(-3)));

        Assert.True(logged.Succeeded, logged.Refusal.ToString());
        Assert.Equal(Today.AddDays(-3), Assert.Single(logged.Logged).SaidOn);
    }

    [SkippableFact]
    public async Task AFutureDateIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid chidi = await ApplyAsync(provider, await OpenRoleAsync(provider));

        Assert.Equal(
            CommunicationRefusal.SaidOnInTheFuture,
            (await Log(provider).LogAsync(Message([chidi], saidOn: Today.AddDays(1)))).Refusal);
    }

    [SkippableFact]
    public async Task AnEmptyMessageIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid chidi = await ApplyAsync(provider, await OpenRoleAsync(provider));

        Assert.Equal(
            CommunicationRefusal.BodyRequired,
            (await Log(provider).LogAsync(Message([chidi], body: "   "))).Refusal);
    }

    [SkippableFact]
    public async Task AnApplicantWhoIsNotHereIsRefusedAndNamed()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid stranger = Guid.NewGuid();

        CommunicationResult logged = await Log(provider).LogAsync(Message([stranger]));

        Assert.Equal(CommunicationRefusal.CandidateNotFound, logged.Refusal);
        Assert.Equal(stranger, logged.CandidateId);
    }

    // Nothing is written when one of the list is unknown, so a bulk log is all or
    // nothing rather than partly done.
    [SkippableFact]
    public async Task OneUnknownApplicantWritesNothingAtAll()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await OpenRoleAsync(provider);
        Guid chidi = await ApplyAsync(provider, vacancyId);

        CommunicationResult logged = await Log(provider).LogAsync(
            Message([chidi, Guid.NewGuid()]));

        Assert.Equal(CommunicationRefusal.CandidateNotFound, logged.Refusal);
        Assert.Empty(await Log(provider).ForCandidateAsync(chidi));
    }

    [SkippableFact]
    public async Task LoggingAgainstNobodyIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            CommunicationRefusal.TooManyCandidates,
            (await Log(provider).LogAsync(Message([]))).Refusal);
    }

    // ── the bulk case ───────────────────────────────────────────────────────

    [SkippableFact]
    public async Task OneMessageAgainstSeveralApplicantsWritesOneRowEach()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await OpenRoleAsync(provider);
        Guid chidi = await ApplyAsync(provider, vacancyId);
        Guid dupe = await ApplyAsync(provider, vacancyId, "Dupe");
        Guid femi = await ApplyAsync(provider, vacancyId, "Femi");

        CommunicationResult logged = await Log(provider).LogAsync(
            Message([chidi, dupe, femi], body: "Thank you for applying. We will not progress."));

        Assert.True(logged.Succeeded, logged.Refusal.ToString());
        Assert.Equal(3, logged.Logged.Count);

        // Each thread holds its own copy, so a candidate's record is complete on its own
        // rather than needing the batch reconstructed.
        foreach (Guid candidateId in new[] { chidi, dupe, femi })
        {
            CandidateCommunicationDto theirs =
                Assert.Single(await Log(provider).ForCandidateAsync(candidateId));

            Assert.Equal("Thank you for applying. We will not progress.", theirs.Body);
            Assert.Equal(candidateId, theirs.CandidateId);
        }
    }

    [SkippableFact]
    public async Task ARepeatedApplicantIsLoggedOnce()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid chidi = await ApplyAsync(provider, await OpenRoleAsync(provider));

        CommunicationResult logged = await Log(provider).LogAsync(
            Message([chidi, chidi, chidi]));

        Assert.True(logged.Succeeded, logged.Refusal.ToString());
        Assert.Single(logged.Logged);
        Assert.Single(await Log(provider).ForCandidateAsync(chidi));
    }

    // ── the thread ──────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task TheThreadComesBackNewestFirst()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid chidi = await ApplyAsync(provider, await OpenRoleAsync(provider));

        await Log(provider).LogAsync(Message([chidi], body: "First", saidOn: Today.AddDays(-10)));
        await Log(provider).LogAsync(Message([chidi], body: "Third", saidOn: Today));
        await Log(provider).LogAsync(Message([chidi], body: "Second", saidOn: Today.AddDays(-5)));

        IReadOnlyList<CandidateCommunicationDto> thread =
            await Log(provider).ForCandidateAsync(chidi);

        Assert.Equal<IEnumerable<string>>(
            ["Third", "Second", "First"], [.. thread.Select(entry => entry.Body)]);
    }

    // Two logged on the same day fall back to when they were written, so same-day
    // entries do not come back in an arbitrary order.
    [SkippableFact]
    public async Task SameDayEntriesAreOrderedByWhenTheyWereLogged()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid chidi = await ApplyAsync(provider, await OpenRoleAsync(provider));

        await Log(provider).LogAsync(Message([chidi], body: "Morning"));

        _clock.Advance(TimeSpan.FromHours(4));

        await Log(provider).LogAsync(Message([chidi], body: "Afternoon"));

        IReadOnlyList<CandidateCommunicationDto> thread =
            await Log(provider).ForCandidateAsync(chidi);

        Assert.Equal<IEnumerable<string>>(
            ["Afternoon", "Morning"], [.. thread.Select(entry => entry.Body)]);
    }

    [SkippableFact]
    public async Task OneApplicantsThreadIsNotAnothers()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await OpenRoleAsync(provider);
        Guid chidi = await ApplyAsync(provider, vacancyId);
        Guid dupe = await ApplyAsync(provider, vacancyId, "Dupe");

        await Log(provider).LogAsync(Message([chidi], body: "For Chidi"));

        Assert.Equal("For Chidi", Assert.Single(await Log(provider).ForCandidateAsync(chidi)).Body);
        Assert.Empty(await Log(provider).ForCandidateAsync(dupe));
    }

    [SkippableFact]
    public async Task AnApplicantWithNothingLoggedHasAnEmptyThread()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid chidi = await ApplyAsync(provider, await OpenRoleAsync(provider));

        Assert.Empty(await Log(provider).ForCandidateAsync(chidi));
    }

    // ── cleanup and isolation ───────────────────────────────────────────────

    // Cascades from the candidate, which itself cascades from the vacancy. A record of
    // what was said has no meaning without the applicant it was said to.
    [SkippableFact]
    public async Task DeletingTheVacancyTakesTheLogWithIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await OpenRoleAsync(provider);
        Guid chidi = await ApplyAsync(provider, vacancyId);

        await Log(provider).LogAsync(Message([chidi]));

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            Vacancy role = await seed.Vacancies.FirstAsync(row => row.Id == vacancyId);

            seed.Vacancies.Remove(role);

            await seed.SaveChangesAsync();
        }

        await using MoteeDbContext check = fixture.CreateContext(_tenantId);

        Assert.Equal(0, await check.CandidateCommunications.CountAsync());
    }

    [SkippableFact]
    public async Task AnotherCompanySeesNoneOfIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid chidi = await ApplyAsync(provider, await OpenRoleAsync(provider));

        await Log(provider).LogAsync(Message([chidi]));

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

        // Not merely empty — the applicant is not theirs either, so logging against them
        // is refused rather than silently writing a row into the wrong company.
        Assert.Empty(await Log(provider).ForCandidateAsync(chidi));

        Assert.Equal(
            CommunicationRefusal.CandidateNotFound,
            (await Log(provider).LogAsync(Message([chidi]))).Refusal);
    }
}
