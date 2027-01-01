using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Organisation;
using Motee.Application.Recruitment;
using Motee.Domain.Employees;
using Motee.Domain.Files;
using Motee.Domain.Organisation;
using Motee.Domain.Recruitment;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// The careers link: reading a job and applying for it, with no account.
//
// This is the one door into the product anybody on the internet may knock on, so most of
// this file is about what does not come back through it and what does not get in. The
// token is the only credential, which means a link from one company must reach nothing
// at another; the internal note and an unpublished salary band must never appear in a
// response; a file an application names has to be one this link uploaded; and nothing is
// stored at all without consent.
[Collection(PostgresCollection.Name)]
public class PublicVacancyServiceTests(PostgresFixture fixture)
{
    // Pinned, because the expiry rules below turn on which day it is. The service reads
    // the company's own day from this clock, so a date taken from the wall clock would
    // sit months away from what it compares against.
    private readonly MovableClock _clock = new(
        new DateTimeOffset(new DateTime(2026, 6, 30, 9, 0, 0, DateTimeKind.Utc)));

    private Guid _tenantId;
    private Guid _departmentId;
    private Guid _vacancyId;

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

        _vacancyId = await VacancyAsync();

        return provider;
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static IPublicVacancyService Public(ServiceProvider provider) =>
        Resolve<IPublicVacancyService>(provider);

    private static IVacancyService Vacancies(ServiceProvider provider) =>
        Resolve<IVacancyService>(provider);

    private async Task<Guid> VacancyAsync(
        VacancyStatus status = VacancyStatus.Open,
        DateOnly? expiry = null)
    {
        Guid id = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.Vacancies.Add(new Vacancy
        {
            Id = id,
            TenantId = _tenantId,
            Reference = "REQ-2026-00001",
            PositionTitle = "Staff Engineer",
            DepartmentId = _departmentId,
            EmploymentType = EmploymentType.FullTime,
            Status = status,
            Openings = 1,
            Location = "Lagos",
            JobDescription = "Build the thing.",
            Qualifications = "Five years of it.",
            RequiredSkills = ["C#", "Postgres"],
            ExpiryDate = expiry,

            // Both set deliberately, so the tests below can prove where each one does and
            // does not go.
            SalaryMin = 9_000_000m,
            SalaryMax = 12_000_000m,
            Currency = "NGN",
            InternalNote = "Backfilling Chidi before he leaves.",
            BudgetEstimate = 15_000_000m,
            CostCentreCode = "CC-ENG-01",
            CreatedAt = _clock.GetUtcNow(),
            UpdatedAt = _clock.GetUtcNow(),
        });

        await seed.SaveChangesAsync();

        return id;
    }

