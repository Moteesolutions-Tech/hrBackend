using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Documents;
using Motee.Application.Employees;
using Motee.Application.Organisation;
using Motee.Application.Recruitment;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Domain.Files;
using Motee.Domain.Organisation;
using Motee.Domain.Recruitment;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// What crosses the line between recruitment and onboarding.
//
// The handoff itself is covered in RecruitmentServiceTests: a hire becomes a
// pending employee with an onboarding record. This file is about the two
// things that handoff left behind.
//
// The first is who starts it. Accepting an offer hires somebody, and then
// nothing happened until a recruiter remembered to press a second button —
// which is a week of the new joiner's notice period spent waiting on an
// administrative step nobody is told about. Companies that want it automatic
// can now say so, and it stays off for everybody else because starting
// onboarding sends the person an email.
//
// The second is what it carries. The employee record was being created from
// the candidate's name and the vacancy's title, and everything else the
// company already held about them — what they agreed to be paid, their phone
// number, where the role is, their CV, their signed offer letter — was left in
// the recruitment module for somebody to retype.
[Collection(PostgresCollection.Name)]
public class RecruitmentHandoffTests(PostgresFixture fixture)
{
    private static readonly DateOnly Today = new(2026, 6, 15);

    private readonly MovableClock _clock = new(
        new DateTimeOffset(Today.ToDateTime(new TimeOnly(9, 0)), TimeSpan.Zero));

    private Guid _tenantId;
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

        ServiceProvider provider = fixture.BuildProvider(
            services => services.AddSingleton<TimeProvider>(_clock));

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;

        _departmentId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" }))
            .Department!.Id;

        _managerId = (await Resolve<IEmployeeService>(provider).CreateAsync(new EmployeeRequest
        {
            FirstName = "Cara",
            LastName = "Okafor",
            Email = "cara@acme.com",
            Phone = "08012345678",
            JobTitle = "Engineer",
            DepartmentId = _departmentId,
            EmploymentType = EmploymentType.FullTime,
            Status = EmployeeStatus.Active,
        })).Employee!.Id;

        return provider;
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static ICandidateService Candidates(ServiceProvider provider) =>
        Resolve<ICandidateService>(provider);

    private VacancyRequest Vacancy(Guid? departmentId = null, string? location = "Lagos") => new()
    {
        PositionTitle = "Senior Engineer",
        DepartmentId = departmentId ?? _departmentId,
        HiringManagerId = _managerId,
        EmploymentType = EmploymentType.FullTime,
        Location = location,
        Openings = 1,
        JobDescription = "Build and run the platform.",
    };

    private async Task<Guid> OpenAsync(ServiceProvider provider, VacancyRequest? request = null)
    {
        IVacancyService vacancies = Resolve<IVacancyService>(provider);

        VacancyResult created = await vacancies.CreateAsync(request ?? Vacancy());

        Assert.True(created.Succeeded, created.Outcome.ToString());

        VacancyResult published = await vacancies.PublishAsync(created.Vacancy!.Id);

        Assert.True(published.Succeeded, published.Outcome.ToString());

        return published.Vacancy!.Id;
    }

    private static async Task<Guid> ApplyAsync(
        ServiceProvider provider,
        Guid vacancyId,
        Guid? cvFileId = null,
        Guid? coverLetterFileId = null)
    {
        CandidateResult applied = await Candidates(provider).CreateAsync(new CandidateRequest
        {
            VacancyId = vacancyId,
            FirstName = "Chidi",
            LastName = "Eze",
            Email = "chidi@example.com",
            Phone = "08098765432",
            Source = "linkedin",
            CvFileId = cvFileId,
            CoverLetterFileId = coverLetterFileId,
        });

        Assert.True(applied.Succeeded, applied.Outcome.ToString());

        return applied.Candidate!.Id;
    }

    private static Task<CandidateResult> ScoreAsync(ServiceProvider provider, Guid candidateId) =>
        Candidates(provider).ScoreAsync(candidateId, new ScorecardRequest
        {
            Criteria = [new ScorecardCriterion { Label = "Technical", Score = 4 }],
            Recommendation = ScorecardRecommendation.Yes,
        });

    // Scoring carries them to Interviewed and accepting carries them to Hired,
    // so the acceptance is the whole hire.
    private static async Task<CandidateResult> AcceptAsync(
        ServiceProvider provider,
        Guid candidateId,
        OfferRequest? offer = null)
    {
        await ScoreAsync(provider, candidateId);

        ICandidateService candidates = Candidates(provider);

        CandidateResult sent = await candidates.SendOfferAsync(
            candidateId,
            offer ?? new OfferRequest { Salary = 7_000_000m });

        Assert.True(sent.Succeeded, sent.Outcome.ToString());

        return await candidates.RespondToOfferAsync(
            candidateId,
            sent.Candidate!.Offers[^1].Id,
            new OfferResponseRequest { Status = OfferStatus.Accepted });
    }

