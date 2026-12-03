using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Employees;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Domain.Onboarding;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// Qualifications, background checks, preferences, guarantors and the timeline.
//
// Two things here matter more than the CRUD. The reach rule, because every one of these
// routes is on a module SelfServicePolicy hands to every signed-in employee at Self
// scope — so the permission check admits the whole company and the service has to
// narrow. And the derived expiry, because a background check that was Cleared in March
// and lapsed in June still reads green if the status is taken from the row: a
// compliance screen telling somebody they are covered when they are not.
[Collection(PostgresCollection.Name)]
public class EmployeeProfileRecordTests(PostgresFixture fixture)
{
    private static readonly DateOnly Today = new(2026, 6, 30);

    private readonly MovableClock _clock = new(
        new DateTimeOffset(Today.ToDateTime(new TimeOnly(8, 0)), TimeSpan.Zero));

    private Guid _tenantId;
    private Guid _employeeId;
    private Guid _colleagueId;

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
            CountryCode = "GB",
        });

        Assert.True(registration.Succeeded, string.Join("; ", registration.Errors));

        _tenantId = registration.TenantId;

        ServiceProvider provider = fixture.BuildProvider(
            services => services.AddSingleton<TimeProvider>(_clock));

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            _employeeId = Guid.NewGuid();
            _colleagueId = Guid.NewGuid();

            seed.Employees.Add(new Employee
            {
                Id = _employeeId,
                TenantId = _tenantId,
                FirstName = "Ben",
                LastName = "Adeyemi",
                Email = "ben@acme.com",
                JobTitle = "Engineer",
                Status = EmployeeStatus.Active,
                StartDate = new DateOnly(2020, 4, 1),
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });

            seed.Employees.Add(new Employee
            {
                Id = _colleagueId,
                TenantId = _tenantId,
                FirstName = "Chidi",
                LastName = "Nwosu",
                Email = "chidi@acme.com",
                Status = EmployeeStatus.Active,
                StartDate = new DateOnly(2021, 6, 1),
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });

            await seed.SaveChangesAsync();
        }

        return provider;
    }

    private static IEmployeeProfileRecordService Records(ServiceProvider provider) =>
        provider.CreateScope().ServiceProvider
            .GetRequiredService<IEmployeeProfileRecordService>();

    private static QualificationRequest Degree(
        string title = "BSc Computer Science",
        string? institution = "University of Lagos",
        string? awardedOn = "2012-07-01",
        string? expiresOn = null,
        QualificationVerification verification = QualificationVerification.SelfDeclared) => new()
        {
            Kind = QualificationKind.Degree,
            Title = title,
            Institution = institution,
            FieldOfStudy = "Computer Science",
            Grade = "2:1",
            AwardedOn = awardedOn is null ? null : DateOnly.Parse(awardedOn),
            ExpiresOn = expiresOn is null ? null : DateOnly.Parse(expiresOn),
            Verification = verification,
        };

    private static BackgroundCheckRequest Check(
        BackgroundCheckKind kind = BackgroundCheckKind.DbsEnhanced,
        string? issuedOn = "2024-01-15",
        string? expiresOn = null,
        BackgroundCheckStatus status = BackgroundCheckStatus.Cleared) => new()
        {
            Kind = kind,
            Reference = "DBS-001234",
            Provider = "Disclosure and Barring Service",
            IssuedOn = issuedOn is null ? null : DateOnly.Parse(issuedOn),
            ExpiresOn = expiresOn is null ? null : DateOnly.Parse(expiresOn),
            Status = status,
        };

    // ── qualifications ──────────────────────────────────────────────────────

    [SkippableFact]
    public async Task AQualificationIsStoredAndReadBack()
    {
        ServiceProvider provider = await ArrangeAsync();

        ProfileRecordResult<QualificationDto> added =
            await Records(provider).SaveQualificationAsync(
                Viewer.Everything, _employeeId, null, Degree());

        Assert.True(added.Succeeded, added.Outcome.ToString());

        IReadOnlyList<QualificationDto>? held =
            await Records(provider).QualificationsAsync(Viewer.Everything, _employeeId);

        QualificationDto row = Assert.Single(held!);

        Assert.Equal("BSc Computer Science", row.Title);
        Assert.Equal("University of Lagos", row.Institution);
        Assert.Equal(QualificationVerification.SelfDeclared, row.Verification);
        Assert.False(row.Expired);
    }

    [SkippableFact]
    public async Task AQualificationWithoutATitleIsRefused()
    {
        ServiceProvider provider = await ArrangeAsync();

        ProfileRecordResult<QualificationDto> added =
            await Records(provider).SaveQualificationAsync(
                Viewer.Everything, _employeeId, null, Degree(title: "   "));

        Assert.Equal(ProfileRecordOutcome.TitleRequired, added.Outcome);
    }

    // An expiry before the award describes nothing real.
    [SkippableFact]
    public async Task AnExpiryBeforeTheAwardIsRefused()
    {
        ServiceProvider provider = await ArrangeAsync();

        ProfileRecordResult<QualificationDto> added =
            await Records(provider).SaveQualificationAsync(
                Viewer.Everything,
                _employeeId,
                null,
                Degree(awardedOn: "2020-01-01", expiresOn: "2019-01-01"));

        Assert.Equal(ProfileRecordOutcome.DatesOutOfOrder, added.Outcome);
    }

    // A membership that lapsed last year reads as expired. Nothing goes back and
    // rewrites the row, so this has to be derived.
    [SkippableFact]
    public async Task ALapsedQualificationReadsAsExpired()
    {
        ServiceProvider provider = await ArrangeAsync();

        await Records(provider).SaveQualificationAsync(
            Viewer.Everything,
            _employeeId,
            null,
            Degree(
                title: "Chartered Engineer",
                awardedOn: "2018-01-01",
                expiresOn: "2026-01-01"));

        QualificationDto row = Assert.Single(
            (await Records(provider).QualificationsAsync(Viewer.Everything, _employeeId))!);

        Assert.True(row.Expired);
        Assert.False(row.ExpiringSoon);
    }

    [SkippableFact]
    public async Task AQualificationLapsingInsideTheQuarterExpiresSoon()
    {
        ServiceProvider provider = await ArrangeAsync();

        await Records(provider).SaveQualificationAsync(
            Viewer.Everything,
            _employeeId,
            null,
            Degree(awardedOn: "2018-01-01", expiresOn: "2026-08-01"));

        QualificationDto row = Assert.Single(
            (await Records(provider).QualificationsAsync(Viewer.Everything, _employeeId))!);

        Assert.False(row.Expired);
        Assert.True(row.ExpiringSoon);
    }

    [SkippableFact]
    public async Task AQualificationIsEditedInPlace()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid id = (await Records(provider).SaveQualificationAsync(
            Viewer.Everything, _employeeId, null, Degree())).Record!.Id;

        ProfileRecordResult<QualificationDto> updated =
            await Records(provider).SaveQualificationAsync(
                Viewer.Everything,
                _employeeId,
                id,
                Degree(verification: QualificationVerification.Verified));

        Assert.True(updated.Succeeded, updated.Outcome.ToString());
        Assert.Equal(QualificationVerification.Verified, updated.Record!.Verification);

        // Edited, not added.
        Assert.Single(
            (await Records(provider).QualificationsAsync(Viewer.Everything, _employeeId))!);
    }

    // An id arriving under the wrong employee is a bug in the caller. Refused rather
    // than moved: quietly reassigning somebody's degree is worse than failing.
    [SkippableFact]
    public async Task ARecordCannotBeEditedUnderAnotherEmployee()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid id = (await Records(provider).SaveQualificationAsync(
            Viewer.Everything, _employeeId, null, Degree())).Record!.Id;

        ProfileRecordResult<QualificationDto> wrong =
            await Records(provider).SaveQualificationAsync(
                Viewer.Everything, _colleagueId, id, Degree());

        Assert.Equal(ProfileRecordOutcome.WrongEmployee, wrong.Outcome);
    }

    [SkippableFact]
    public async Task AQualificationIsRemoved()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid id = (await Records(provider).SaveQualificationAsync(
            Viewer.Everything, _employeeId, null, Degree())).Record!.Id;

        Assert.Equal(
            ProfileRecordOutcome.Succeeded,
            await Records(provider).RemoveQualificationAsync(Viewer.Everything, _employeeId, id));

        Assert.Empty(
            (await Records(provider).QualificationsAsync(Viewer.Everything, _employeeId))!);
    }

    // ── background checks ───────────────────────────────────────────────────

    // The case the derived status exists for: cleared, then lapsed, and nothing in the
    // product went back to say so.
    [SkippableFact]
    public async Task AClearedCheckPastItsExpiryReadsAsExpired()
    {
        ServiceProvider provider = await ArrangeAsync();

        await Records(provider).SaveBackgroundCheckAsync(
            Viewer.Everything,
            _employeeId,
            null,
            Check(issuedOn: "2024-01-15", expiresOn: "2026-03-01"));

        BackgroundCheckDto row = Assert.Single(
            (await Records(provider).BackgroundChecksAsync(Viewer.Everything, _employeeId))!);

        Assert.Equal(BackgroundCheckStatus.Expired, row.Status);

        // And what was actually written is still available, so an edit form does not
        // silently turn Cleared into Expired the moment somebody saves it.
        Assert.Equal(BackgroundCheckStatus.Cleared, row.StoredStatus);
    }

    [SkippableFact]
    public async Task ACheckStillInDateReadsAsCleared()
    {
        ServiceProvider provider = await ArrangeAsync();

        await Records(provider).SaveBackgroundCheckAsync(
            Viewer.Everything, _employeeId, null, Check(expiresOn: "2027-01-01"));

        BackgroundCheckDto row = Assert.Single(
            (await Records(provider).BackgroundChecksAsync(Viewer.Everything, _employeeId))!);

        Assert.Equal(BackgroundCheckStatus.Cleared, row.Status);
    }

    // A check still in progress has not expired, it is late — a different problem with
    // a different owner, and calling it Expired hides that nobody has chased it.
    [SkippableFact]
    public async Task AnUnconcludedCheckPastItsDateIsNotExpired()
    {
        ServiceProvider provider = await ArrangeAsync();

        await Records(provider).SaveBackgroundCheckAsync(
            Viewer.Everything,
            _employeeId,
            null,
            Check(expiresOn: "2026-03-01", status: BackgroundCheckStatus.InProgress));

        BackgroundCheckDto row = Assert.Single(
            (await Records(provider).BackgroundChecksAsync(Viewer.Everything, _employeeId))!);

        Assert.Equal(BackgroundCheckStatus.InProgress, row.Status);
    }

    [SkippableFact]
    public async Task ABackgroundCheckIsEditedAndRemoved()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid id = (await Records(provider).SaveBackgroundCheckAsync(
            Viewer.Everything, _employeeId, null, Check())).Record!.Id;

        ProfileRecordResult<BackgroundCheckDto> updated =
            await Records(provider).SaveBackgroundCheckAsync(
                Viewer.Everything,
                _employeeId,
                id,
                Check(status: BackgroundCheckStatus.Flagged));

        Assert.True(updated.Succeeded, updated.Outcome.ToString());
        Assert.Equal(BackgroundCheckStatus.Flagged, updated.Record!.Status);

        Assert.Equal(
            ProfileRecordOutcome.Succeeded,
            await Records(provider).RemoveBackgroundCheckAsync(
                Viewer.Everything, _employeeId, id));

        Assert.Empty(
            (await Records(provider).BackgroundChecksAsync(Viewer.Everything, _employeeId))!);
    }

    // ── preferences ─────────────────────────────────────────────────────────

    // Defaults rather than nothing for somebody who has never opened the screen. An
    // empty response would render the form blank instead of showing what applies.
    [SkippableFact]
    public async Task PreferencesNobodyHasSetComeBackAsDefaults()
    {
        ServiceProvider provider = await ArrangeAsync();

        PreferencesDto? held =
            await Records(provider).PreferencesAsync(Viewer.Everything, _employeeId);

        Assert.NotNull(held);
        Assert.False(held.Saved);
        Assert.True(held.EmailNotifications);

        // Opt-in rather than opt-out: having a birthday read out to the company is a
        // preference, and defaulting it on publishes something nobody agreed to.
        Assert.False(held.ShareBirthday);
    }

    [SkippableFact]
    public async Task PreferencesAreSavedAndReadBack()
    {
        ServiceProvider provider = await ArrangeAsync();

        ProfileRecordResult<PreferencesDto> saved =
            await Records(provider).SavePreferencesAsync(
                Viewer.Everything,
                _employeeId,
                new PreferencesRequest
                {
                    Language = "en-NG",
                    TimeZoneId = "Africa/Lagos",
                    SmsNotifications = true,
                    ShareBirthday = true,
                    Pronouns = "they/them",
                    DietaryRequirements = "Vegetarian",
                });

        Assert.True(saved.Succeeded, saved.Outcome.ToString());

        PreferencesDto? held =
            await Records(provider).PreferencesAsync(Viewer.Everything, _employeeId);

        Assert.True(held!.Saved);
        Assert.Equal("en-NG", held.Language);
        Assert.Equal("they/them", held.Pronouns);
        Assert.True(held.ShareBirthday);
    }

    // Saved twice is one row, not two: "what language does Ada read in" cannot have two
    // answers.
    [SkippableFact]
    public async Task SavingPreferencesTwiceKeepsOneRow()
    {
        ServiceProvider provider = await ArrangeAsync();

        await Records(provider).SavePreferencesAsync(
            Viewer.Everything, _employeeId, new PreferencesRequest { Language = "en-GB" });

        await Records(provider).SavePreferencesAsync(
            Viewer.Everything, _employeeId, new PreferencesRequest { Language = "en-NG" });

        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        Assert.Equal(
            1,
            await read.EmployeePreferences.CountAsync(row => row.EmployeeId == _employeeId));

        Assert.Equal(
            "en-NG",
            (await Records(provider).PreferencesAsync(Viewer.Everything, _employeeId))!.Language);
    }

    // ── guarantors ──────────────────────────────────────────────────────────

    // Written against the employee, so somebody imported from a spreadsheet can have
    // guarantors at all. They hung off an onboarding record alone, which meant they
    // could be read for anybody onboarded here and written for nobody.
    [SkippableFact]
    public async Task GuarantorsAreSavedAgainstTheEmployee()
    {
        ServiceProvider provider = await ArrangeAsync();

        ProfileRecordResult<IReadOnlyList<GuarantorRecordDto>> saved =
            await Records(provider).SaveGuarantorsAsync(
                Viewer.Everything,
                _employeeId,
                [
                    Guarantor(1, "Mrs Folake Adeyemi", "Mother"),
                    Guarantor(2, "Dr Tunde Bello", "Former lecturer"),
                ]);

        Assert.True(saved.Succeeded, saved.Outcome.ToString());
        Assert.Equal(2, saved.Record!.Count);
        Assert.Equal("Mrs Folake Adeyemi", saved.Record[0].Name);

        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        List<Guarantor> rows = await read.Guarantors
            .Where(row => row.EmployeeId == _employeeId)
            .ToListAsync();

        Assert.Equal(2, rows.Count);
        Assert.All(rows, row => Assert.Null(row.OnboardingRecordId));
    }

    // Replaced wholesale: there are at most two and a partial update is how a
    // guarantor's name comes to sit against somebody else's passport.
    [SkippableFact]
    public async Task SavingGuarantorsReplacesTheWholeSet()
    {
        ServiceProvider provider = await ArrangeAsync();

        await Records(provider).SaveGuarantorsAsync(
            Viewer.Everything,
            _employeeId,
            [Guarantor(1, "Mrs Folake Adeyemi", "Mother"), Guarantor(2, "Dr Tunde Bello", "Tutor")]);

        ProfileRecordResult<IReadOnlyList<GuarantorRecordDto>> replaced =
            await Records(provider).SaveGuarantorsAsync(
                Viewer.Everything, _employeeId, [Guarantor(1, "Mr Segun Okoro", "Pastor")]);

        Assert.True(replaced.Succeeded, replaced.Outcome.ToString());
        Assert.Equal("Mr Segun Okoro", Assert.Single(replaced.Record!).Name);

        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        Assert.Equal(
            1, await read.Guarantors.CountAsync(row => row.EmployeeId == _employeeId));
    }

    [SkippableFact]
    public async Task MoreThanTwoGuarantorsIsRefused()
    {
        ServiceProvider provider = await ArrangeAsync();

        ProfileRecordResult<IReadOnlyList<GuarantorRecordDto>> saved =
            await Records(provider).SaveGuarantorsAsync(
                Viewer.Everything,
                _employeeId,
                [
                    Guarantor(1, "One", "Mother"),
                    Guarantor(2, "Two", "Tutor"),
                    Guarantor(3, "Three", "Pastor"),
                ]);

        Assert.Equal(ProfileRecordOutcome.TooManyGuarantors, saved.Outcome);
    }

    // Two at the same position would leave their ID documents matched to the wrong
    // people, which is the one thing the position exists to prevent.
    [SkippableFact]
    public async Task TwoGuarantorsAtTheSamePositionAreRefused()
    {
        ServiceProvider provider = await ArrangeAsync();

        ProfileRecordResult<IReadOnlyList<GuarantorRecordDto>> saved =
            await Records(provider).SaveGuarantorsAsync(
                Viewer.Everything,
                _employeeId,
                [Guarantor(1, "One", "Mother"), Guarantor(1, "Two", "Tutor")]);

        Assert.Equal(ProfileRecordOutcome.DuplicatePosition, saved.Outcome);
    }

    [SkippableFact]
    public async Task AGuarantorWithoutANameIsRefused()
    {
        ServiceProvider provider = await ArrangeAsync();

        ProfileRecordResult<IReadOnlyList<GuarantorRecordDto>> saved =
            await Records(provider).SaveGuarantorsAsync(
                Viewer.Everything, _employeeId, [Guarantor(1, "  ", "Mother")]);

        Assert.Equal(ProfileRecordOutcome.GuarantorNameRequired, saved.Outcome);
    }

    private static GuarantorRecordRequest Guarantor(
        int position,
        string name,
        string relationship) => new()
        {
            Position = position,
            Name = name,
            Relationship = relationship,
            Phone = "+234 801 234 5678",
        };

    // ── timeline ────────────────────────────────────────────────────────────

    // Composed from records that already exist rather than stored, so a corrected date
    // corrects the history rather than leaving a second copy of it behind.
    [SkippableFact]
    public async Task TheTimelineIsComposedFromTheRecordsThatExist()
    {
        ServiceProvider provider = await ArrangeAsync();

        await Records(provider).SaveQualificationAsync(
            Viewer.Everything, _employeeId, null, Degree(awardedOn: "2012-07-01"));

        await Records(provider).SaveBackgroundCheckAsync(
            Viewer.Everything, _employeeId, null, Check(issuedOn: "2024-01-15"));

        IReadOnlyList<TimelineEntryDto>? timeline =
            await Records(provider).TimelineAsync(Viewer.Everything, _employeeId);

        Assert.NotNull(timeline);

        // Joined 2020, degree 2012, DBS 2024 — newest first, which is how anybody reads
        // a history.
        Assert.Equal(TimelineEventKind.BackgroundCheck, timeline[0].Kind);
        Assert.Equal(new DateOnly(2024, 1, 15), timeline[0].On);
        Assert.Equal(TimelineEventKind.Joined, timeline[1].Kind);
        Assert.Equal(TimelineEventKind.Qualification, timeline[2].Kind);
    }

    // ── reach ───────────────────────────────────────────────────────────────

    // Every one of these routes sits on a module every signed-in employee holds at Self
    // scope, so the permission check admits the whole company. This is the narrowing.
    [SkippableFact]
    public async Task AnEmployeeCannotReadAColleaguesRecords()
    {
        ServiceProvider provider = await ArrangeAsync();

        await Records(provider).SaveQualificationAsync(
            Viewer.Everything, _colleagueId, null, Degree());

        Viewer them = Viewer.Themselves(_employeeId);

        Assert.Null(await Records(provider).QualificationsAsync(them, _colleagueId));
        Assert.Null(await Records(provider).BackgroundChecksAsync(them, _colleagueId));
        Assert.Null(await Records(provider).PreferencesAsync(them, _colleagueId));
        Assert.Null(await Records(provider).TimelineAsync(them, _colleagueId));
    }

    [SkippableFact]
    public async Task AnEmployeeCannotWriteToAColleaguesRecords()
    {
        ServiceProvider provider = await ArrangeAsync();

        Viewer them = Viewer.Themselves(_employeeId);

        Assert.Equal(
            ProfileRecordOutcome.NotFound,
            (await Records(provider).SaveQualificationAsync(
                them, _colleagueId, null, Degree())).Outcome);

        Assert.Equal(
            ProfileRecordOutcome.NotFound,
            (await Records(provider).SaveBackgroundCheckAsync(
                them, _colleagueId, null, Check())).Outcome);

        Assert.Equal(
            ProfileRecordOutcome.NotFound,
            (await Records(provider).SavePreferencesAsync(
                them, _colleagueId, new PreferencesRequest())).Outcome);

        Assert.Equal(
            ProfileRecordOutcome.NotFound,
            (await Records(provider).SaveGuarantorsAsync(
                them, _colleagueId, [Guarantor(1, "One", "Mother")])).Outcome);
    }

    [SkippableFact]
    public async Task AnEmployeeCanReadAndWriteTheirOwnRecords()
    {
        ServiceProvider provider = await ArrangeAsync();

        Viewer them = Viewer.Themselves(_employeeId);

        Assert.True(
            (await Records(provider).SaveQualificationAsync(them, _employeeId, null, Degree()))
                .Succeeded);

        Assert.Single((await Records(provider).QualificationsAsync(them, _employeeId))!);
        Assert.NotNull(await Records(provider).PreferencesAsync(them, _employeeId));
    }

    // An employee who does not exist answers the same way as one out of reach.
    [SkippableFact]
    public async Task AnUnknownEmployeeIsNotFound()
    {
        ServiceProvider provider = await ArrangeAsync();

        Assert.Null(
            await Records(provider).QualificationsAsync(Viewer.Everything, Guid.NewGuid()));

        Assert.Null(await Records(provider).TimelineAsync(Viewer.Everything, Guid.NewGuid()));
    }
}
