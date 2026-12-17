using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Employees;
using Motee.Application.Organisation;
using Motee.Application.Recruitment;
using Motee.Domain.Employees;
using Motee.Domain.Files;
using Motee.Domain.Organisation;
using Motee.Domain.Recruitment;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// The three fields the role-definition stage needs.
//
// A vacancy created by /convert lands in Draft and cannot be published without a job
// description and a hiring manager, so the backend has always assumed somebody defines
// the role between authorising the headcount and advertising it. There was no screen for
// that step, and three of the things such a screen collects had nowhere to go:
//
//   - how long a fixed-term post runs for,
//   - whether the description was written, taken from a template, or uploaded,
//   - who the hire reports to, which is not always who owns the hire.
//
// The last is the one with teeth. /convert sets HiringManagerId to whoever raised the
// workforce request and publishing only checks the field is not null, so a vacancy can
// go out naming the requester as the manager with nothing to catch it.
//
// Written before the fields.
[Collection(PostgresCollection.Name)]
public class RoleDefinitionTests(PostgresFixture fixture)
{
    private static readonly DateOnly Today = new(2026, 6, 15);

    private readonly MovableClock _clock = new(
        new DateTimeOffset(Today.ToDateTime(new TimeOnly(9, 0)), TimeSpan.Zero));

    private Guid _tenantId;
    private Guid _departmentId;
    private Guid _hiringManagerId;
    private Guid _reportingManagerId;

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

        ServiceProvider provider = fixture.BuildProvider(
            services => services.AddSingleton<TimeProvider>(_clock));

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;

        _departmentId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" }))
            .Department!.Id;

        _hiringManagerId = await HireAsync(provider, "Cara", "cara@acme.com");
        _reportingManagerId = await HireAsync(provider, "Bola", "bola@acme.com");