    private DateOnly Today() => DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime);

    // The link, as HR would hand it out.
    private async Task<string> LinkAsync(ServiceProvider provider, Guid? vacancyId = null)
    {
        VacancyResult issued = await Vacancies(provider)
            .ResetPublicLinkAsync(vacancyId ?? _vacancyId);

        Assert.True(issued.Succeeded, issued.Outcome.ToString());
        Assert.False(string.IsNullOrWhiteSpace(issued.Vacancy!.PublicToken));

        return issued.Vacancy.PublicToken!;
    }

    private async Task AdvertAsync(bool publishSalary)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        Vacancy vacancy = await seed.Vacancies.FirstAsync(row => row.Id == _vacancyId);

        vacancy.Advert = new JobAdvert
        {
            WorkMode = WorkMode.Hybrid,
            SalaryCurrency = "NGN",
            PayPeriod = PayPeriod.Year,
            PublishSalary = publishSalary,
            Responsibilities = "Own the gateway.",
        };

        await seed.SaveChangesAsync();
    }

    private async Task FormAsync(params ApplicationFormField[] fields)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        Vacancy vacancy = await seed.Vacancies.FirstAsync(row => row.Id == _vacancyId);

        vacancy.ApplicationForm = [.. fields];

        await seed.SaveChangesAsync();
    }

    private static PublicApplicationRequest Application(
        string email = "candidate@example.com",
        bool consent = true,
        Guid? cvFileId = null,
        params PublicApplicationAnswerRequest[] answers) => new()
    {
        FirstName = "Bola",
        LastName = "Adeyemi",
        Email = email,
        Phone = "08012345678",
        Consent = consent,
        CvFileId = cvFileId,
        Answers = answers,
    };

    private static PublicFileUpload Cv(string name = "bola-cv.pdf") => new()
    {
        FileName = name,

        // A real PDF header: the upload path sniffs the bytes against the declared type,
        // and a file of zeroes would be refused for a reason unrelated to the test.
        ContentType = "application/pdf",
        Content = new MemoryStream(Encoding.ASCII.GetBytes("%PDF-1.4\n% test\n")),
        SizeBytes = 16,
    };

    private async Task<IReadOnlyList<Candidate>> CandidatesAsync()
    {
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        return await read.Candidates.AsNoTracking().ToListAsync();
    }

    // Seeded on the tenant directly rather than through PUT /company/logo: what matters
    // here is that the advert links whatever the tenant points at, and CompanyLogoTests
    // covers how it came to point there.
    private async Task<Guid> LogoAsync()
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        Guid fileId = Guid.NewGuid();

        seed.StoredFiles.Add(new StoredFile
        {
            Id = fileId,
            TenantId = _tenantId,
            Purpose = FilePurpose.CompanyLogo,
            FileName = "logo.png",
            ContentType = "image/png",
            SizeBytes = 4096,
            StorageKey = $"company/{_tenantId}/{fileId}.png",
            UploadedAt = _clock.GetUtcNow(),
        });

        Tenant tenant = await seed.Tenants
            .IgnoreQueryFilters()
            .FirstAsync(row => row.Id == _tenantId);

        tenant.LogoFileId = fileId;

        await seed.SaveChangesAsync();

        return fileId;
    }

    // ── the link itself ──

    // A row that was never published through the endpoint — seeded here, and in practice
    // every vacancy that predates publishing minting a link. Publishing itself does mint
    // one now; VacancyPostingServiceTests holds that.
    [SkippableFact]
    public async Task AVacancyNeverPublishedThroughTheEndpointHasNoLink()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Null((await Vacancies(provider).GetAsync(_vacancyId))!.PublicToken);
    }

    // Resetting is what breaking a shared link means: the old one stops working
    // everywhere it was posted, which is the whole reason the endpoint exists.
    [SkippableFact]
    public async Task ResettingTheLinkStopsTheOldOneWorking()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        string first = await LinkAsync(provider);

        Assert.NotNull(await Public(provider).ReadAsync(first));

        string second = await LinkAsync(provider);

        Assert.NotEqual(first, second);
        Assert.Null(await Public(provider).ReadAsync(first));
        Assert.NotNull(await Public(provider).ReadAsync(second));
    }

    [SkippableFact]
    public async Task ATokenNobodyIssuedReadsNothing()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await LinkAsync(provider);

        Assert.Null(await Public(provider).ReadAsync("not-a-real-token"));
        Assert.Null(await Public(provider).ReadAsync(string.Empty));
    }

    // ── what comes back, and what does not ──

    [SkippableFact]
    public async Task TheLinkReadsTheJobAndTheCompanyBehindIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        PublicVacancyDto job = (await Public(provider).ReadAsync(await LinkAsync(provider)))!;

        Assert.Equal("Acme Corporation", job.CompanyName);
        Assert.Equal("Staff Engineer", job.PositionTitle);
        Assert.Equal("Engineering", job.Department);
        Assert.Equal("Lagos", job.Location);
        Assert.Equal("Build the thing.", job.JobDescription);
        Assert.Equal(["C#", "Postgres"], job.RequiredSkills);
        Assert.True(job.IsAcceptingApplications);
    }

    // The careers advert is the one reader of the company logo with no caller at all. A
    // URL stored in a column would have been a signature that expired; the link is minted
    // per read so an anonymous browser can actually load the image.
    [SkippableFact]
    public async Task TheCompanyLogoReachesTheAdvert()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Null((await Public(provider).ReadAsync(await LinkAsync(provider)))!.CompanyLogoUrl);

        Guid fileId = await LogoAsync();

        PublicVacancyDto job = (await Public(provider).ReadAsync(await LinkAsync(provider)))!;

        Assert.Contains(fileId.ToString(), job.CompanyLogoUrl);
    }

    // The band is the company's own business unless the advert says to publish it. Left
    // out of the payload entirely rather than sent and hidden: a client that renders a
    // field it was given is not a bug anybody finds before a candidate reads a
    // colleague's pay.
    [SkippableFact]
    public async Task TheSalaryIsOnlySentWhenTheAdvertPublishesIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        string token = await LinkAsync(provider);

        // No advert at all.
        PublicVacancyDto silent = (await Public(provider).ReadAsync(token))!;

        Assert.Null(silent.SalaryMin);
        Assert.Null(silent.SalaryMax);

        await AdvertAsync(publishSalary: false);

        Assert.Null((await Public(provider).ReadAsync(token))!.SalaryMin);

        await AdvertAsync(publishSalary: true);

        PublicVacancyDto published = (await Public(provider).ReadAsync(token))!;

        Assert.Equal(9_000_000m, published.SalaryMin);
        Assert.Equal(12_000_000m, published.SalaryMax);
        Assert.Equal("Own the gateway.", published.Advert!.Responsibilities);
    }

    // A vacancy carries the case for hiring, the budget and the cost centre. The public
    // DTO names its fields precisely so none of that can arrive through a projection,
    // and this is the test that says so.
    [SkippableFact]
    public async Task NothingInternalComesBackThroughTheLink()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        PublicVacancyDto job = (await Public(provider).ReadAsync(await LinkAsync(provider)))!;

        string rendered = System.Text.Json.JsonSerializer.Serialize(job);

        Assert.DoesNotContain("Backfilling", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("CC-ENG-01", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("15000000", rendered, StringComparison.Ordinal);
    }

    // The job still reads, so somebody following a link from a job board a month late
    // learns what the role was rather than hitting a dead end.
    [SkippableFact]
    public async Task AClosedVacancyStillReadsAndSaysItIsClosed()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        string token = await LinkAsync(provider);

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            Vacancy vacancy = await seed.Vacancies.FirstAsync(row => row.Id == _vacancyId);
            vacancy.Status = VacancyStatus.Filled;
            await seed.SaveChangesAsync();
        }

        PublicVacancyDto job = (await Public(provider).ReadAsync(token))!;

        Assert.Equal("Staff Engineer", job.PositionTitle);
        Assert.False(job.IsAcceptingApplications);
    }

    // ── applying ──

    [SkippableFact]
    public async Task ApplyingCreatesAnApplicantOnTheVacancy()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        PublicVacancyResult applied = await Public(provider)
            .ApplyAsync(await LinkAsync(provider), Application());

        Assert.True(applied.Succeeded, applied.Outcome.ToString());

        Candidate candidate = Assert.Single(await CandidatesAsync());

        Assert.Equal(_vacancyId, candidate.VacancyId);
        Assert.Equal("Bola Adeyemi", candidate.FullName);
        Assert.Equal("candidate@example.com", candidate.Email);
        Assert.Equal(CandidateStage.Applicants, candidate.Stage);
        Assert.Equal(CandidateStatus.Active, candidate.Status);
    }

    // The lawful basis for holding somebody's CV is the consent they gave, so an
    // application with the box cleared is a record we were never allowed to keep —
    // refused before anything is written rather than filed and tidied up later.
    [SkippableFact]
    public async Task NothingIsStoredWithoutConsent()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            PublicVacancyOutcome.ConsentRequired,
            (await Public(provider)
                .ApplyAsync(await LinkAsync(provider), Application(consent: false)))
                .Outcome);

        Assert.Empty(await CandidatesAsync());
    }

    [SkippableFact]
    public async Task AnApplicationNeedsANameAndAnEmailAddress()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        string token = await LinkAsync(provider);

        Assert.Equal(
            PublicVacancyOutcome.DetailsIncomplete,
            (await Public(provider).ApplyAsync(token, Application(email: "not-an-address")))
                .Outcome);

        Assert.Equal(
            PublicVacancyOutcome.DetailsIncomplete,
            (await Public(provider)
                .ApplyAsync(token, Application() with { FirstName = "  " })).Outcome);

        Assert.Empty(await CandidatesAsync());
    }

    [SkippableFact]
    public async Task ApplyingTwiceWithOneAddressIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        string token = await LinkAsync(provider);

        Assert.True((await Public(provider).ApplyAsync(token, Application())).Succeeded);

        // The same address in different letters is the same person.
        Assert.Equal(
            PublicVacancyOutcome.AlreadyApplied,
            (await Public(provider)
                .ApplyAsync(token, Application(email: "CANDIDATE@example.com"))).Outcome);

        Assert.Single(await CandidatesAsync());
    }

    [SkippableFact]
    public async Task AClosedVacancyTakesNoApplications()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        string token = await LinkAsync(provider);

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            Vacancy vacancy = await seed.Vacancies.FirstAsync(row => row.Id == _vacancyId);
            vacancy.Status = VacancyStatus.Closed;
            await seed.SaveChangesAsync();
        }

        Assert.Equal(
            PublicVacancyOutcome.NotAcceptingApplications,
            (await Public(provider).ApplyAsync(token, Application())).Outcome);

        Assert.Empty(await CandidatesAsync());
    }

    // ── the company's own questions ──

    [SkippableFact]
    public async Task TheFormHrBuiltComesBackWithTheJob()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        string token = await LinkAsync(provider);

        await FormAsync(
            new ApplicationFormField
            {
                Id = "notice",
                Type = FormFieldType.ShortText,
                Label = "Notice period",
                Required = true,
            });

        ApplicationFormField asked = Assert.Single(
            (await Public(provider).ReadAsync(token))!.ApplicationForm!);

        Assert.Equal("Notice period", asked.Label);
        Assert.True(asked.Required);
    }

    // The answer is stored with the question as it stood, because HR edits the form while
    // applications arrive and an answer has to keep reading as what was actually asked.
    [SkippableFact]
    public async Task AnAnswerKeepsTheQuestionItAnswered()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        string token = await LinkAsync(provider);

        await FormAsync(
            new ApplicationFormField
            {
                Id = "notice",
                Type = FormFieldType.ShortText,
                Label = "Notice period",
                Required = true,
            });

        Assert.True((await Public(provider).ApplyAsync(
            token,
            Application(answers: new PublicApplicationAnswerRequest
            {
                FieldId = "notice",
                Value = "One month",
            }))).Succeeded);

        ApplicationAnswer answer = Assert.Single((await CandidatesAsync())[0].Answers);

        Assert.Equal("notice", answer.FieldId);
        Assert.Equal("Notice period", answer.Label);
        Assert.Equal("One month", answer.Value);
    }

    [SkippableFact]
    public async Task ARequiredQuestionLeftBlankIsRefusedByName()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        string token = await LinkAsync(provider);

        await FormAsync(
            new ApplicationFormField
            {
                Id = "notice",
                Type = FormFieldType.ShortText,
                Label = "Notice period",
                Required = true,
            });

        PublicVacancyResult refused = await Public(provider).ApplyAsync(token, Application());

        Assert.Equal(PublicVacancyOutcome.AnswerRefused, refused.Outcome);
        Assert.Contains("Notice period", refused.Reason!, StringComparison.Ordinal);
        Assert.Empty(await CandidatesAsync());
    }

    // The form in the browser checks this too. Checked again here because the browser is
    // not where the decision is made: an application arrives over HTTP.
    [SkippableFact]
    public async Task AChoiceThatIsNotOneOfTheOptionsIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        string token = await LinkAsync(provider);

        await FormAsync(
            new ApplicationFormField
            {
                Id = "right-to-work",
                Type = FormFieldType.Dropdown,
                Label = "Right to work",
                Required = true,
                Options = ["Yes", "No", "Needs sponsorship"],
            });

        PublicVacancyResult refused = await Public(provider).ApplyAsync(
            token,
            Application(answers: new PublicApplicationAnswerRequest
            {
                FieldId = "right-to-work",
                Value = "Probably",
            }));

        Assert.Equal(PublicVacancyOutcome.AnswerRefused, refused.Outcome);
        Assert.Contains("Probably", refused.Reason!, StringComparison.Ordinal);
    }

    // An answer to a question the form does not ask is dropped rather than refused: the
    // form may have changed under somebody with the page already open, and losing a
    // stale answer is better than losing the application.
    [SkippableFact]
    public async Task AnAnswerToAQuestionNobodyAskedIsDropped()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        string token = await LinkAsync(provider);

        Assert.True((await Public(provider).ApplyAsync(
            token,
            Application(answers: new PublicApplicationAnswerRequest
            {
                FieldId = "deleted-question",
                Value = "Something",
            }))).Succeeded);

        Assert.Empty((await CandidatesAsync())[0].Answers);
    }

    [SkippableFact]
    public async Task ACheckboxQuestionKeepsEveryBoxTicked()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        string token = await LinkAsync(provider);

        await FormAsync(
            new ApplicationFormField
            {
                Id = "stack",
                Type = FormFieldType.Checkboxes,
                Label = "Which of these have you shipped?",
                Options = ["C#", "Go", "Rust"],
            });

        Assert.True((await Public(provider).ApplyAsync(
            token,
            Application(answers: new PublicApplicationAnswerRequest
            {
                FieldId = "stack",
                Values = ["C#", "Rust"],
            }))).Succeeded);

        ApplicationAnswer answer = Assert.Single((await CandidatesAsync())[0].Answers);

        Assert.Equal(["C#", "Rust"], answer.Values);
        Assert.Null(answer.Value);
    }

    // ── files ──

    [SkippableFact]
    public async Task AnApplicantCanAttachACvAndSendItWithTheApplication()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        string token = await LinkAsync(provider);

        PublicFileResult stored = await Public(provider).UploadAsync(token, Cv());

        Assert.True(stored.Succeeded, stored.Rejection?.ToString() ?? stored.Outcome.ToString());

        Assert.True((await Public(provider)
            .ApplyAsync(token, Application(cvFileId: stored.FileId))).Succeeded);

        Assert.Equal(stored.FileId, (await CandidatesAsync())[0].CvFileId);
    }

    // A file reference is a read grant. Accepting an id the caller simply named would
    // hand one out to anybody who could guess a guid.
    [SkippableFact]
    public async Task AnApplicationCannotNameAFileThisLinkDidNotUpload()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        string token = await LinkAsync(provider);

        Assert.Equal(
            PublicVacancyOutcome.UnknownFile,
            (await Public(provider).ApplyAsync(token, Application(cvFileId: Guid.NewGuid())))
                .Outcome);

        Assert.Empty(await CandidatesAsync());
    }

    // Documents only. An applicant photographing a CV is not something a hiring team can
    // read, and this is the one upload an anonymous caller can reach.
    [SkippableFact]
    public async Task AnImageIsNotACv()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        PublicFileResult refused = await Public(provider).UploadAsync(
            await LinkAsync(provider),
            Cv() with
            {
                FileName = "cv.png",
                ContentType = "image/png",
            });

        Assert.False(refused.Succeeded);
        Assert.NotNull(refused.Rejection);
    }

    [SkippableFact]
    public async Task AClosedVacancyStoresNoFiles()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        string token = await LinkAsync(provider);

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            Vacancy vacancy = await seed.Vacancies.FirstAsync(row => row.Id == _vacancyId);
            vacancy.Status = VacancyStatus.Closed;
            await seed.SaveChangesAsync();
        }

        Assert.Equal(
            PublicVacancyOutcome.NotAcceptingApplications,
            (await Public(provider).UploadAsync(token, Cv())).Outcome);

        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        Assert.Empty(await read.StoredFiles.AsNoTracking().ToListAsync());
    }

    // ── the expiry date ──

    // Derived from the date rather than from a sweep, so a vacancy that closed last night
    // is refusing applications this morning whether or not a job has run.
    [SkippableFact]
    public async Task AVacancyPastItsClosingDateTakesNoApplications()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        string token = await LinkAsync(provider);

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            Vacancy vacancy = await seed.Vacancies.FirstAsync(row => row.Id == _vacancyId);
            vacancy.ExpiryDate = Today().AddDays(-1);
            await seed.SaveChangesAsync();
        }

        Assert.False((await Public(provider).ReadAsync(token))!.IsAcceptingApplications);
        Assert.Equal(
            PublicVacancyOutcome.NotAcceptingApplications,
            (await Public(provider).ApplyAsync(token, Application())).Outcome);
    }
}
