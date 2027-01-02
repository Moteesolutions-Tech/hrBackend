using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Employees;
using Motee.Application.Onboarding;
using Motee.Application.Organisation;
using Motee.Application.Recruitment;
using Motee.Domain.Employees;
using Motee.Domain.Organisation;
using Motee.Domain.Recruitment;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// Hiring, end to end: a vacancy, the people who apply to it, and the gates
// between them.
//
// Written before the services. The clock is pinned because expiry, "days in
// stage" and the reference number are all date arithmetic.
[Collection(PostgresCollection.Name)]
public class RecruitmentServiceTests(PostgresFixture fixture)
{
    private static readonly DateOnly Today = new(2026, 6, 15);

    private readonly MovableClock _clock = new(
        new DateTimeOffset(Today.ToDateTime(new TimeOnly(9, 0)), TimeSpan.Zero));

    private Guid _tenantId;
    private Guid _departmentId;
    private Guid _managerId;
    private Guid _recruiterId;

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

        _managerId = await HireAsync(provider, "Cara", "cara@acme.com");
        _recruiterId = await HireAsync(provider, "Bola", "bola@acme.com", _managerId);

        return provider;
    }

    private async Task<Guid> HireAsync(
        ServiceProvider provider,
        string first,
        string email,
        Guid? managerId = null)
    {
        EmployeeResult hired = await Resolve<IEmployeeService>(provider)
            .CreateAsync(new EmployeeRequest
            {
                FirstName = first,
                LastName = "Okafor",
                Email = email,
                Phone = "08012345678",
                JobTitle = "Engineer",
                DepartmentId = _departmentId,
                EmploymentType = EmploymentType.FullTime,
                Status = EmployeeStatus.Active,
                ManagerId = managerId,
            });

        Assert.True(hired.Succeeded, hired.Outcome.ToString());

        return hired.Employee!.Id;
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private VacancyRequest Vacancy(
        int openings = 1,
        DateOnly? expiryDate = null,
        IReadOnlyList<CandidateStage>? stages = null,
        bool? openToInternalApplicants = null) => new()
        {
            PositionTitle = "Senior Engineer",
            DepartmentId = _departmentId,
            HiringManagerId = _managerId,
            RecruiterId = _recruiterId,
            EmploymentType = EmploymentType.FullTime,
            Location = "Lagos",
            Openings = openings,
            SalaryMin = 6_000_000m,
            SalaryMax = 9_000_000m,
            JobDescription = "Build and run the platform.",
            RequiredSkills = ["C#", "Postgres"],
            ExpiryDate = expiryDate,
            OpenToInternalApplicants = openToInternalApplicants,
            Stages = stages,
        };

    // A published vacancy, which is the starting point for everything about
    // candidates — an unpublished one takes no applications at all.
    private async Task<Guid> OpenAsync(
        ServiceProvider provider, VacancyRequest? request = null)
    {
        IVacancyService vacancies = Resolve<IVacancyService>(provider);

        VacancyResult created = await vacancies.CreateAsync(request ?? Vacancy());

        Assert.True(created.Succeeded, created.Outcome.ToString());

        VacancyResult published = await vacancies.PublishAsync(created.Vacancy!.Id);

        Assert.True(published.Succeeded, published.Outcome.ToString());

        return published.Vacancy!.Id;
    }

    private static CandidateRequest Applicant(Guid vacancyId, string first = "Chidi") => new()
    {
        VacancyId = vacancyId,
        FirstName = first,
        LastName = "Eze",
        Email = $"{first.ToLowerInvariant()}@example.com",
        Phone = "08098765432",
        Source = "linkedin",
        Skills = ["C#"],
    };

    private static async Task<Guid> ApplyAsync(
        ServiceProvider provider, Guid vacancyId, string first = "Chidi")
    {
        CandidateResult result = await Resolve<ICandidateService>(provider)
            .CreateAsync(Applicant(vacancyId, first));

        Assert.True(result.Succeeded, result.Outcome.ToString());

        return result.Candidate!.Id;
    }

    // ── vacancies ───────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task ANewVacancyIsADraftWithNoReferenceYet()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        VacancyDto created = (await Resolve<IVacancyService>(provider)
            .CreateAsync(Vacancy())).Vacancy!;

        Assert.Equal(VacancyStatus.Draft, created.Status);
        Assert.Null(created.Reference);
        Assert.False(created.IsAcceptingApplications);
    }

    // Issued on publication and never reissued, because it is quoted in emails
    // and to agencies.
    [SkippableFact]
    public async Task PublishingIssuesAReferenceOnceAndOnlyOnce()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IVacancyService vacancies = Resolve<IVacancyService>(provider);
        Guid id = await OpenAsync(provider);

        string reference = (await vacancies.GetAsync(id))!.Reference!;

        Assert.StartsWith("REQ-2026-", reference, StringComparison.Ordinal);

        await vacancies.HoldAsync(id);
        await vacancies.ResumeAsync(id);

        Assert.Equal(reference, (await vacancies.GetAsync(id))!.Reference);
    }

    // Resume lands on Open, the same place Publish lands, so it answers the same
    // question about the closing date. Otherwise a role comes off hold reading Open
    // and accepting nothing, which is the status appearing to lie.
    [SkippableFact]
    public async Task AVacancyPastItsClosingDateCannotComeOffHold()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IVacancyService vacancies = Resolve<IVacancyService>(provider);
        Guid id = await OpenAsync(provider, Vacancy(expiryDate: Today.AddDays(3)));

        Assert.True((await vacancies.HoldAsync(id)).Succeeded);

        _clock.Advance(TimeSpan.FromDays(5));

        Assert.Equal(
            VacancyOutcome.ExpiryBeforeToday, (await vacancies.ResumeAsync(id)).Outcome);

        // And still on hold, rather than half-moved.
        Assert.Equal(VacancyStatus.OnHold, (await vacancies.GetAsync(id))!.Status);
    }

    [SkippableFact]
    public async Task AVacancyWithinItsClosingDateStillComesOffHold()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IVacancyService vacancies = Resolve<IVacancyService>(provider);
        Guid id = await OpenAsync(provider, Vacancy(expiryDate: Today.AddDays(30)));

        Assert.True((await vacancies.HoldAsync(id)).Succeeded);
        Assert.True((await vacancies.ResumeAsync(id)).Succeeded);
    }

    // The flag existed on the row and on no request or response, so nothing could set
    // it and the internal jobs board was permanently empty.
    [SkippableFact]
    public async Task ARoleCanBeOpenedToInternalApplicants()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IVacancyService vacancies = Resolve<IVacancyService>(provider);

        VacancyResult created =
            await vacancies.CreateAsync(Vacancy(openToInternalApplicants: true));

        Assert.True(created.Succeeded, created.Outcome.ToString());
        Assert.True(created.Vacancy!.OpenToInternalApplicants);
        Assert.True((await vacancies.GetAsync(created.Vacancy.Id))!
            .OpenToInternalApplicants);
    }

    [SkippableFact]
    public async Task ARoleIsNotOpenToInternalApplicantsUnlessAsked()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        VacancyResult created =
            await Resolve<IVacancyService>(provider).CreateAsync(Vacancy());

        Assert.False(created.Vacancy!.OpenToInternalApplicants);
    }

    // An edit that does not mention the flag leaves it alone. The fields beside it are
    // the role's description, where omitting one means clearing it; this one decides
    // whether staff see the role at all, and a title fix must not take it off the board.
    [SkippableFact]
    public async Task EditingARoleWithoutMentioningTheFlagLeavesItOnTheBoard()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IVacancyService vacancies = Resolve<IVacancyService>(provider);

        Guid id = (await vacancies.CreateAsync(
            Vacancy(openToInternalApplicants: true))).Vacancy!.Id;

        Assert.True((await vacancies.UpdateAsync(id, Vacancy())).Succeeded);
        Assert.True((await vacancies.GetAsync(id))!.OpenToInternalApplicants);

        // And it can still be taken off deliberately.
        Assert.True((await vacancies.UpdateAsync(
            id, Vacancy(openToInternalApplicants: false))).Succeeded);
        Assert.False((await vacancies.GetAsync(id))!.OpenToInternalApplicants);
    }

    [SkippableFact]
    public async Task APublishedVacancyTakesApplications()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        VacancyDto open = (await Resolve<IVacancyService>(provider)
            .GetAsync(await OpenAsync(provider)))!;

        Assert.Equal(VacancyStatus.Open, open.Status);
        Assert.True(open.IsAcceptingApplications);
        Assert.NotNull(open.PublishedAt);
    }

    // Returned rather than enforced, so the screen shows the whole list at
    // once instead of one problem per attempt.
    [SkippableFact]
    public async Task TheWarningsSayWhatIsMissingBeforeItGoesLive()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IVacancyService vacancies = Resolve<IVacancyService>(provider);

        Guid id = (await vacancies.CreateAsync(Vacancy() with
        {
            HiringManagerId = null,
            JobDescription = null,
            SalaryMin = null,
            SalaryMax = null,
        })).Vacancy!.Id;

        IReadOnlyList<PublishWarningDto> warnings = await vacancies.WarningsAsync(id);

        Assert.Contains(
            warnings, warning => warning.Field == "Hiring manager" && warning.IsBlocking);
        Assert.Contains(
            warnings, warning => warning.Field == "Job description" && warning.IsBlocking);

        // Advisory: it attracts the wrong applicants rather than wasting
        // everybody's time.
        Assert.Contains(warnings, warning => warning.Field == "Salary" && !warning.IsBlocking);
    }

    [SkippableFact]
    public async Task AVacancyNobodyOwnsCannotBePublished()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IVacancyService vacancies = Resolve<IVacancyService>(provider);

        Guid id = (await vacancies.CreateAsync(Vacancy() with { HiringManagerId = null }))
            .Vacancy!.Id;

        Assert.Equal(
            VacancyOutcome.HiringManagerRequired, (await vacancies.PublishAsync(id)).Outcome);
    }

    [SkippableFact]
    public async Task AVacancyWithNothingToReadCannotBePublished()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IVacancyService vacancies = Resolve<IVacancyService>(provider);

        Guid id = (await vacancies.CreateAsync(Vacancy() with { JobDescription = "  " }))
            .Vacancy!.Id;

        Assert.Equal(
            VacancyOutcome.JobDescriptionRequired,
            (await vacancies.PublishAsync(id)).Outcome);
    }

    [SkippableFact]
    public async Task AnInvertedSalaryRangeIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            VacancyOutcome.SalaryRangeInverted,
            (await Resolve<IVacancyService>(provider).CreateAsync(
                Vacancy() with { SalaryMin = 9_000_000m, SalaryMax = 6_000_000m })).Outcome);
    }

    // Derived from the date, so it is right with no job having run.
    [SkippableFact]
    public async Task AVacancyPastItsClosingDateStopsTakingApplications()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await OpenAsync(provider, Vacancy(expiryDate: Today.AddDays(1)));

        Assert.True((await Resolve<IVacancyService>(provider).GetAsync(id))!
            .IsAcceptingApplications);

        _clock.Advance(TimeSpan.FromDays(2));

        VacancyDto expired = (await Resolve<IVacancyService>(provider).GetAsync(id))!;

        Assert.True(expired.HasExpired);
        Assert.False(expired.IsAcceptingApplications);

        Assert.Equal(
            CandidateOutcome.NotAcceptingApplications,
            (await Resolve<ICandidateService>(provider).CreateAsync(Applicant(id))).Outcome);
    }

    // ── rating ──────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task ACandidateCanBeScored()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await OpenAsync(provider);

        CandidateResult created = await Resolve<ICandidateService>(provider)
            .CreateAsync(Applicant(id) with { Rating = 4 });

        Assert.True(created.Succeeded, created.Outcome.ToString());
        Assert.Equal(4, created.Candidate!.Rating);
    }

    // Null, not zero. An application nobody has assessed would otherwise sit at the
    // bottom of every ranking, which is the opposite of what it means.
    [SkippableFact]
    public async Task AnUnscoredCandidateHasNoRating()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await OpenAsync(provider);

        CandidateResult created = await Resolve<ICandidateService>(provider)
            .CreateAsync(Applicant(id));

        Assert.True(created.Succeeded, created.Outcome.ToString());
        Assert.Null(created.Candidate!.Rating);
    }

    // Refused rather than clamped. A 9 is somebody's mistake, and quietly storing 5
    // would skew the rating distribution with nothing on the record to show why.
    [SkippableTheory]
    [InlineData(0)]
    [InlineData(6)]
    [InlineData(-1)]
    [InlineData(99)]
    public async Task ARatingOutsideTheScaleIsRefused(int rating)
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await OpenAsync(provider);

        Assert.Equal(
            CandidateOutcome.RatingOutOfRange,
            (await Resolve<ICandidateService>(provider)
                .CreateAsync(Applicant(id) with { Rating = rating })).Outcome);
    }

    // Closing keeps the funnel. Deleting would take the applicants with it.
    [SkippableFact]
    public async Task AVacancyPeopleHaveAppliedToCannotBeDeleted()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await OpenAsync(provider);

        await ApplyAsync(provider, id);

        Assert.Equal(
            VacancyOutcome.HasCandidates,
            await Resolve<IVacancyService>(provider).DeleteAsync(id));
    }

    [SkippableFact]
    public async Task AVacancyOnHoldCannotBeHeldAgain()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IVacancyService vacancies = Resolve<IVacancyService>(provider);
        Guid id = await OpenAsync(provider);

        Assert.True((await vacancies.HoldAsync(id)).Succeeded);
        Assert.Equal(
            VacancyOutcome.NotInThatState, (await vacancies.HoldAsync(id)).Outcome);
    }

    // ── the derived badge ───────────────────────────────────────────────────

    [SkippableFact]
    public async Task TheVacancyBadgeFollowsItsPipeline()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IVacancyService vacancies = Resolve<IVacancyService>(provider);
        ICandidateService candidates = Resolve<ICandidateService>(provider);

        Guid id = await OpenAsync(provider);
        Guid chidi = await ApplyAsync(provider, id);

        Assert.Equal(VacancyStatus.Open, (await vacancies.GetAsync(id))!.Status);

        await candidates.MoveAsync(chidi, CandidateStage.Interview);

        Assert.Equal(VacancyStatus.Interviewing, (await vacancies.GetAsync(id))!.Status);

        await ScoreAsync(provider, chidi);
        await candidates.MoveAsync(chidi, CandidateStage.Interviewed);
        await candidates.MoveAsync(chidi, CandidateStage.Offer);

        Assert.Equal(VacancyStatus.OfferStage, (await vacancies.GetAsync(id))!.Status);

        await AcceptAsync(provider, chidi);
        await candidates.MoveAsync(chidi, CandidateStage.Hired);

        Assert.Equal(VacancyStatus.Filled, (await vacancies.GetAsync(id))!.Status);
    }

    [SkippableFact]
    public async Task ThePipelineCountsAreCountedRatherThanStored()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await OpenAsync(provider, Vacancy(openings: 2));
        Guid chidi = await ApplyAsync(provider, id);

        await ApplyAsync(provider, id, "Dupe");
        await Resolve<ICandidateService>(provider).RejectAsync(chidi, "Not enough experience.");

        PipelineCountsDto pipeline =
            (await Resolve<IVacancyService>(provider).GetAsync(id))!.Pipeline;

        Assert.Equal(2, pipeline.Openings);
        Assert.Equal(0, pipeline.Hired);
        Assert.Equal(2, pipeline.Remaining);
        Assert.Equal(1, pipeline.Active);
        Assert.Equal(1, pipeline.Rejected);
        Assert.Equal(2, pipeline.ByStage[CandidateStage.Applicants]);
    }

    // ── the funnel and the clock on a hire ──────────────────────────────────

    // The board and the funnel are different questions, and the screen was drawing the
    // funnel from the board. A role whose one candidate has reached Offer has an empty
    // Interview column and has still interviewed somebody.
    [SkippableFact]
    public async Task TheBoardCountsWhoIsThereNowAndTheFunnelCountsWhoGotThere()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ICandidateService candidates = Resolve<ICandidateService>(provider);

        Guid id = await OpenAsync(provider);
        Guid chidi = await ApplyAsync(provider, id);

        await candidates.MoveAsync(chidi, CandidateStage.Interview);
        await ScoreAsync(provider, chidi);
        await candidates.MoveAsync(chidi, CandidateStage.Interviewed);
        await candidates.MoveAsync(chidi, CandidateStage.Offer);

        PipelineCountsDto pipeline =
            (await Resolve<IVacancyService>(provider).GetAsync(id))!.Pipeline;

        Assert.Equal(0, pipeline.ByStage[CandidateStage.Interview]);
        Assert.Equal(1, pipeline.ByStage[CandidateStage.Offer]);

        Assert.Equal(1, pipeline.Reached[CandidateStage.Applicants]);
        Assert.Equal(1, pipeline.Reached[CandidateStage.Interview]);
        Assert.Equal(1, pipeline.Reached[CandidateStage.Interviewed]);
        Assert.Equal(1, pipeline.Reached[CandidateStage.Offer]);
        Assert.Equal(0, pipeline.Reached[CandidateStage.Hired]);
    }

    // A rejected candidate keeps the stage they got to, which is the decision the funnel
    // leans on — "rejected at offer" and "rejected on sight" stay apart.
    [SkippableFact]
    public async Task SomebodyTurnedDownAtInterviewStillCountsAsHavingInterviewed()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ICandidateService candidates = Resolve<ICandidateService>(provider);

        Guid id = await OpenAsync(provider);
        Guid chidi = await ApplyAsync(provider, id);

        await ApplyAsync(provider, id, "Dupe");
        await candidates.MoveAsync(chidi, CandidateStage.Interview);
        await candidates.RejectAsync(chidi, "Not enough experience.");

        PipelineCountsDto pipeline =
            (await Resolve<IVacancyService>(provider).GetAsync(id))!.Pipeline;

        Assert.Equal(2, pipeline.Reached[CandidateStage.Applicants]);
        Assert.Equal(1, pipeline.Reached[CandidateStage.Interview]);
    }

    // A stage the role does not run is not a step anybody dropped out at.
    [SkippableFact]
    public async Task TheFunnelOnlyHasTheStepsTheRoleRuns()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await OpenAsync(provider, Vacancy(stages:
            [CandidateStage.Applicants, CandidateStage.Offer, CandidateStage.Hired]));

        await ApplyAsync(provider, id);

        PipelineCountsDto pipeline =
            (await Resolve<IVacancyService>(provider).GetAsync(id))!.Pipeline;

        Assert.DoesNotContain(CandidateStage.Interview, pipeline.Reached.Keys);
        Assert.Equal(1, pipeline.Reached[CandidateStage.Applicants]);
    }

    [SkippableFact]
    public async Task TimeToFillRunsFromPublishingToTheOfferBeingAccepted()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ICandidateService candidates = Resolve<ICandidateService>(provider);

        Guid id = await OpenAsync(provider);
        Guid chidi = await ApplyAsync(provider, id);

        _clock.Advance(TimeSpan.FromDays(30));

        await candidates.MoveAsync(chidi, CandidateStage.Interview);
        await ScoreAsync(provider, chidi);
        await candidates.MoveAsync(chidi, CandidateStage.Interviewed);
        await candidates.MoveAsync(chidi, CandidateStage.Offer);
        await AcceptAsync(provider, chidi);

        PipelineCountsDto pipeline =
            (await Resolve<IVacancyService>(provider).GetAsync(id))!.Pipeline;

        Assert.Equal(30, pipeline.DaysToFill);
        Assert.Equal(30, pipeline.DaysToFirstOffer);
        Assert.Equal(30, pipeline.DaysOpen);
    }

    // Null, not zero: a role still out has no time-to-fill yet, and zero would drag an
    // average down towards the roles nobody has filled. Its age still reports.
    [SkippableFact]
    public async Task ARoleNobodyHasAcceptedReportsItsAgeAndNoTimeToFill()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await OpenAsync(provider);
        await ApplyAsync(provider, id);

        _clock.Advance(TimeSpan.FromDays(12));

        PipelineCountsDto pipeline =
            (await Resolve<IVacancyService>(provider).GetAsync(id))!.Pipeline;

        Assert.Null(pipeline.DaysToFill);
        Assert.Null(pipeline.DaysToFirstOffer);
        Assert.Equal(12, pipeline.DaysOpen);
    }

    // ── candidates ──────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task AnApplicantStartsInTheApplicantsStageOwnedByTheRecruiter()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await OpenAsync(provider);

        CandidateDto applicant = (await Resolve<ICandidateService>(provider)
            .CreateAsync(Applicant(id))).Candidate!;

        Assert.Equal(CandidateStage.Applicants, applicant.Stage);
        Assert.Equal(CandidateStatus.Active, applicant.Status);

        // Not nobody. An unowned applicant is one nobody is answerable for.
        Assert.Equal(_recruiterId, applicant.OwnerEmployeeId);
        Assert.Equal("Bola Okafor", applicant.OwnerName);
    }

    // Their first application is the one carrying the history.
    [SkippableFact]
    public async Task TheSamePersonCannotApplyTwiceToOneVacancy()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await OpenAsync(provider);

        await ApplyAsync(provider, id);

        Assert.Equal(
            CandidateOutcome.AlreadyApplied,
            (await Resolve<ICandidateService>(provider).CreateAsync(Applicant(id))).Outcome);
    }

    [SkippableFact]
    public async Task TheSamePersonMayApplyToADifferentVacancy()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid first = await OpenAsync(provider);
        Guid second = await OpenAsync(
            provider, Vacancy() with { PositionTitle = "Staff Engineer" });

        await ApplyAsync(provider, first);

        Assert.True((await Resolve<ICandidateService>(provider)
            .CreateAsync(Applicant(second))).Succeeded);
    }

    [SkippableFact]
    public async Task AnUnpublishedVacancyTakesNoApplications()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await Resolve<IVacancyService>(provider).CreateAsync(Vacancy()))
            .Vacancy!.Id;

        Assert.Equal(
            CandidateOutcome.NotAcceptingApplications,
            (await Resolve<ICandidateService>(provider).CreateAsync(Applicant(id))).Outcome);
    }

    // The refusal reaches the board as a reason rather than as a snap-back.
    [SkippableFact]
    public async Task TheBoardCanAskWhetherAMoveWouldBeAllowed()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ICandidateService candidates = Resolve<ICandidateService>(provider);
        Guid chidi = await ApplyAsync(provider, await OpenAsync(provider));

        Assert.Equal(
            MoveRefusal.None, await candidates.CanMoveAsync(chidi, CandidateStage.Interview));
        Assert.Equal(
            MoveRefusal.SkipsAStage,
            await candidates.CanMoveAsync(chidi, CandidateStage.Interviewed));
    }

    [SkippableFact]
    public async Task ARefusedMoveSaysWhichGateStoppedIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ICandidateService candidates = Resolve<ICandidateService>(provider);
        Guid chidi = await ApplyAsync(provider, await OpenAsync(provider));

        await candidates.MoveAsync(chidi, CandidateStage.Interview);

        CandidateResult refused = await candidates.MoveAsync(chidi, CandidateStage.Interviewed);

        Assert.Equal(CandidateOutcome.MoveRefused, refused.Outcome);
        Assert.Equal(MoveRefusal.NotScored, refused.Refusal);
    }

    // The number that says somebody has gone quiet.
    [SkippableFact]
    public async Task HowLongSomebodyHasSatWhereTheyAreIsReported()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ICandidateService candidates = Resolve<ICandidateService>(provider);
        Guid chidi = await ApplyAsync(provider, await OpenAsync(provider));

        _clock.Advance(TimeSpan.FromDays(9));

        Assert.Equal(9, (await candidates.GetAsync(chidi))!.DaysInStage);

        await candidates.MoveAsync(chidi, CandidateStage.Interview);

        Assert.Equal(0, (await candidates.GetAsync(chidi))!.DaysInStage);
    }

    // Rejection keeps the stage, so "rejected at offer" and "rejected on sight"
    // stay different facts and the funnel survives.
    [SkippableFact]
    public async Task RejectionKeepsTheStageTheyReached()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ICandidateService candidates = Resolve<ICandidateService>(provider);
        Guid chidi = await ApplyAsync(provider, await OpenAsync(provider));

        await candidates.MoveAsync(chidi, CandidateStage.Interview);

        CandidateDto rejected =
            (await candidates.RejectAsync(chidi, "Withdrew.")).Candidate!;

        Assert.Equal(CandidateStatus.Rejected, rejected.Status);
        Assert.Equal(CandidateStage.Interview, rejected.Stage);
        Assert.Equal("Withdrew.", rejected.RejectionReason);
        Assert.NotNull(rejected.RejectedAt);
    }

    [SkippableFact]
    public async Task ARejectionNeedsAReason()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid chidi = await ApplyAsync(provider, await OpenAsync(provider));

        Assert.Equal(
            CandidateOutcome.ReasonRequired,
            (await Resolve<ICandidateService>(provider).RejectAsync(chidi, "   ")).Outcome);
    }

    [SkippableFact]
    public async Task RestoringPutsThemBackWhereTheyWere()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ICandidateService candidates = Resolve<ICandidateService>(provider);
        Guid chidi = await ApplyAsync(provider, await OpenAsync(provider));

        await candidates.MoveAsync(chidi, CandidateStage.Interview);
        await candidates.RejectAsync(chidi, "Changed our minds.");

        CandidateDto restored = (await candidates.RestoreAsync(chidi)).Candidate!;

        Assert.Equal(CandidateStatus.Active, restored.Status);
        Assert.Equal(CandidateStage.Interview, restored.Stage);
        Assert.Null(restored.RejectionReason);
    }

    // ── evidence ────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task AScoreIsTheAverageOfItsLines()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ICandidateService candidates = Resolve<ICandidateService>(provider);
        Guid chidi = await ApplyAsync(provider, await OpenAsync(provider));

        CandidateDto scored = (await candidates.ScoreAsync(chidi, new ScorecardRequest
        {
            Criteria =
            [
                new ScorecardCriterion { Label = "Technical", Score = 4 },
                new ScorecardCriterion { Label = "Communication", Score = 3 },
            ],
            Recommendation = ScorecardRecommendation.Yes,
        })).Candidate!;

        Assert.Equal(3.5m, Assert.Single(scored.Scorecards).Overall);
        Assert.Equal(3.5m, scored.Score);
    }

    [SkippableFact]
    public async Task AScorecardWithNoLinesIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid chidi = await ApplyAsync(provider, await OpenAsync(provider));

        Assert.Equal(
            CandidateOutcome.CriteriaRequired,
            (await Resolve<ICandidateService>(provider)
                .ScoreAsync(chidi, new ScorecardRequest { Criteria = [] })).Outcome);
    }

    [SkippableFact]
    public async Task AScoreOutsideOneToFiveIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid chidi = await ApplyAsync(provider, await OpenAsync(provider));

        Assert.Equal(
            CandidateOutcome.ScoreOutOfRange,
            (await Resolve<ICandidateService>(provider).ScoreAsync(chidi, new ScorecardRequest
            {
                Criteria = [new ScorecardCriterion { Label = "Technical", Score = 9 }],
            })).Outcome);
    }

    // Withdraw the first or record its answer. Two live offers is two different
    // numbers the candidate could be holding.
    [SkippableFact]
    public async Task ASecondOfferWhileOneIsUnansweredIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ICandidateService candidates = Resolve<ICandidateService>(provider);
        Guid chidi = await ApplyAsync(provider, await OpenAsync(provider));

        await candidates.SendOfferAsync(chidi, new OfferRequest { Salary = 7_000_000m });

        Assert.Equal(
            CandidateOutcome.OfferOutstanding,
            (await candidates.SendOfferAsync(chidi, new OfferRequest { Salary = 8_000_000m }))
                .Outcome);
    }

    [SkippableFact]
    public async Task AnAnsweredOfferCannotBeAnsweredAgain()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ICandidateService candidates = Resolve<ICandidateService>(provider);
        Guid chidi = await ApplyAsync(provider, await OpenAsync(provider));

        Guid offerId = (await candidates.SendOfferAsync(
            chidi, new OfferRequest { Salary = 7_000_000m })).Candidate!.Offers[0].Id;

        await candidates.RespondToOfferAsync(
            chidi, offerId, new OfferResponseRequest { Status = OfferStatus.Accepted });

        Assert.Equal(
            CandidateOutcome.OfferAlreadyAnswered,
            (await candidates.RespondToOfferAsync(
                chidi, offerId, new OfferResponseRequest { Status = OfferStatus.Rejected }))
                .Outcome);
    }

    // Sent is where an offer starts, not something a candidate can reply.
    [SkippableFact]
    public async Task SentIsNotAnAnswer()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ICandidateService candidates = Resolve<ICandidateService>(provider);
        Guid chidi = await ApplyAsync(provider, await OpenAsync(provider));

        Guid offerId = (await candidates.SendOfferAsync(
            chidi, new OfferRequest { Salary = 7_000_000m })).Candidate!.Offers[0].Id;

        Assert.Equal(
            CandidateOutcome.NotAnAnswer,
            (await candidates.RespondToOfferAsync(
                chidi, offerId, new OfferResponseRequest { Status = OfferStatus.Sent })).Outcome);
    }

    // A role funded for one seat cannot take two.
    [SkippableFact]
    public async Task TheSecondHireAgainstOneOpeningIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await OpenAsync(provider);

        Guid chidi = await ApplyAsync(provider, id);
        Guid dupe = await ApplyAsync(provider, id, "Dupe");

        await HireThemAsync(provider, chidi);

        // The seat is gone, so the acceptance itself is refused. It used to
        // succeed and leave the refusal to a move the recruiter still had to
        // remember to make — which is how a vacancy funded for one came to
        // show two people holding accepted offers.
        await ScoreAsync(provider, dupe);

        CandidateResult refused = await AcceptAsync(provider, dupe, expectAccepted: false);

        Assert.Equal(MoveRefusal.NoOpeningsLeft, refused.Refusal);

        // And nothing was half-written: the offer is still outstanding rather
        // than recorded as accepted by somebody who was never hired.
        CandidateDto? still = await Resolve<ICandidateService>(provider).GetAsync(dupe);

        Assert.Equal(OfferStatus.Sent, still!.Offers[^1].Status);
        Assert.NotEqual(CandidateStage.Hired, still.Stage);
    }

    // ── the action carries the stage ────────────────────────────────────────
    //
    // Every one of these used to need a second call. The recruiter did the
    // thing, then dragged the card to say they had done it, and the board was
    // wrong in between — or they dragged first and were refused for a rule
    // they could not see. Worse, the client sent the pair at the same time, so
    // the move's can-move check could reach the server before the action it
    // was checking for and refuse a move that was about to become legal.
    //
    // One call each now, and the gates are the same ones a drag goes through.

    [SkippableFact]
    public async Task BookingAnInterviewPutsTheCandidateAtTheInterviewStage()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await OpenAsync(provider);
        Guid chidi = await ApplyAsync(provider, id);

        Assert.True((await Resolve<IInterviewService>(provider).ScheduleAsync(
            new InterviewRequest
            {
                CandidateId = chidi,
                Round = "First round",
                ScheduledAt = new DateTimeOffset(
                    Today.AddDays(2).ToDateTime(new TimeOnly(10, 0)), TimeSpan.FromHours(1)),
            })).Succeeded);

        Assert.Equal(
            CandidateStage.Interview,
            (await Resolve<ICandidateService>(provider).GetAsync(chidi))!.Stage);
    }

    [SkippableFact]
    public async Task ScoringAnInterviewPutsTheCandidateAtInterviewed()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ICandidateService candidates = Resolve<ICandidateService>(provider);
        Guid id = await OpenAsync(provider);
        Guid chidi = await ApplyAsync(provider, id);

        await candidates.MoveAsync(chidi, CandidateStage.Interview);

        Assert.True((await ScoreAsync(provider, chidi)).Succeeded);
        Assert.Equal(CandidateStage.Interviewed, (await candidates.GetAsync(chidi))!.Stage);
    }

    // A second panel member writing theirs up is a second opinion, not a
    // second move. Without this the stage would walk on every scorecard.
    [SkippableFact]
    public async Task ASecondScorecardDoesNotMoveThemAgain()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ICandidateService candidates = Resolve<ICandidateService>(provider);
        Guid id = await OpenAsync(provider);
        Guid chidi = await ApplyAsync(provider, id);

        await ScoreAsync(provider, chidi);
        await ScoreAsync(provider, chidi);

        Assert.Equal(CandidateStage.Interviewed, (await candidates.GetAsync(chidi))!.Stage);
    }

    [SkippableFact]
    public async Task SendingAnOfferPutsThemAtOfferAndAcceptingHiresThem()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ICandidateService candidates = Resolve<ICandidateService>(provider);
        Guid id = await OpenAsync(provider);
        Guid chidi = await ApplyAsync(provider, id);

        await ScoreAsync(provider, chidi);

        CandidateResult sent = await candidates.SendOfferAsync(
            chidi, new OfferRequest { Salary = 7_000_000m });

        Assert.True(sent.Succeeded, sent.Outcome.ToString());
        Assert.Equal(CandidateStage.Offer, sent.Candidate!.Stage);

        Assert.True((await candidates.RespondToOfferAsync(
            chidi,
            sent.Candidate.Offers[^1].Id,
            new OfferResponseRequest { Status = OfferStatus.Accepted })).Succeeded);

        Assert.Equal(CandidateStage.Hired, (await candidates.GetAsync(chidi))!.Stage);
    }

    // Left where they are, so a better offer can follow without first
    // resurrecting somebody from a rejection they were never given.
    [SkippableFact]
    public async Task DecliningAnOfferLeavesThemAtOffer()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ICandidateService candidates = Resolve<ICandidateService>(provider);
        Guid id = await OpenAsync(provider);
        Guid chidi = await ApplyAsync(provider, id);

        await ScoreAsync(provider, chidi);

        CandidateResult sent = await candidates.SendOfferAsync(
            chidi, new OfferRequest { Salary = 7_000_000m });

        Assert.True((await candidates.RespondToOfferAsync(
            chidi,
            sent.Candidate!.Offers[^1].Id,
            new OfferResponseRequest { Status = OfferStatus.Rejected })).Succeeded);

        Assert.Equal(CandidateStage.Offer, (await candidates.GetAsync(chidi))!.Stage);
    }

    // The scorecard is still worth keeping — it is why they were turned down.
    // Moving them is not, and the action does not fail over it.
    [SkippableFact]
    public async Task AnActionRecordsAgainstARejectedCandidateWithoutMovingThem()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ICandidateService candidates = Resolve<ICandidateService>(provider);
        Guid id = await OpenAsync(provider);
        Guid chidi = await ApplyAsync(provider, id);

        await candidates.MoveAsync(chidi, CandidateStage.Interview);
        await candidates.RejectAsync(chidi, "Withdrew");

        Assert.True((await ScoreAsync(provider, chidi)).Succeeded);

        CandidateDto? rejected = await candidates.GetAsync(chidi);

        Assert.Equal(CandidateStage.Interview, rejected!.Stage);
        Assert.Equal(CandidateStatus.Rejected, rejected.Status);
    }

    // ── the handoff to onboarding ───────────────────────────────────────────
    //
    // The link the chain was missing. Until this existed, a hire was a card in
    // a column and somebody retyped their details into the employee form.

    [SkippableFact]
    public async Task AHireBecomesAnEmployeeWithAnOnboardingRecord()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await OpenAsync(provider);
        Guid chidi = await ApplyAsync(provider, id);

        await HireThemAsync(provider, chidi);

        CandidateDto handed = (await Resolve<ICandidateService>(provider)
            .SendToOnboardingAsync(chidi)).Candidate!;

        Assert.NotNull(handed.CreatedEmployeeId);

        EmployeeDto employee = (await Resolve<IEmployeeService>(provider)
            .GetAsync(handed.CreatedEmployeeId!.Value))!;

        Assert.Equal("Chidi", employee.FirstName);
        Assert.Equal("chidi@example.com", employee.Email);
        Assert.Equal("Senior Engineer", employee.JobTitle);
        Assert.Equal(_departmentId, employee.DepartmentId);

        // Pending, not active. They have not started, and counting them as
        // headcount the day the offer lands inflates every figure on the
        // dashboard.
        Assert.Equal(EmployeeStatus.Pending, employee.Status);

        // Ensured when the employee is created, so the record is already there
        // rather than this having to make a second one. The other two records
        // belong to the colleagues the fixture hires.
        Assert.Contains(
            (await Resolve<IOnboardingService>(provider).ListAsync(new OnboardingQuery())).Items,
            onboarding => onboarding.EmployeeId == employee.Id);
    }

    // The stage table and the drawer both offer this. Doing it twice would
    // duplicate a real person.
    [SkippableFact]
    public async Task HandingTheSameHireOverTwiceIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ICandidateService candidates = Resolve<ICandidateService>(provider);

        Guid chidi = await ApplyAsync(provider, await OpenAsync(provider));

        await HireThemAsync(provider, chidi);
        await candidates.SendToOnboardingAsync(chidi);

        Assert.Equal(
            CandidateOutcome.AlreadyOnboarding,
            (await candidates.SendToOnboardingAsync(chidi)).Outcome);
    }

    [SkippableFact]
    public async Task SomebodyNotYetHiredCannotBeHandedOver()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ICandidateService candidates = Resolve<ICandidateService>(provider);
        Guid chidi = await ApplyAsync(provider, await OpenAsync(provider));

        await candidates.MoveAsync(chidi, CandidateStage.Interview);

        Assert.Equal(
            CandidateOutcome.NotHired, (await candidates.SendToOnboardingAsync(chidi)).Outcome);
    }

    // The accepted offer's date is what the candidate agreed to; the vacancy's
    // target date is only ever what HR hoped for.
    [SkippableFact]
    public async Task TheStartDateComesFromTheOfferTheyAccepted()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ICandidateService candidates = Resolve<ICandidateService>(provider);

        Guid id = await OpenAsync(
            provider, Vacancy() with { TargetStartDate = new DateOnly(2026, 8, 1) });

        Guid chidi = await ApplyAsync(provider, id);

        await candidates.MoveAsync(chidi, CandidateStage.Interview);
        await ScoreAsync(provider, chidi);
        await candidates.MoveAsync(chidi, CandidateStage.Interviewed);
        await candidates.MoveAsync(chidi, CandidateStage.Offer);

        CandidateResult sent = await candidates.SendOfferAsync(chidi, new OfferRequest
        {
            Salary = 7_000_000m,
            StartDate = new DateOnly(2026, 9, 14),
        });

        await candidates.RespondToOfferAsync(
            chidi,
            sent.Candidate!.Offers[^1].Id,
            new OfferResponseRequest { Status = OfferStatus.Accepted });

        await candidates.MoveAsync(chidi, CandidateStage.Hired);

        Guid employeeId =
            (await candidates.SendToOnboardingAsync(chidi)).Candidate!.CreatedEmployeeId!.Value;

        Assert.Equal(
            new DateOnly(2026, 9, 14),
            (await Resolve<IEmployeeService>(provider).GetAsync(employeeId))!.StartDate);
    }

    // The fix is on the vacancy, not the candidate, so it gets its own answer.
    [SkippableFact]
    public async Task AVacancyWithNoDepartmentCannotHandSomebodyOver()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        ICandidateService candidates = Resolve<ICandidateService>(provider);

        Guid id = await OpenAsync(provider, Vacancy() with { DepartmentId = null });
        Guid chidi = await ApplyAsync(provider, id);

        await HireThemAsync(provider, chidi);

        Assert.Equal(
            CandidateOutcome.DepartmentRequired,
            (await candidates.SendToOnboardingAsync(chidi)).Outcome);
    }

    // Somebody already on the payroll under that address. Reported rather than
    // swallowed, because the two records would be the same person.
    [SkippableFact]
    public async Task AHireWhoAlreadyWorksHereIsReported()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await OpenAsync(provider);

        CandidateResult applied = await Resolve<ICandidateService>(provider)
            .CreateAsync(Applicant(id) with { Email = "cara@acme.com" });

        await HireThemAsync(provider, applied.Candidate!.Id);

        // Resolved fresh, as each HTTP request would be. Holding one instance
        // across the hire would read the candidate out of that scope's change
        // tracker and still see them as an applicant.
        Assert.Equal(
            CandidateOutcome.CouldNotCreateEmployee,
            (await Resolve<ICandidateService>(provider)
                .SendToOnboardingAsync(applied.Candidate!.Id)).Outcome);
    }

    // ── interviews ──────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task AnInterviewFallsBackToTheVacancysStandingPanel()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = await OpenAsync(
            provider, Vacancy() with { InterviewPanel = [_managerId, _recruiterId] });

        Guid chidi = await ApplyAsync(provider, id);

        InterviewDto scheduled = (await Resolve<IInterviewService>(provider)
            .ScheduleAsync(new InterviewRequest
            {
                CandidateId = chidi,
                Round = "First round",
                ScheduledAt = new DateTimeOffset(
                    Today.AddDays(2).ToDateTime(new TimeOnly(10, 0)), TimeSpan.FromHours(1)),
            })).Interview!;

        Assert.Equal(2, scheduled.Panel.Count);
        Assert.Contains("Cara Okafor", scheduled.PanelNames);
        Assert.Equal(InterviewStatus.Scheduled, scheduled.Status);
    }

    // Reported, not refused: the diary is the user's to resolve.
    [SkippableFact]
    public async Task ADoubleBookedInterviewerIsReportedRatherThanRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IInterviewService interviews = Resolve<IInterviewService>(provider);

        Guid id = await OpenAsync(provider);
        Guid chidi = await ApplyAsync(provider, id);
        Guid dupe = await ApplyAsync(provider, id, "Dupe");

        DateTimeOffset slot = new(
            Today.AddDays(2).ToDateTime(new TimeOnly(10, 0)), TimeSpan.FromHours(1));

        await interviews.ScheduleAsync(new InterviewRequest
        {
            CandidateId = chidi,
            Round = "First round",
            ScheduledAt = slot,
            Panel = [_managerId],
        });

        InterviewResult clashing = await interviews.ScheduleAsync(new InterviewRequest
        {
            CandidateId = dupe,
            Round = "First round",

            // Half an hour in, so it overlaps the hour already booked.
            ScheduledAt = slot.AddMinutes(30),
            Panel = [_managerId],
        });

        Assert.True(clashing.Succeeded);
        Assert.Contains("Cara Okafor", clashing.Interview!.Clashes);
    }

    [SkippableFact]
    public async Task SchedulingForSomebodyOutOfTheRunningIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid chidi = await ApplyAsync(provider, await OpenAsync(provider));

        await Resolve<ICandidateService>(provider).RejectAsync(chidi, "Not for us.");

        Assert.Equal(
            InterviewOutcome.CandidateRejected,
            (await Resolve<IInterviewService>(provider).ScheduleAsync(new InterviewRequest
            {
                CandidateId = chidi,
                Round = "First round",
                ScheduledAt = DateTimeOffset.UtcNow.AddDays(2),
            })).Outcome);
    }

    [SkippableFact]
    public async Task ACancelledInterviewCannotBeCompleted()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IInterviewService interviews = Resolve<IInterviewService>(provider);
        Guid chidi = await ApplyAsync(provider, await OpenAsync(provider));

        Guid interviewId = (await interviews.ScheduleAsync(new InterviewRequest
        {
            CandidateId = chidi,
            Round = "First round",
            ScheduledAt = DateTimeOffset.UtcNow.AddDays(2),
        })).Interview!.Id;

        Assert.True((await interviews.CancelAsync(interviewId)).Succeeded);
        Assert.Equal(
            InterviewOutcome.NotScheduled, (await interviews.CompleteAsync(interviewId)).Outcome);
    }

    // ── helpers ─────────────────────────────────────────────────────────────

    private static Task<CandidateResult> ScoreAsync(ServiceProvider provider, Guid candidateId) =>
        Resolve<ICandidateService>(provider).ScoreAsync(candidateId, new ScorecardRequest
        {
            Criteria = [new ScorecardCriterion { Label = "Technical", Score = 4 }],
            Recommendation = ScorecardRecommendation.Yes,
        });

    // Returned rather than only asserted, because accepting can now be refused
    // in its own right: the acceptance is what hires somebody, so a vacancy
    // with no seat left turns the acceptance away rather than letting it
    // succeed and leaving a move to carry the bad news.
    private static async Task<CandidateResult> AcceptAsync(
        ServiceProvider provider, Guid candidateId, bool expectAccepted = true)
    {
        ICandidateService candidates = Resolve<ICandidateService>(provider);

        CandidateResult sent = await candidates.SendOfferAsync(
            candidateId, new OfferRequest { Salary = 7_000_000m });

        Assert.True(sent.Succeeded, sent.Outcome.ToString());

        CandidateResult answered = await candidates.RespondToOfferAsync(
            candidateId,
            sent.Candidate!.Offers[^1].Id,
            new OfferResponseRequest { Status = OfferStatus.Accepted });

        if (expectAccepted)
        {
            Assert.True(answered.Succeeded, answered.Outcome.ToString());
        }

        return answered;
    }

    // Walks somebody the whole way, which is the only way to reach Hired.
    //
    // Two calls, not six. Scoring carries them to Interviewed and accepting
    // carries them to Hired, so the drags that used to sit between the actions
    // are gone — and their absence here is the test that they are not needed.
    private static async Task HireThemAsync(ServiceProvider provider, Guid candidateId)
    {
        await ScoreAsync(provider, candidateId);
        await AcceptAsync(provider, candidateId);

        CandidateDto? hired = await Resolve<ICandidateService>(provider).GetAsync(candidateId);

        Assert.Equal(CandidateStage.Hired, hired!.Stage);
    }
}