        return provider;
    }

    private async Task<Guid> HireAsync(ServiceProvider provider, string first, string email) =>
        (await Resolve<IEmployeeService>(provider).CreateAsync(new EmployeeRequest
        {
            FirstName = first,
            LastName = "Okafor",
            Email = email,
            Phone = "08012345678",
            JobTitle = "Engineer",
            DepartmentId = _departmentId,
            EmploymentType = EmploymentType.FullTime,
            Status = EmployeeStatus.Active,
        })).Employee!.Id;

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static IVacancyService Vacancies(ServiceProvider provider) =>
        Resolve<IVacancyService>(provider);

    private VacancyRequest Role(
        EmploymentType employmentType = EmploymentType.FullTime,
        int? durationMonths = null,
        JobDescriptionSource source = JobDescriptionSource.Written,
        string? templateId = null,
        Guid? fileId = null,
        Guid? reportingManagerId = null) => new()
        {
            PositionTitle = "Senior Engineer",
            DepartmentId = _departmentId,
            HiringManagerId = _hiringManagerId,
            EmploymentType = employmentType,
            Location = "Lagos",
            JobDescription = "Build and run the platform.",
            DurationMonths = durationMonths,
            JobDescriptionSource = source,
            JobDescriptionTemplateId = templateId,
            JobDescriptionFileId = fileId,
            ReportingManagerId = reportingManagerId,
        };

    // A real stored file, because job_description_file_id has a key on it: the
    // uploaded description points at a document that has to exist.
    private async Task<Guid> UploadedAsync(string name = "senior-engineer-jd.pdf")
    {
        Guid id = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.StoredFiles.Add(new StoredFile
        {
            Id = id,
            TenantId = _tenantId,
            Purpose = FilePurpose.CompanyDocument,
            FileName = name,
            ContentType = "application/pdf",
            SizeBytes = 2048,
            StorageKey = $"vacancies/{id}",
            UploadedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();

        return id;
    }

    private static async Task<VacancyDto> CreatedAsync(
        ServiceProvider provider,
        VacancyRequest request)
    {
        VacancyResult created = await Vacancies(provider).CreateAsync(request);

        Assert.True(created.Succeeded, created.Outcome.ToString());

        return created.Vacancy!;
    }

    // ── who the hire reports to ─────────────────────────────────────────────

    [SkippableFact]
    public async Task AVacancyCanNameSomebodyOtherThanTheHiringManagerToReportTo()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        VacancyDto vacancy = await CreatedAsync(
            provider, Role(reportingManagerId: _reportingManagerId));

        Assert.Equal(_reportingManagerId, vacancy.ReportingManagerId);
        Assert.Equal(_hiringManagerId, vacancy.HiringManagerId);

        // Named like the other three roles on the vacancy, so a screen does not have to
        // fetch the employee to render the field.
        Assert.Equal("Bola Okafor", vacancy.ReportingManager);
        Assert.Equal("Cara Okafor", vacancy.HiringManager);
    }

    // Most of the time they are the same person, and saying so is not an error.
    [SkippableFact]
    public async Task TheyMayBeTheSamePerson()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        VacancyDto vacancy = await CreatedAsync(
            provider, Role(reportingManagerId: _hiringManagerId));

        Assert.Equal(_hiringManagerId, vacancy.ReportingManagerId);
        Assert.Equal(_hiringManagerId, vacancy.HiringManagerId);
    }

    [SkippableFact]
    public async Task ReportingToNobodyIsAllowed()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        VacancyDto vacancy = await CreatedAsync(provider, Role());

        Assert.Null(vacancy.ReportingManagerId);
        Assert.Null(vacancy.ReportingManager);
    }

    [SkippableFact]
    public async Task TheReportingManagerSurvivesAnEdit()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        VacancyDto vacancy = await CreatedAsync(provider, Role());

        VacancyResult updated = await Vacancies(provider).UpdateAsync(
            vacancy.Id, Role(reportingManagerId: _reportingManagerId));

        Assert.True(updated.Succeeded, updated.Outcome.ToString());
        Assert.Equal(_reportingManagerId, updated.Vacancy!.ReportingManagerId);
    }

    // ── how long the post runs ──────────────────────────────────────────────

    [SkippableFact]
    public async Task AFixedTermPostCanSayHowManyMonths()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        VacancyDto vacancy = await CreatedAsync(
            provider, Role(employmentType: EmploymentType.Contract, durationMonths: 9));

        Assert.Equal(9, vacancy.DurationMonths);
    }

    // The amendment to the proposal. A permanent post carrying a length is a record that
    // contradicts itself, and nothing downstream could decide which half to believe —
    // so it is refused rather than stored and ignored.
    [SkippableTheory]
    [InlineData(EmploymentType.FullTime)]
    [InlineData(EmploymentType.PartTime)]
    public async Task APermanentPostCannotHaveALength(EmploymentType employmentType)
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        VacancyResult refused = await Vacancies(provider).CreateAsync(
            Role(employmentType: employmentType, durationMonths: 9));

        Assert.Equal(VacancyOutcome.DurationNotFixedTerm, refused.Outcome);
    }

    [SkippableTheory]
    [InlineData(EmploymentType.Contract)]
    [InlineData(EmploymentType.Temporary)]
    [InlineData(EmploymentType.Internship)]
    [InlineData(EmploymentType.Apprenticeship)]
    [InlineData(EmploymentType.Seasonal)]
    [InlineData(EmploymentType.Freelance)]
    public async Task EveryPostThatEndsMayCarryALength(EmploymentType employmentType)
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        VacancyDto vacancy = await CreatedAsync(
            provider, Role(employmentType: employmentType, durationMonths: 6));

        Assert.Equal(6, vacancy.DurationMonths);
    }

    // A fixed-term post with no length stated is ordinary: the end date may not be known
    // when the vacancy is drafted.
    [SkippableFact]
    public async Task AFixedTermPostNeedNotSayHowLong()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        VacancyDto vacancy = await CreatedAsync(
            provider, Role(employmentType: EmploymentType.Contract));

        Assert.Null(vacancy.DurationMonths);
    }

    [SkippableTheory]
    [InlineData(0)]
    [InlineData(-3)]
    public async Task ALengthHasToBeAPositiveNumberOfMonths(int months)
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        VacancyResult refused = await Vacancies(provider).CreateAsync(
            Role(employmentType: EmploymentType.Contract, durationMonths: months));

        Assert.Equal(VacancyOutcome.DurationNotPositive, refused.Outcome);
    }

    // ── where the description came from ─────────────────────────────────────

    [SkippableFact]
    public async Task ADescriptionIsWrittenByHandUnlessSaidOtherwise()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        VacancyDto vacancy = await CreatedAsync(provider, Role());

        Assert.Equal(JobDescriptionSource.Written, vacancy.JobDescriptionSource);
        Assert.Null(vacancy.JobDescriptionTemplateId);
        Assert.Null(vacancy.JobDescriptionFileId);
    }

    [SkippableFact]
    public async Task ADescriptionTakenFromATemplateSaysWhichOne()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        // A slug, which is what the client's catalogue actually holds. A uuid
        // column here rejected every real value the page could send.
        const string templateId = "jd-generic-manager";

        VacancyDto vacancy = await CreatedAsync(
            provider,
            Role(source: JobDescriptionSource.Template, templateId: templateId));

        Assert.Equal(JobDescriptionSource.Template, vacancy.JobDescriptionSource);
        Assert.Equal(templateId, vacancy.JobDescriptionTemplateId);
    }

    // The source and the thing it points at have to agree. A vacancy that says its
    // description came from a template and names none cannot answer "which one", which
    // is the only question the field exists to answer.
    [SkippableFact]
    public async Task ATemplateWithoutATemplateIdIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        VacancyResult refused = await Vacancies(provider).CreateAsync(
            Role(source: JobDescriptionSource.Template));

        Assert.Equal(VacancyOutcome.JobDescriptionSourceMismatch, refused.Outcome);
    }

    [SkippableFact]
    public async Task AnUploadWithoutAFileIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        VacancyResult refused = await Vacancies(provider).CreateAsync(
            Role(source: JobDescriptionSource.Upload));

        Assert.Equal(VacancyOutcome.JobDescriptionSourceMismatch, refused.Outcome);
    }

    // The other direction, refused for the same reason: a description said to be written
    // by hand that carries a file is a record disagreeing with itself.
    [SkippableFact]
    public async Task AWrittenDescriptionCarryingAFileIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        VacancyResult refused = await Vacancies(provider).CreateAsync(
            Role(source: JobDescriptionSource.Written, fileId: Guid.NewGuid()));

        Assert.Equal(VacancyOutcome.JobDescriptionSourceMismatch, refused.Outcome);
    }

    [SkippableFact]
    public async Task ATemplateCarryingAFileIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        VacancyResult refused = await Vacancies(provider).CreateAsync(
            Role(
                source: JobDescriptionSource.Template,
                templateId: "jd-generic-manager",
                fileId: Guid.NewGuid()));

        Assert.Equal(VacancyOutcome.JobDescriptionSourceMismatch, refused.Outcome);
    }

    // ── all three together, through an edit ─────────────────────────────────

    // What the stage-2 screen actually does: open a draft and fill the role in.
    [SkippableFact]
    public async Task ADraftCanBeFilledInAndStaysFilledIn()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        VacancyDto draft = await CreatedAsync(provider, Role());

        Assert.Equal(VacancyStatus.Draft, draft.Status);

        Guid fileId = await UploadedAsync();

        VacancyResult defined = await Vacancies(provider).UpdateAsync(
            draft.Id,
            Role(
                employmentType: EmploymentType.Contract,
                durationMonths: 12,
                source: JobDescriptionSource.Upload,
                fileId: fileId,
                reportingManagerId: _reportingManagerId));

        Assert.True(defined.Succeeded, defined.Outcome.ToString());

        VacancyDto? reread = await Vacancies(provider).GetAsync(draft.Id);

        Assert.NotNull(reread);
        Assert.Equal(12, reread.DurationMonths);
        Assert.Equal(JobDescriptionSource.Upload, reread.JobDescriptionSource);
        Assert.Equal(fileId, reread.JobDescriptionFileId);
        Assert.Equal(_reportingManagerId, reread.ReportingManagerId);
    }

    // Changing a fixed-term post to a permanent one has to take the length with it, or
    // the refusal above becomes unreachable for anybody who edits rather than creates.
    [SkippableFact]
    public async Task MakingAPostPermanentWhileItStillHasALengthIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        VacancyDto fixedTerm = await CreatedAsync(
            provider, Role(employmentType: EmploymentType.Contract, durationMonths: 9));

        VacancyResult refused = await Vacancies(provider).UpdateAsync(
            fixedTerm.Id,
            Role(employmentType: EmploymentType.FullTime, durationMonths: 9));

        Assert.Equal(VacancyOutcome.DurationNotFixedTerm, refused.Outcome);

        // Unchanged, so the refusal cost nothing.
        VacancyDto? reread = await Vacancies(provider).GetAsync(fixedTerm.Id);

        Assert.Equal(EmploymentType.Contract, reread!.EmploymentType);
        Assert.Equal(9, reread.DurationMonths);
    }
}