    private static async Task AutoOnboardAsync(ServiceProvider provider, bool on)
    {
        RecruitmentSettingsDto saved = await Resolve<IRecruitmentSettingsService>(provider)
            .SaveAsync(new RecruitmentSettingsRequest { AutoOnboardOnAccept = on });

        Assert.Equal(on, saved.AutoOnboardOnAccept);
    }

    // Read from the row, not the DTO: these are the columns the handoff
    // writes, and reading them back through a projection would only prove the
    // projection.
    private async Task<Employee> StoredEmployeeAsync(Guid employeeId)
    {
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        return await read.Employees.FirstOrDefaultAsync(
                employee => employee.Id == employeeId)
            ?? throw new InvalidOperationException("The employee was not created.");
    }

    private async Task<Guid> StoredFileAsync(string fileName)
    {
        Guid id = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.StoredFiles.Add(new StoredFile
        {
            Id = id,
            TenantId = _tenantId,
            Purpose = FilePurpose.CompanyDocument,
            FileName = fileName,
            ContentType = "application/pdf",
            SizeBytes = 2048,
            StorageKey = $"documents/{id}",
            UploadedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();

        return id;
    }

    // ── who starts onboarding ───────────────────────────────────────────────

    // Off, and off without a row having to exist — which is every company
    // until one opens the setting. A missing row is not a missing answer.
    [SkippableFact]
    public async Task AutoOnboardIsOffBeforeAnybodyHasOpenedTheSetting()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.False(
            (await Resolve<IRecruitmentSettingsService>(provider).GetAsync())
            .AutoOnboardOnAccept);
    }

    [SkippableFact]
    public async Task TurningAutoOnboardOnIsRemembered()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await AutoOnboardAsync(provider, on: true);

        Assert.True(
            (await Resolve<IRecruitmentSettingsService>(provider).GetAsync())
            .AutoOnboardOnAccept);

        // And off again, because the row now exists and the second save takes
        // the other path.
        await AutoOnboardAsync(provider, on: false);

        Assert.False(
            (await Resolve<IRecruitmentSettingsService>(provider).GetAsync())
            .AutoOnboardOnAccept);
    }

    // Starting onboarding emails the person. A company that has not asked for
    // that must not have it happen because somebody accepted an offer.
    [SkippableFact]
    public async Task AcceptingAnOfferDoesNotStartOnboardingByItself()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid chidi = await ApplyAsync(provider, await OpenAsync(provider));

        CandidateResult accepted = await AcceptAsync(provider, chidi);

        Assert.True(accepted.Succeeded, accepted.Outcome.ToString());
        Assert.Equal(CandidateStage.Hired, accepted.Candidate!.Stage);

