using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Employees;
using Motee.Application.Organisation;
using Motee.Application.Recruitment;
using Motee.Domain.Employees;
using Motee.Domain.Organisation;
using Motee.Domain.Recruitment;
using Motee.Infrastructure.Identity;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// Posting sites, saved filters, scheduled publishing and auto-closing, and the log of
// what was said to an applicant.
//
// Two rules carry most of the weight here. A scheduled publish goes through the ordinary
// publish path, so it refuses exactly what pressing the button refuses — otherwise
// setting a date would be a way to put an unapproved, unreadable role in front of
// applicants. And a saved filter is checked against the form only when it is actually
// being changed, because the builder posts the whole vacancy on every save and
// re-checking an untouched list would let one stale filter block an unrelated edit.
[Collection(PostgresCollection.Name)]
public class VacancyPostingServiceTests(PostgresFixture fixture)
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

    private static IVacancyService Vacancies(ServiceProvider provider) =>
        Resolve<IVacancyService>(provider);

    private static IVacancyScheduleRunner Runner(ServiceProvider provider) =>
        Resolve<IVacancyScheduleRunner>(provider);

    private static ApplicationFormField Question(string id, string label = "Your degree") =>
        new() { Id = id, Label = label };

    private static VacancyFilterConstraint Filter(
        string name = "First class",
        string fieldId = "degree",
        string id = "F1") =>
        new()
        {
            Id = id,
            Name = name,
            Conditions = [new FilterCondition { FieldId = fieldId, Value = "First" }],
        };

    private VacancyRequest Role(
        IReadOnlyList<string>? boards = null,
        IReadOnlyList<VacancyFilterConstraint>? filters = null,
        IReadOnlyList<ApplicationFormField>? form = null,
        DateOnly? scheduledPublishAt = null,
        bool clearSchedule = false,
        DateOnly? expiryDate = null,
        bool? autoClose = null,
        string? jobDescription = "Build and run the platform.",
        Guid? hiringManagerId = null,
        bool withManager = true) => new()
        {
            PositionTitle = "Senior Engineer",
            DepartmentId = _departmentId,
            HiringManagerId = hiringManagerId ?? (withManager ? _managerId : null),
            EmploymentType = EmploymentType.FullTime,
            Location = "Lagos",
            Openings = 1,
            JobDescription = jobDescription,
            RequiredSkills = ["C#"],
            PostingPlatforms = boards,
            FilterConstraints = filters,
            ApplicationForm = form,
            ScheduledPublishAt = scheduledPublishAt,
            ClearScheduledPublish = clearSchedule,
            ExpiryDate = expiryDate,
            AutoCloseOnExpiry = autoClose,
        };

    private static async Task<Guid> CreateAsync(
        ServiceProvider provider, VacancyRequest request)
    {
        VacancyResult created = await Vacancies(provider).CreateAsync(request);

        Assert.True(
            created.Succeeded, $"{created.Outcome} / {created.PostingRefusal}");

        return created.Vacancy!.Id;
    }

    private async Task<Vacancy> RowAsync(Guid vacancyId)
    {
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        return await read.Vacancies.AsNoTracking().FirstAsync(row => row.Id == vacancyId);
    }

    // ── posting sites ───────────────────────────────────────────────────────

    [SkippableFact]
    public async Task PostingSitesRoundTrip()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await CreateAsync(
            provider, Role(boards: ["linkedin", "jobberman", "careers_page"]));

        VacancyDto? read = await Vacancies(provider).GetAsync(id);

        Assert.Equal<IEnumerable<string>>(
            ["linkedin", "jobberman", "careers_page"], read!.PostingPlatforms);
    }

    // Held opaquely on purpose: every company's set of boards differs, and validating
    // against a list here would make each new board a backend release.
    [SkippableFact]
    public async Task ABoardTheBackendHasNeverHeardOfIsStored()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await CreateAsync(provider, Role(boards: ["some_new_nigerian_board"]));

        Assert.Equal(
            "some_new_nigerian_board",
            Assert.Single((await Vacancies(provider).GetAsync(id))!.PostingPlatforms));
    }

    [SkippableFact]
    public async Task TooManyBoardsIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        VacancyResult created = await Vacancies(provider).CreateAsync(Role(
            boards: [.. Enumerable.Range(0, VacancyPostings.MostPostingSites + 1)
                .Select(index => $"board-{index}")]));

        Assert.Equal(VacancyOutcome.PostingRefused, created.Outcome);
        Assert.Equal(VacancyPostingRefusal.TooManyPostingSites, created.PostingRefusal);
    }

    // Left alone when the request does not mention them, like the advert and the form:
    // the builder and the advert editor are different screens, and a save from one must
    // not blank the other's work.
    [SkippableFact]
    public async Task AnEditThatDoesNotMentionBoardsLeavesThemAlone()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await CreateAsync(provider, Role(boards: ["linkedin"]));

        await Vacancies(provider).UpdateAsync(id, Role() with { PositionTitle = "Staff Engineer" });

        VacancyDto? read = await Vacancies(provider).GetAsync(id);

        Assert.Equal("linkedin", Assert.Single(read!.PostingPlatforms));
        Assert.Equal("Staff Engineer", read.PositionTitle);
    }

    // An empty list is how HR takes a role off every board, which is a different thing
    // from not mentioning them.
    [SkippableFact]
    public async Task AnEmptyListClearsTheBoards()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await CreateAsync(provider, Role(boards: ["linkedin"]));

        await Vacancies(provider).UpdateAsync(id, Role(boards: []));

        Assert.Empty((await Vacancies(provider).GetAsync(id))!.PostingPlatforms);
    }

    // ── saved filters ───────────────────────────────────────────────────────

    [SkippableFact]
    public async Task AFilterOverAQuestionTheFormAsksIsSaved()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await CreateAsync(provider, Role(
            form: [Question("degree")], filters: [Filter(fieldId: "degree")]));

        VacancyFilterConstraint only =
            Assert.Single((await Vacancies(provider).GetAsync(id))!.FilterConstraints);

        Assert.Equal("First class", only.Name);
        Assert.Equal("degree", Assert.Single(only.Conditions).FieldId);
    }

    [SkippableFact]
    public async Task AFilterOverAQuestionTheFormDoesNotAskIsRefusedAndNamed()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        VacancyResult created = await Vacancies(provider).CreateAsync(Role(
            form: [Question("years")], filters: [Filter(name: "First class", fieldId: "degree")]));

        Assert.Equal(VacancyOutcome.PostingRefused, created.Outcome);
        Assert.Equal(VacancyPostingRefusal.UnknownField, created.PostingRefusal);
        Assert.Equal("First class", created.Offending);
    }

    // The case the "only check what changed" rule exists for. HR deletes the question,
    // the builder still sends the filter built on it, and somebody is editing the title.
    // Refusing here would let one stale filter block an unrelated edit.
    [SkippableFact]
    public async Task AStaleFilterDoesNotBlockAnUnrelatedEdit()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await CreateAsync(provider, Role(
            form: [Question("degree")], filters: [Filter(fieldId: "degree")]));

        // The question goes, the filter is echoed back unchanged, and the title changes.
        VacancyResult edited = await Vacancies(provider).UpdateAsync(id, Role(
            form: [],
            filters: [Filter(fieldId: "degree")]) with { PositionTitle = "Staff Engineer" });

        Assert.True(edited.Succeeded, $"{edited.Outcome} / {edited.PostingRefusal}");
        Assert.Equal("Staff Engineer", edited.Vacancy!.PositionTitle);
    }

    // And the thing that was left stale is said out loud, through the endpoint that
    // already exists for saying what ought to be sorted out before a role goes live.
    [SkippableFact]
    public async Task AStaleFilterIsReportedAsAnAdvisoryWarning()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await CreateAsync(provider, Role(
            form: [Question("degree")], filters: [Filter(name: "First class", fieldId: "degree")]));

        await Vacancies(provider).UpdateAsync(id, Role(
            form: [], filters: [Filter(name: "First class", fieldId: "degree")]));

        IReadOnlyList<PublishWarningDto> warnings = await Vacancies(provider).WarningsAsync(id);

        PublishWarningDto stale = Assert.Single(
            warnings, warning => warning.Field == "Filter: First class");

        Assert.False(stale.IsBlocking);
        Assert.Contains("match nobody", stale.Message, StringComparison.Ordinal);
    }

    // A clean vacancy says nothing about filters.
    [SkippableFact]
    public async Task AGoodFilterIsNotWarnedAbout()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await CreateAsync(provider, Role(
            form: [Question("degree")], filters: [Filter(fieldId: "degree")]));

        Assert.DoesNotContain(
            await Vacancies(provider).WarningsAsync(id),
            warning => warning.Field.StartsWith("Filter:", StringComparison.Ordinal));
    }

    // Changing the filter is what gets checked — the request that is actually setting a
    // filter against a question that is not there.
    [SkippableFact]
    public async Task EditingAFilterOntoAMissingQuestionIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await CreateAsync(provider, Role(
            form: [Question("degree")], filters: [Filter(fieldId: "degree")]));

        VacancyResult edited = await Vacancies(provider).UpdateAsync(id, Role(
            form: [Question("degree")],
            filters: [Filter(name: "Reworked", fieldId: "nonsense")]));

        Assert.Equal(VacancyPostingRefusal.UnknownField, edited.PostingRefusal);
        Assert.Equal("Reworked", edited.Offending);
    }

    [SkippableFact]
    public async Task AQuestionAddedInTheSameSaveCanBeFilteredOn()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await CreateAsync(provider, Role());

        VacancyResult edited = await Vacancies(provider).UpdateAsync(id, Role(
            form: [Question("brand-new")], filters: [Filter(fieldId: "brand-new")]));

        Assert.True(edited.Succeeded, $"{edited.Outcome} / {edited.PostingRefusal}");
    }

    [SkippableFact]
    public async Task AFilterWithNoConditionsIsRefusedAndNamed()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        VacancyResult created = await Vacancies(provider).CreateAsync(Role(
            filters: [new VacancyFilterConstraint
            {
                Id = "F1",
                Name = "Everyone",
                Conditions = [],
            }]));

        Assert.Equal(VacancyPostingRefusal.FilterHasNoConditions, created.PostingRefusal);
        Assert.Equal("Everyone", created.Offending);
    }

    // ── the publish date ────────────────────────────────────────────────────

    [SkippableFact]
    public async Task APublishDateRoundTrips()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await CreateAsync(provider, Role(scheduledPublishAt: Today.AddDays(7)));

        VacancyDto? read = await Vacancies(provider).GetAsync(id);

        Assert.Equal(Today.AddDays(7), read!.ScheduledPublishAt);
        Assert.Null(read.ScheduledPublishFailure);
    }

    [SkippableFact]
    public async Task ABackdatedPublishDateIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        VacancyResult created = await Vacancies(provider).CreateAsync(
            Role(scheduledPublishAt: Today.AddDays(-1)));

        Assert.Equal(VacancyPostingRefusal.PublishDateInThePast, created.PostingRefusal);
    }

    [SkippableFact]
    public async Task APublishDateAfterTheClosingDateIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        VacancyResult created = await Vacancies(provider).CreateAsync(Role(
            scheduledPublishAt: Today.AddDays(30), expiryDate: Today.AddDays(10)));

        Assert.Equal(VacancyPostingRefusal.PublishDateAfterExpiry, created.PostingRefusal);
    }

    // "No date" and "do not touch the date" are different instructions, and one nullable
    // field cannot say both.
    [SkippableFact]
    public async Task AnEditThatDoesNotMentionTheDateLeavesItAlone()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await CreateAsync(provider, Role(scheduledPublishAt: Today.AddDays(7)));

        await Vacancies(provider).UpdateAsync(id, Role());

        Assert.Equal(
            Today.AddDays(7), (await Vacancies(provider).GetAsync(id))!.ScheduledPublishAt);
    }

    [SkippableFact]
    public async Task ClearingTheDateRemovesIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await CreateAsync(provider, Role(scheduledPublishAt: Today.AddDays(7)));

        await Vacancies(provider).UpdateAsync(id, Role(clearSchedule: true));

        Assert.Null((await Vacancies(provider).GetAsync(id))!.ScheduledPublishAt);
    }

    // ── publishing on the date ──────────────────────────────────────────────

    [SkippableFact]
    public async Task ARoleDueTodayGoesLive()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await CreateAsync(provider, Role(scheduledPublishAt: Today.AddDays(3)));

        VacancyScheduleRunResult run = await Runner(provider).RunDueAsync(Today.AddDays(3));

        Assert.Equal(1, run.Published);
        Assert.Equal(0, run.Refused);

        VacancyDto? read = await Vacancies(provider).GetAsync(id);

        Assert.Equal(VacancyStatus.Open, read!.Status);
        Assert.NotNull(read.PublishedAt);

        // Kept rather than cleared, so the record says the role went out on the day
        // somebody chose rather than looking as though a human pressed the button.
        Assert.Equal(Today.AddDays(3), read.ScheduledPublishAt);
    }

    // It gets the reference number a manual publish would, because it is the same path.
    [SkippableFact]
    public async Task AScheduledPublishIssuesAReference()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await CreateAsync(provider, Role(scheduledPublishAt: Today));

        await Runner(provider).RunDueAsync(Today);

        Assert.NotNull((await Vacancies(provider).GetAsync(id))!.Reference);
    }

    [SkippableFact]
    public async Task ARoleNotYetDueStaysADraft()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await CreateAsync(provider, Role(scheduledPublishAt: Today.AddDays(7)));

        Assert.Equal(0, (await Runner(provider).RunDueAsync(Today.AddDays(6))).Published);
        Assert.Equal(VacancyStatus.Draft, (await Vacancies(provider).GetAsync(id))!.Status);
    }

    [SkippableFact]
    public async Task ARoleWithNoDateIsNeverTouched()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await CreateAsync(provider, Role());

        Assert.Equal(0, (await Runner(provider).RunDueAsync(Today.AddDays(90))).Published);
        Assert.Equal(VacancyStatus.Draft, (await Vacancies(provider).GetAsync(id))!.Status);
    }

    // A company whose instance was down over the weekend gets its Monday vacancy
    // published late rather than never.
    [SkippableFact]
    public async Task AnOverdueRoleStillGoesLive()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await CreateAsync(provider, Role(scheduledPublishAt: Today.AddDays(1)));

        Assert.Equal(1, (await Runner(provider).RunDueAsync(Today.AddDays(8))).Published);
        Assert.Equal(VacancyStatus.Open, (await Vacancies(provider).GetAsync(id))!.Status);
    }

    // The sweep runs hourly, so this is what the other twenty-three hours look like.
    [SkippableFact]
    public async Task ARolePublishedOnceIsNotPublishedAgain()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await CreateAsync(provider, Role(scheduledPublishAt: Today));

        Assert.Equal(1, (await Runner(provider).RunDueAsync(Today)).Published);
        Assert.Equal(0, (await Runner(provider).RunDueAsync(Today)).Published);
        Assert.Equal(0, (await Runner(provider).RunDueAsync(Today.AddDays(1))).Published);
    }

    // The whole reason the runner goes through PublishAsync rather than writing a status.
    // A role with no job description would waste every applicant's time, and setting a
    // date must not be a way round the check that says so.
    [SkippableFact]
    public async Task ARoleWithNothingToReadIsRefusedAndSaysWhy()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await CreateAsync(
            provider, Role(scheduledPublishAt: Today, jobDescription: null));

        VacancyScheduleRunResult run = await Runner(provider).RunDueAsync(Today);

        Assert.Equal(0, run.Published);
        Assert.Equal(1, run.Refused);

        VacancyDto? read = await Vacancies(provider).GetAsync(id);

        Assert.Equal(VacancyStatus.Draft, read!.Status);
        Assert.Contains(
            "nothing to read", read.ScheduledPublishFailure!, StringComparison.Ordinal);

        // The date stays, because what stopped it is fixable and the date is still what
        // HR asked for.
        Assert.Equal(Today, read.ScheduledPublishAt);
    }

    [SkippableFact]
    public async Task ARoleWithNobodyAnswerableIsRefusedAndSaysWhy()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await CreateAsync(
            provider, Role(scheduledPublishAt: Today, withManager: false));

        Assert.Equal(1, (await Runner(provider).RunDueAsync(Today)).Refused);

        Assert.Contains(
            "hiring manager",
            (await Vacancies(provider).GetAsync(id))!.ScheduledPublishFailure!,
            StringComparison.OrdinalIgnoreCase);
    }

    // Fixed and published, and the reason goes with it — a stale explanation beside a
    // live vacancy is worse than none.
    [SkippableFact]
    public async Task FixingTheProblemClearsTheReasonAndPublishes()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await CreateAsync(
            provider, Role(scheduledPublishAt: Today, jobDescription: null));

        await Runner(provider).RunDueAsync(Today);

        Assert.NotNull((await Vacancies(provider).GetAsync(id))!.ScheduledPublishFailure);

        await Vacancies(provider).UpdateAsync(id, Role(scheduledPublishAt: Today));

        VacancyScheduleRunResult again = await Runner(provider).RunDueAsync(Today);

        Assert.Equal(1, again.Published);

        VacancyDto? read = await Vacancies(provider).GetAsync(id);

        Assert.Equal(VacancyStatus.Open, read!.Status);
        Assert.Null(read.ScheduledPublishFailure);
    }

    // A new date is a fresh attempt: whatever stopped the last one may be exactly what
    // HR has just fixed.
    [SkippableFact]
    public async Task MovingTheDateClearsTheOldReason()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await CreateAsync(
            provider, Role(scheduledPublishAt: Today, jobDescription: null));

        await Runner(provider).RunDueAsync(Today);

        await Vacancies(provider).UpdateAsync(id, Role(
            scheduledPublishAt: Today.AddDays(7), jobDescription: null));

        Assert.Null((await Vacancies(provider).GetAsync(id))!.ScheduledPublishFailure);
    }

    [SkippableFact]
    public async Task ClearingTheDateClearsTheReason()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await CreateAsync(
            provider, Role(scheduledPublishAt: Today, jobDescription: null));

        await Runner(provider).RunDueAsync(Today);

        await Vacancies(provider).UpdateAsync(id, Role(
            clearSchedule: true, jobDescription: null));

        VacancyDto? read = await Vacancies(provider).GetAsync(id);

        Assert.Null(read!.ScheduledPublishAt);
        Assert.Null(read.ScheduledPublishFailure);
    }

    // Already published, already closed, on hold — a stale date must not resurrect any
    // of them.
    [SkippableFact]
    public async Task AClosedRoleIsNotRepublishedByAStaleDate()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await CreateAsync(provider, Role(scheduledPublishAt: Today));

        await Vacancies(provider).PublishAsync(id);
        await Vacancies(provider).CloseAsync(id);

        Assert.Equal(0, (await Runner(provider).RunDueAsync(Today.AddDays(30))).Published);
        Assert.Equal(VacancyStatus.Closed, (await Vacancies(provider).GetAsync(id))!.Status);
    }

    // A published role whose date has long passed must stay editable. This is why only a
    // date the caller is setting is measured against today.
    [SkippableFact]
    public async Task APublishedRoleWithAPastDateIsStillEditable()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await CreateAsync(provider, Role(scheduledPublishAt: Today));

        await Runner(provider).RunDueAsync(Today);

        _clock.Advance(TimeSpan.FromDays(60));

        VacancyResult edited = await Vacancies(provider).UpdateAsync(id, Role(
            scheduledPublishAt: Today) with { Location = "Abuja" });

        Assert.True(edited.Succeeded, $"{edited.Outcome} / {edited.PostingRefusal}");
        Assert.Equal("Abuja", edited.Vacancy!.Location);
    }

    // A published role with nowhere to apply is the one state a live vacancy must not be
    // in. Only the reset endpoint used to mint a link, and the screen hides that button
    // until there is one — so a published job had no way to receive an application and
    // no way to get one.
    [SkippableFact]
    public async Task PublishingMintsTheLinkPeopleApplyThrough()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await CreateAsync(provider, Role());

        Assert.Null((await Vacancies(provider).GetAsync(id))!.PublicToken);

        VacancyResult published = await Vacancies(provider).PublishAsync(id);

        Assert.True(published.Succeeded, $"{published.Outcome}");
        Assert.False(string.IsNullOrWhiteSpace(published.Vacancy!.PublicToken));
    }

    // Issued once, like the reference. A role held and resumed keeps the link already
    // posted to every board it went out on.
    [SkippableFact]
    public async Task AndKeepsItAcrossAHoldAndAResume()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await CreateAsync(provider, Role());

        string first = (await Vacancies(provider).PublishAsync(id)).Vacancy!.PublicToken!;

        await Vacancies(provider).HoldAsync(id);

        Assert.Equal(
            first, (await Vacancies(provider).ResumeAsync(id)).Vacancy!.PublicToken);
    }

    // ── closing on the date ─────────────────────────────────────────────────

    [SkippableFact]
    public async Task AnExpiredRoleClosesItselfWhenAskedTo()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await CreateAsync(provider, Role(
            expiryDate: Today.AddDays(10), autoClose: true));

        await Vacancies(provider).PublishAsync(id);

        VacancyScheduleRunResult run = await Runner(provider).RunDueAsync(Today.AddDays(11));

        Assert.Equal(1, run.Closed);
        Assert.Equal(VacancyStatus.Closed, (await Vacancies(provider).GetAsync(id))!.Status);
    }

    // The setting is the whole difference. Without it an expired vacancy stays Open and
    // simply stops accepting applications, which is what a recruiter still working a
    // shortlist wants.
    [SkippableFact]
    public async Task AnExpiredRoleStaysOpenWhenNotAskedTo()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await CreateAsync(provider, Role(
            expiryDate: Today.AddDays(10), autoClose: false));

        await Vacancies(provider).PublishAsync(id);

        // The clock moves too, not only the date handed to the runner: HasExpired and
        // IsAcceptingApplications below are derived against the company's own today, so
        // leaving the clock behind would read them as of the wrong day.
        _clock.Advance(TimeSpan.FromDays(11));

        Assert.Equal(0, (await Runner(provider).RunDueAsync(Today.AddDays(11))).Closed);

        VacancyDto? read = await Vacancies(provider).GetAsync(id);

        Assert.Equal(VacancyStatus.Open, read!.Status);
        Assert.True(read.HasExpired);
        Assert.False(read.IsAcceptingApplications);
    }

    // The closing date itself still counts as open.
    [SkippableFact]
    public async Task TheClosingDayItselfDoesNotClose()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await CreateAsync(provider, Role(
            expiryDate: Today.AddDays(10), autoClose: true));

        await Vacancies(provider).PublishAsync(id);

        Assert.Equal(0, (await Runner(provider).RunDueAsync(Today.AddDays(10))).Closed);
        Assert.Equal(VacancyStatus.Open, (await Vacancies(provider).GetAsync(id))!.Status);
    }

    [SkippableFact]
    public async Task AutoCloseRoundTrips()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await CreateAsync(provider, Role(autoClose: true));

        Assert.True((await Vacancies(provider).GetAsync(id))!.AutoCloseOnExpiry);

        await Vacancies(provider).UpdateAsync(id, Role(autoClose: false));

        Assert.False((await Vacancies(provider).GetAsync(id))!.AutoCloseOnExpiry);
    }

    [SkippableFact]
    public async Task AnEditThatDoesNotMentionAutoCloseLeavesItAlone()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await CreateAsync(provider, Role(autoClose: true));

        await Vacancies(provider).UpdateAsync(id, Role());

        Assert.True((await Vacancies(provider).GetAsync(id))!.AutoCloseOnExpiry);
    }

    // ── isolation ───────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task AnotherCompanysScheduledRoleIsUntouched()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await CreateAsync(provider, Role(scheduledPublishAt: Today));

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

        Assert.Equal(0, (await Runner(provider).RunDueAsync(Today.AddDays(30))).Published);

        Vacancy row = await RowAsync(id);

        Assert.Equal(VacancyStatus.Draft, row.Status);
        Assert.Null(row.ScheduledPublishFailure);
    }

    [SkippableFact]
    public async Task WithNoCompanyResolvedNothingRuns()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await CreateAsync(provider, Role(scheduledPublishAt: Today));

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = null;

        Assert.Equal(0, (await Runner(provider).RunDueAsync(Today.AddDays(30))).Published);
        Assert.Equal(VacancyStatus.Draft, (await RowAsync(id)).Status);
    }
}