        // Not false: nothing was attempted, which is a different answer from
        // attempted and refused.
        Assert.Null(accepted.Candidate.OnboardingStarted);
        Assert.Null(accepted.Candidate.CreatedEmployeeId);
    }

    [SkippableFact]
    public async Task AcceptingAnOfferStartsOnboardingWhenTheCompanyAsksForIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await AutoOnboardAsync(provider, on: true);

        Guid chidi = await ApplyAsync(provider, await OpenAsync(provider));

        CandidateResult accepted = await AcceptAsync(provider, chidi);

        Assert.True(accepted.Succeeded, accepted.Outcome.ToString());
        Assert.True(accepted.Candidate!.OnboardingStarted);
        Assert.Null(accepted.Candidate.OnboardingRefusal);

        // The employee is on the same response, so the screen can go straight
        // to their record instead of asking again for an id it just made.
        Assert.NotNull(accepted.Candidate.CreatedEmployeeId);

        EmployeeDto employee = (await Resolve<IEmployeeService>(provider)
            .GetAsync(accepted.Candidate.CreatedEmployeeId!.Value))!;

        Assert.Equal("chidi@example.com", employee.Email);
        Assert.Equal(EmployeeStatus.Pending, employee.Status);
    }

    // The hire is a person's decision and it stands. A vacancy with no
    // department is an administrative problem on the company's side, and
    // rolling the acceptance back over it would un-hire somebody who has
    // already said yes.
    [SkippableFact]
    public async Task AHireStandsEvenWhenOnboardingCannotStart()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await AutoOnboardAsync(provider, on: true);

        Guid chidi = await ApplyAsync(
            provider,
            await OpenAsync(provider, Vacancy() with { DepartmentId = null }));

        CandidateResult accepted = await AcceptAsync(provider, chidi);

        Assert.True(accepted.Succeeded, accepted.Outcome.ToString());
        Assert.Equal(CandidateStage.Hired, accepted.Candidate!.Stage);

        // Attempted and refused, with the reason on the response so the screen
        // can say which one thing to fix.
        Assert.False(accepted.Candidate.OnboardingStarted);
        Assert.Equal(
            CandidateOutcome.DepartmentRequired.ToString(),
            accepted.Candidate.OnboardingRefusal);

        Assert.Null(accepted.Candidate.CreatedEmployeeId);

        // And the offer stands too, so fixing the department and handing them
        // over by hand is all that is left to do.
        Assert.Equal(OfferStatus.Accepted, accepted.Candidate.Offers[^1].Status);
    }

    // The button is still on the stage table. Pressing it after the automatic
    // handover already ran would duplicate a real person.
    [SkippableFact]
    public async Task TheHandoverIsNotRepeatedAfterItRanOnAcceptance()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await AutoOnboardAsync(provider, on: true);

        Guid chidi = await ApplyAsync(provider, await OpenAsync(provider));

        await AcceptAsync(provider, chidi);

        Assert.Equal(
            CandidateOutcome.AlreadyOnboarding,
            (await Candidates(provider).SendToOnboardingAsync(chidi)).Outcome);
    }

    // ── what the handoff carries ────────────────────────────────────────────

    [SkippableFact]
    public async Task TheEmployeeCarriesTheSalaryTheyAgreedTo()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid chidi = await ApplyAsync(provider, await OpenAsync(provider));

        await AcceptAsync(provider, chidi, new OfferRequest
        {
            Salary = 8_400_000m,
            Currency = "NGN",
            StartDate = new DateOnly(2026, 9, 14),
        });

        Guid employeeId = (await Candidates(provider).SendToOnboardingAsync(chidi))
            .Candidate!.CreatedEmployeeId!.Value;

        Employee employee = await StoredEmployeeAsync(employeeId);

        Assert.Equal(8_400_000m, employee.StartingSalary);
        Assert.Equal("NGN", employee.StartingSalaryCurrency);
    }

    [SkippableFact]
    public async Task TheEmployeeCarriesTheirPhoneAndWhereTheRoleIs()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid chidi = await ApplyAsync(
            provider,
            await OpenAsync(provider, Vacancy(location: "Yaba, Lagos")));

        await AcceptAsync(provider, chidi);

        Guid employeeId = (await Candidates(provider).SendToOnboardingAsync(chidi))
            .Candidate!.CreatedEmployeeId!.Value;

        EmployeeDto employee = (await Resolve<IEmployeeService>(provider).GetAsync(employeeId))!;

        Assert.Equal("08098765432", employee.Phone);
        Assert.Equal("Yaba, Lagos", employee.WorkLocation);
    }

    // The address the company issues, which is not the one they applied from —
    // and the one they applied from stays, because it is how they are reached
    // before they have an account.
    [SkippableFact]
    public async Task AWorkAddressIsRecordedWhenOneIsIssued()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid chidi = await ApplyAsync(provider, await OpenAsync(provider));

        await AcceptAsync(provider, chidi);

        Guid employeeId = (await Candidates(provider)
            .SendToOnboardingAsync(chidi, workEmail: "chidi.eze@acme.com"))
            .Candidate!.CreatedEmployeeId!.Value;

        Employee employee = await StoredEmployeeAsync(employeeId);

        Assert.Equal("chidi.eze@acme.com", employee.WorkEmail);
        Assert.Equal("chidi@example.com", employee.Email);
    }

    // Their application follows them. Three files the company already holds,
    // filed by reference rather than copied, so there is one set of bytes and
    // deleting the candidate's CV does not leave the employee's pointing at
    // nothing it can name.
    [SkippableFact]
    public async Task TheirApplicationFollowsThemIntoTheirDrawer()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid cv = await StoredFileAsync("chidi-cv.pdf");
        Guid coverLetter = await StoredFileAsync("chidi-cover-letter.pdf");
        Guid offerLetter = await StoredFileAsync("chidi-offer.pdf");

        Guid chidi = await ApplyAsync(
            provider, await OpenAsync(provider), cvFileId: cv, coverLetterFileId: coverLetter);

        await AcceptAsync(provider, chidi, new OfferRequest
        {
            Salary = 7_000_000m,
            AttachmentFileId = offerLetter,
        });

        Guid employeeId = (await Candidates(provider).SendToOnboardingAsync(chidi))
            .Candidate!.CreatedEmployeeId!.Value;

        IReadOnlyList<DocumentDto> filed = (await Resolve<IDocumentService>(provider)
            .ForEmployeeAsync(Viewer.Everything, employeeId))!;

        Assert.Equal(
            ["Cover letter", "CV", "Offer letter"],
            filed.Select(document => document.Name).Order());

        // By reference: the version points at the file that was uploaded during
        // recruitment, with nothing copied.
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        List<Guid> pointedAt = read.DocumentVersions
            .Where(version => filed.Select(document => document.Id).Contains(version.DocumentId))
            .Select(version => version.StoredFileId)
            .ToList();

        Assert.Equal(new List<Guid> { cv, coverLetter, offerLetter }.Order(), pointedAt.Order());
    }

    // Nothing to carry is not a failure. Most applications arrive with no
    // attachments at all.
    [SkippableFact]
    public async Task AHireWithNothingAttachedStillGetsADrawer()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid chidi = await ApplyAsync(provider, await OpenAsync(provider));

        await AcceptAsync(provider, chidi);

        CandidateResult handed = await Candidates(provider).SendToOnboardingAsync(chidi);

        Assert.True(handed.Succeeded, handed.Outcome.ToString());

        Assert.Empty((await Resolve<IDocumentService>(provider)
            .ForEmployeeAsync(Viewer.Everything, handed.Candidate!.CreatedEmployeeId!.Value))!);
    }
}
