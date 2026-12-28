using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Organisation;
using Motee.Application.Recruitment;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Domain.Organisation;
using Motee.Domain.Recruitment;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// Internal mobility: the roles staff may apply for, and the applications they make.
//
// Two rules carry the weight. A role has to be both flagged internal and still open —
// offering a filled vacancy wastes somebody's hope, and the flag alone would do that
// the moment recruitment closed it. And who applied for what is narrowed to the
// viewer's reach: an employee quietly applying for another team's role is not something
// their current manager is owed.
[Collection(PostgresCollection.Name)]
public class InternalJobServiceTests(PostgresFixture fixture)
{
    private readonly MovableClock _clock = new(
        new DateTimeOffset(new DateTime(2026, 6, 30, 9, 0, 0, DateTimeKind.Utc)));

    private Guid _tenantId;
    private Guid _engineeringId;
    private Guid _salesId;
    private Guid _adaId;
    private Guid _salesPersonId;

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
            CountryCode = "GB",
        });

        Assert.True(registration.Succeeded, string.Join("; ", registration.Errors));

        _tenantId = registration.TenantId;

        ServiceProvider provider = fixture.BuildProvider(
            services => services.AddSingleton<TimeProvider>(_clock));

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;

        _engineeringId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" }))
            .Department!.Id;

        _salesId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Sales", Code = "SAL" }))
            .Department!.Id;

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            _adaId = Add(seed, "Ada", _engineeringId);
            _salesPersonId = Add(seed, "Chidi", _salesId);

            await seed.SaveChangesAsync();
        }

        return provider;
    }

    private Guid Add(MoteeDbContext seed, string first, Guid departmentId)
    {
        Guid id = Guid.NewGuid();

        seed.Employees.Add(new Employee
        {
            Id = id,
            TenantId = _tenantId,
            FirstName = first,
            LastName = "Okafor",
            Email = $"{first.ToLowerInvariant()}@acme.com",
            DepartmentId = departmentId,
            Status = EmployeeStatus.Active,
            StartDate = new DateOnly(2021, 1, 4),
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

        return id;
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    // The suite's own day, not the wall clock: the clock above is pinned, so a date
    // taken from DateTime.UtcNow would sit months away from what the service reads.
    private DateOnly Today() => DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime);

    private static IInternalJobService Jobs(ServiceProvider provider) =>
        Resolve<IInternalJobService>(provider);

    // An application carrying only a statement, which is what most of these are about.
    private static InternalApplicationRequest Saying(string statement) =>
        new() { Statement = statement };

    private async Task<Guid> VacancyAsync(
        string title = "Staff Engineer",
        bool internalOpen = true,
        VacancyStatus status = VacancyStatus.Approved,
        Guid? departmentId = null,
        DateOnly? expiry = null)
    {
        Guid id = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.Vacancies.Add(new Vacancy
        {
            Id = id,
            TenantId = _tenantId,
            Reference = "REQ-001",
            PositionTitle = title,
            DepartmentId = departmentId ?? _engineeringId,
            EmploymentType = EmploymentType.FullTime,
            Status = status,
            Openings = 1,
            Location = "Lagos",
            JobDescription = "Build the thing.",
            RequiredSkills = ["C#", "Postgres"],

            // The salary band is set deliberately, so the test below can prove it never
            // reaches the board.
            SalaryMin = 9_000_000m,
            SalaryMax = 12_000_000m,
            Currency = "NGN",
            OpenToInternalApplicants = internalOpen,
            ExpiryDate = expiry,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();

        return id;
    }

    // ── the board ───────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task AnApprovedRoleFlaggedInternalIsOnTheBoard()
    {
        ServiceProvider provider = await ArrangeAsync();

        await VacancyAsync();

        InternalJobDto opening = Assert.Single(await Jobs(provider).OpeningsAsync(_adaId));

        Assert.Equal("Staff Engineer", opening.Title);
        Assert.Equal("Engineering", opening.DepartmentName);
        Assert.Equal(["C#", "Postgres"], opening.RequiredSkills);
        Assert.False(opening.AlreadyApplied);
    }

    // The salary band never reaches the board. It is read by the colleagues of whoever
    // currently holds the role, and the band is close enough to their pay to be a
    // disclosure nobody authorised.
    [SkippableFact]
    public async Task TheBoardDoesNotCarryTheSalaryBand()
    {
        ServiceProvider provider = await ArrangeAsync();

        await VacancyAsync();

        InternalJobDto opening = Assert.Single(await Jobs(provider).OpeningsAsync(_adaId));

        // The DTO has no salary member at all, which is the strongest form of this
        // guarantee: there is nothing to forget to redact. Pinned by reflection so
        // adding one later fails here rather than leaking quietly.
        Assert.DoesNotContain(
            "salary",
            string.Join(
                ",",
                typeof(InternalJobDto).GetProperties().Select(property => property.Name)),
            StringComparison.OrdinalIgnoreCase);
    }

    // A role not flagged internal is not on the board, however open it is.
    [SkippableFact]
    public async Task ARoleNotFlaggedInternalIsNotOnTheBoard()
    {
        ServiceProvider provider = await ArrangeAsync();

        await VacancyAsync(internalOpen: false);

        Assert.Empty(await Jobs(provider).OpeningsAsync(_adaId));
    }

    // And one flagged internal but not yet approved is not either. The flag alone
    // would offer a role nobody has signed off.
    [SkippableFact]
    public async Task ARoleNoLongerApprovedIsNotOnTheBoard()
    {
        ServiceProvider provider = await ArrangeAsync();

        await VacancyAsync(status: VacancyStatus.Draft);

        Assert.Empty(await Jobs(provider).OpeningsAsync(_adaId));
    }

    // Advertising a role must not take it off the internal board. Approved alone was
    // the original rule, and it left staff no route in the moment a role went external:
    // applying externally means being a Candidate with an email rather than an employee.
    [SkippableTheory]
    [InlineData(VacancyStatus.Approved)]
    [InlineData(VacancyStatus.Open)]
    [InlineData(VacancyStatus.Interviewing)]
    [InlineData(VacancyStatus.OfferStage)]
    public async Task ARoleStaffMayApplyForIsOnTheBoard(VacancyStatus status)
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await VacancyAsync(status: status);

        Assert.Single(await Jobs(provider).OpeningsAsync(_adaId));
        Assert.True(
            (await Jobs(provider).ApplyAsync(vacancyId, _adaId, null)).Succeeded);
    }

    // Finished or abandoned, and neither is a role to apply for.
    [SkippableTheory]
    [InlineData(VacancyStatus.Draft)]
    [InlineData(VacancyStatus.PendingApproval)]
    [InlineData(VacancyStatus.Filled)]
    [InlineData(VacancyStatus.Closed)]
    [InlineData(VacancyStatus.Cancelled)]
    [InlineData(VacancyStatus.OnHold)]
    public async Task ARoleStaffMayNotApplyForIsNotOnTheBoard(VacancyStatus status)
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await VacancyAsync(status: status);

        Assert.Empty(await Jobs(provider).OpeningsAsync(_adaId));
        Assert.Equal(
            InternalApplicationRefusal.NotOpen,
            (await Jobs(provider).ApplyAsync(vacancyId, _adaId, null)).Refusal);
    }

    // The board narrows in the database and the rule decides in memory. Those are two
    // expressions of one set, and this is what stops them drifting: a status added to
    // the recruiting set later has to be added here too, or this fails rather than the
    // role quietly vanishing from the board.
    [SkippableFact]
    public void EveryRecruitingStatusIsOpenToStaff()
    {
        Assert.All(
            Enum.GetValues<VacancyStatus>().Where(Vacancies.IsRecruiting),
            status => Assert.True(
                InternalApplications.IsOpenToStaff(status), status.ToString()));
    }

    // A vacancy closes by its own date rather than by a status change, so the board
    // has to read the date. Reading the status alone leaves a role whose closing date
    // passed still sitting on the board with a working Apply button.
    [SkippableFact]
    public async Task ARolePastItsClosingDateIsNotOnTheBoard()
    {
        ServiceProvider provider = await ArrangeAsync();

        await VacancyAsync(expiry: Today().AddDays(-1));

        Assert.Empty(await Jobs(provider).OpeningsAsync(_adaId));
    }

    // The closing date is the last day, not the day before it.
    [SkippableFact]
    public async Task ARoleClosingTodayIsStillOnTheBoard()
    {
        ServiceProvider provider = await ArrangeAsync();

        await VacancyAsync(expiry: Today());

        Assert.Single(await Jobs(provider).OpeningsAsync(_adaId));
    }

    // ── applying ────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task AnEmployeeAppliesForARole()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await VacancyAsync();

        InternalApplicationResult applied = await Jobs(provider)
            .ApplyAsync(vacancyId, _adaId, Saying("I have run this team's on-call for a year."));

        Assert.True(applied.Succeeded, applied.Refusal.ToString());
        Assert.Equal(InternalApplicationStatus.Submitted, applied.Application!.Status);
        Assert.Equal("Staff Engineer", applied.Application.Title);
        Assert.True(applied.Application.IsOpen);
    }

    // Once applied, the board says so rather than offering a button that fails.
    [SkippableFact]
    public async Task TheBoardSaysWhenSomebodyHasAlreadyApplied()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await VacancyAsync();

        await Jobs(provider).ApplyAsync(vacancyId, _adaId, null);

        InternalJobDto opening = Assert.Single(await Jobs(provider).OpeningsAsync(_adaId));

        Assert.True(opening.AlreadyApplied);
        Assert.Equal(InternalApplicationStatus.Submitted, opening.MyStatus);

        // And it says nothing of the sort to a colleague who has not applied.
        InternalJobDto theirs = Assert.Single(
            await Jobs(provider).OpeningsAsync(_salesPersonId));

        Assert.False(theirs.AlreadyApplied);
    }

    // Applying twice is not two applications, and a second row would show the same
    // person twice on the shortlist.
    [SkippableFact]
    public async Task ApplyingTwiceIsRefused()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await VacancyAsync();

        Assert.True((await Jobs(provider).ApplyAsync(vacancyId, _adaId, null)).Succeeded);

        InternalApplicationResult again =
            await Jobs(provider).ApplyAsync(vacancyId, _adaId, null);

        Assert.Equal(InternalApplicationRefusal.AlreadyApplied, again.Refusal);
    }

    [SkippableFact]
    public async Task ApplyingForARoleNotOpenInternallyIsRefused()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await VacancyAsync(internalOpen: false);

        InternalApplicationResult applied =
            await Jobs(provider).ApplyAsync(vacancyId, _adaId, null);

        Assert.Equal(InternalApplicationRefusal.NotOpen, applied.Refusal);
    }

    // An external candidate is already refused after the closing date. An employee
    // being accepted on the same vacancy on the same day is the same vacancy giving two
    // answers, and the one it gives staff is the wrong one.
    [SkippableFact]
    public async Task ApplyingAfterTheClosingDateIsRefused()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await VacancyAsync(expiry: Today().AddDays(-1));

        InternalApplicationResult applied =
            await Jobs(provider).ApplyAsync(vacancyId, _adaId, null);

        Assert.Equal(InternalApplicationRefusal.NotOpen, applied.Refusal);
    }

    [SkippableFact]
    public async Task ApplyingOnTheClosingDateItselfIsAllowed()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await VacancyAsync(expiry: Today());

        InternalApplicationResult applied =
            await Jobs(provider).ApplyAsync(vacancyId, _adaId, null);

        Assert.True(applied.Succeeded, applied.Refusal.ToString());
    }

    [SkippableFact]
    public async Task ApplyingForARoleThatDoesNotExistIsNotFound()
    {
        ServiceProvider provider = await ArrangeAsync();

        Assert.Equal(
            InternalJobOutcome.NotFound,
            (await Jobs(provider).ApplyAsync(Guid.NewGuid(), _adaId, null)).Outcome);
    }

    // ── withdrawing ─────────────────────────────────────────────────────────

    // Withdrawn rather than deleted: that they applied and pulled out is a fact, and
    // deleting it would let a third application through with nothing to explain it.
    [SkippableFact]
    public async Task WithdrawingClosesTheApplicationWithoutDeletingIt()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await VacancyAsync();

        Guid applicationId = (await Jobs(provider).ApplyAsync(vacancyId, _adaId, null))
            .Application!.Id;

        InternalApplicationResult withdrawn =
            await Jobs(provider).WithdrawAsync(applicationId, _adaId);

        Assert.True(withdrawn.Succeeded, withdrawn.Refusal.ToString());
        Assert.Equal(InternalApplicationStatus.Withdrawn, withdrawn.Application!.Status);
        Assert.False(withdrawn.Application.IsOpen);

        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        Assert.Equal(1, await read.InternalApplications.CountAsync());
    }

    // And having withdrawn, they may apply again — a change of mind is not barred.
    [SkippableFact]
    public async Task SomebodyWhoWithdrewMayApplyAgain()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await VacancyAsync();

        Guid applicationId = (await Jobs(provider).ApplyAsync(vacancyId, _adaId, null))
            .Application!.Id;

        await Jobs(provider).WithdrawAsync(applicationId, _adaId);

        InternalApplicationResult again =
            await Jobs(provider).ApplyAsync(vacancyId, _adaId, null);

        Assert.True(again.Succeeded, again.Refusal.ToString());
    }

    // A withdrawal somebody else made on their behalf is not a withdrawal.
    [SkippableFact]
    public async Task WithdrawingSomebodyElsesApplicationIsRefused()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await VacancyAsync();

        Guid applicationId = (await Jobs(provider).ApplyAsync(vacancyId, _adaId, null))
            .Application!.Id;

        InternalApplicationResult refused =
            await Jobs(provider).WithdrawAsync(applicationId, _salesPersonId);

        Assert.Equal(InternalApplicationRefusal.NotYours, refused.Refusal);
    }

    [SkippableFact]
    public async Task WithdrawingTwiceIsRefused()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await VacancyAsync();

        Guid applicationId = (await Jobs(provider).ApplyAsync(vacancyId, _adaId, null))
            .Application!.Id;

        Assert.True((await Jobs(provider).WithdrawAsync(applicationId, _adaId)).Succeeded);

        Assert.Equal(
            InternalApplicationRefusal.AlreadyClosed,
            (await Jobs(provider).WithdrawAsync(applicationId, _adaId)).Refusal);
    }

    // ── reading somebody's applications ─────────────────────────────────────

    [SkippableFact]
    public async Task AnEmployeeReadsTheirOwnApplications()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await VacancyAsync();

        await Jobs(provider).ApplyAsync(vacancyId, _adaId, Saying("Keen."));

        IReadOnlyList<InternalApplicationDto>? theirs = await Jobs(provider)
            .ForEmployeeAsync(Viewer.Themselves(_adaId), _adaId);

        InternalApplicationDto application = Assert.Single(theirs!);

        Assert.Equal("Keen.", application.Statement);
        Assert.Equal("Staff Engineer", application.Title);
    }

    // An employee quietly applying for another team's role is not something a colleague
    // is owed.
    [SkippableFact]
    public async Task AnEmployeeCannotReadAColleaguesApplications()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await VacancyAsync();

        await Jobs(provider).ApplyAsync(vacancyId, _salesPersonId, null);

        Assert.Null(await Jobs(provider)
            .ForEmployeeAsync(Viewer.Themselves(_adaId), _salesPersonId));
    }

    [SkippableFact]
    public async Task AnUnknownEmployeeIsNotFound()
    {
        ServiceProvider provider = await ArrangeAsync();

        Assert.Null(
            await Jobs(provider).ForEmployeeAsync(Viewer.Everything, Guid.NewGuid()));
    }

    // ── staff reach the pipeline ────────────────────────────────────────────
    //
    // An internal application was a row in a table nothing else read. CandidateId sat
    // on it and was never filled, four of the six statuses were unreachable because no
    // code path set them, and the three decision columns were never written — so an
    // employee applied, and there was no screen anybody could action it from and no
    // state it could ever move to.
    //
    // Fixed by making staff candidates rather than by building a second pipeline beside
    // the real one. One shortlist, one set of stages, one place HR works.

    [SkippableFact]
    public async Task ApplyingPutsTheEmployeeInTheApplicantsList()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await VacancyAsync();

        InternalApplicationResult applied = await Jobs(provider)
            .ApplyAsync(vacancyId, _adaId, Saying("I have run this team's on-call for a year."));

        Assert.True(applied.Succeeded, applied.Outcome.ToString());
        Assert.NotNull(applied.Application!.CandidateId);

        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        Candidate candidate = await read.Candidates
            .FirstAsync(row => row.Id == applied.Application.CandidateId);

        Assert.Equal(vacancyId, candidate.VacancyId);
        Assert.Equal(CandidateStage.Applicants, candidate.Stage);

        // Where they came from, in the same field an external applicant uses.
        Assert.Equal("internal", candidate.Source);

        // Their own details, so HR is not looking at a blank row.
        Assert.Equal("ada@acme.com", candidate.Email);
    }

    // The employee-facing status is a summary of the candidate's progress rather than a
    // second source of truth, so moving the candidate moves it.
    //
    // Only as far as Interview here: the pipeline refuses Interviewed without a
    // scorecard and Hired without an offer, by design. The whole mapping is covered in
    // InternalApplicationStatusTests, where it is a pure function and needs no fixture.
    [SkippableFact]
    public async Task TheApplicationFollowsTheCandidate()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await VacancyAsync();

        Guid candidateId = (await Jobs(provider).ApplyAsync(vacancyId, _adaId, null))
            .Application!.CandidateId!.Value;

        Assert.True((await Candidates(provider)
            .MoveAsync(candidateId, CandidateStage.Interview)).Succeeded);

        Assert.Equal(InternalApplicationStatus.UnderReview, await StatusAsync(_adaId));
    }

    [SkippableFact]
    public async Task RejectingTheCandidateRejectsTheApplication()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await VacancyAsync();

        Guid candidateId = (await Jobs(provider).ApplyAsync(vacancyId, _adaId, null))
            .Application!.CandidateId!.Value;

        Assert.True((await Candidates(provider)
            .RejectAsync(candidateId, "Stronger field this round.")).Succeeded);

        Assert.Equal(InternalApplicationStatus.Rejected, await StatusAsync(_adaId));
    }

    // Withdrawing is the applicant's own decision and outranks the mirror. Somebody who
    // pulled out must not be shown as rejected because HR tidied the shortlist after.
    [SkippableFact]
    public async Task WithdrawingSurvivesALaterRejection()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await VacancyAsync();

        InternalApplicationResult applied = await Jobs(provider)
            .ApplyAsync(vacancyId, _adaId, null);

        Guid candidateId = applied.Application!.CandidateId!.Value;

        Assert.True((await Jobs(provider)
            .WithdrawAsync(applied.Application.Id, _adaId)).Succeeded);

        await Candidates(provider).RejectAsync(candidateId, "Withdrew.");

        Assert.Equal(InternalApplicationStatus.Withdrawn, await StatusAsync(_adaId));
    }

    // Re-applying after pulling out is a second application against the same shortlist
    // row, because the candidate is deliberately reused. The mirror then had two to
    // choose from and no rule for choosing: landing on the old withdrawn one it saw a
    // withdrawal it must not overwrite and returned having written nothing, so the live
    // application sat at "Submitted" however far the hiring team moved them.
    [SkippableFact]
    public async Task TheMirrorFollowsTheLiveApplicationAfterAReapply()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await VacancyAsync();

        InternalApplicationResult first = await Jobs(provider)
            .ApplyAsync(vacancyId, _adaId, null);

        Guid candidateId = first.Application!.CandidateId!.Value;

        Assert.True((await Jobs(provider)
            .WithdrawAsync(first.Application.Id, _adaId)).Succeeded);

        InternalApplicationResult again = await Jobs(provider)
            .ApplyAsync(vacancyId, _adaId, null);

        Assert.True((await Candidates(provider)
            .MoveAsync(candidateId, CandidateStage.Interview)).Succeeded);

        Assert.Equal(
            InternalApplicationStatus.UnderReview,
            await StatusOfAsync(again.Application!.Id));

        // And the withdrawal is still a withdrawal. It is a fact about what they did,
        // not a slot to be reused by the next round.
        Assert.Equal(
            InternalApplicationStatus.Withdrawn,
            await StatusOfAsync(first.Application.Id));
    }

    // Re-applying after a refusal used to be accepted and then go nowhere.
    //
    // The shortlist row is reused, and a rejected candidate does not move — restoring one
    // is a separate, deliberate act by design. So the second application was live, sat
    // against a rejected candidate, and the hiring team could not advance it without
    // first noticing a card that looked closed. Nothing told them.
    //
    // Applying again now restores the card, which is the decision taken: the applicant has
    // asked to be considered afresh, and that is what the first stage means. The refusal
    // is not erased — it stays on the application that carried it.
    [SkippableFact]
    public async Task ReapplyingAfterARefusalPutsTheCandidateBackInTheRunning()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await VacancyAsync();

        InternalApplicationResult first = await Jobs(provider)
            .ApplyAsync(vacancyId, _adaId, null);

        Guid candidateId = first.Application!.CandidateId!.Value;

        Assert.True((await Candidates(provider)
            .RejectAsync(candidateId, "Stronger field this round.")).Succeeded);

        InternalApplicationResult again = await Jobs(provider)
            .ApplyAsync(vacancyId, _adaId, null);

        Assert.True(again.Succeeded, again.Refusal.ToString());

        // Accepted, and the same shortlist row as before.
        Assert.Equal(candidateId, again.Application!.CandidateId);

        // Which the hiring team can now act on.
        Assert.Equal(
            MoveRefusal.None,
            (await Candidates(provider)
                .MoveAsync(candidateId, CandidateStage.Interview)).Refusal);

        // And the refusal is still on the application it was made against.
        Assert.Equal(
            InternalApplicationStatus.Rejected,
            await StatusOfAsync(first.Application.Id));
    }

    // Somebody who already applied through the public form is one person, not two rows
    // on the same shortlist.
    [SkippableFact]
    public async Task AnExistingCandidateOnThatVacancyIsReused()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await VacancyAsync();
        Guid existing = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.Candidates.Add(new Candidate
            {
                Id = existing,
                TenantId = _tenantId,
                VacancyId = vacancyId,
                FirstName = "Ada",
                LastName = "Okafor",
                Email = "ada@acme.com",
                Source = "careers-page",
                AppliedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });

            await seed.SaveChangesAsync();
        }

        InternalApplicationResult applied = await Jobs(provider)
            .ApplyAsync(vacancyId, _adaId, null);

        Assert.Equal(existing, applied.Application!.CandidateId);

        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        Assert.Equal(
            1,
            await read.Candidates.CountAsync(row => row.VacancyId == vacancyId));
    }

    private static ICandidateService Candidates(ServiceProvider provider) =>
        provider.CreateScope().ServiceProvider.GetRequiredService<ICandidateService>();

    // ── withdrawing reaches the hiring side ─────────────────────────────────

    // Mirroring ran one way. The board wrote onto the application and nothing wrote back,
    // so pulling out changed what the employee saw and nothing the hiring team saw: the
    // candidate stayed on the shortlist as Active and interviews went on being arranged.
    [SkippableFact]
    public async Task WithdrawingTakesThemOffTheShortlist()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await VacancyAsync();

        InternalApplicationResult applied = await Jobs(provider)
            .ApplyAsync(vacancyId, _adaId, null);

        Guid candidateId = applied.Application!.CandidateId!.Value;

        Assert.True((await Jobs(provider)
            .WithdrawAsync(applied.Application.Id, _adaId)).Succeeded);

        Assert.Equal(CandidateStatus.Withdrawn, await CandidateStatusAsync(candidateId));
    }

    // Withdrawn is not a rejection, and the funnel must not read it as one: a company
    // whose figures file everybody who took another job as a screening failure is being
    // told its own hiring is worse than it is.
    [SkippableFact]
    public async Task SomebodyWhoWithdrewCannotBeMovedOrInterviewed()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await VacancyAsync();

        InternalApplicationResult applied = await Jobs(provider)
            .ApplyAsync(vacancyId, _adaId, null);

        Guid candidateId = applied.Application!.CandidateId!.Value;

        await Jobs(provider).WithdrawAsync(applied.Application.Id, _adaId);

        CandidateResult moved = await Candidates(provider)
            .MoveAsync(candidateId, CandidateStage.Interview);

        Assert.Equal(MoveRefusal.Withdrawn, moved.Refusal);
    }

    // The hiring team's decision outranks a later withdrawal. Somebody rejected who then
    // pulls out is a rejection, and overwriting it would lose whose decision ended it.
    [SkippableFact]
    public async Task WithdrawingAfterARejectionLeavesTheRejectionStanding()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await VacancyAsync();

        InternalApplicationResult applied = await Jobs(provider)
            .ApplyAsync(vacancyId, _adaId, null);

        Guid candidateId = applied.Application!.CandidateId!.Value;

        Assert.True((await Candidates(provider)
            .RejectAsync(candidateId, "Not enough depth on the platform side."))
            .Succeeded);

        await Jobs(provider).WithdrawAsync(applied.Application.Id, _adaId);

        Assert.Equal(CandidateStatus.Rejected, await CandidateStatusAsync(candidateId));
    }

    // ── applying again ──────────────────────────────────────────────────────

    // The shortlist row is reused on purpose — one person, one card — which meant a
    // re-application landed on a card the hiring team had already closed. After a
    // rejection the candidate stayed Rejected, so every move was refused and the new
    // application was invisible on the board.
    [SkippableFact]
    public async Task ApplyingAgainPutsThemBackInTheRunningAtTheFirstStage()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await VacancyAsync();

        InternalApplicationResult first = await Jobs(provider)
            .ApplyAsync(vacancyId, _adaId, null);

        Guid candidateId = first.Application!.CandidateId!.Value;

        await Jobs(provider).WithdrawAsync(first.Application.Id, _adaId);

        InternalApplicationResult second = await Jobs(provider)
            .ApplyAsync(vacancyId, _adaId, Saying("Circumstances changed."));

        Assert.True(second.Succeeded, second.Outcome.ToString());

        await using (MoteeDbContext read = fixture.CreateContext(_tenantId))
        {
            Candidate candidate = await read.Candidates
                .FirstAsync(row => row.Id == candidateId);

            Assert.Equal(CandidateStatus.Active, candidate.Status);
            Assert.Equal(CandidateStage.Applicants, candidate.Stage);
        }

        // The first application keeps its own status: restoring the card does not erase
        // what happened to the application that carried the earlier decision.
        Assert.Equal(
            InternalApplicationStatus.Withdrawn,
            await StatusOfAsync(first.Application.Id));
    }

    // A hiring team looking at a reused card could not tell a first application from a
    // third. The count and the date say so without a second screen.
    [SkippableFact]
    public async Task AReappliedApplicationSaysHowManyTimesTheyHaveApplied()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await VacancyAsync();

        InternalApplicationResult first = await Jobs(provider)
            .ApplyAsync(vacancyId, _adaId, null);

        Assert.Equal(1, first.Application!.ApplicationCount);

        await Jobs(provider).WithdrawAsync(first.Application.Id, _adaId);

        _clock.Advance(TimeSpan.FromDays(3));

        InternalApplicationResult second = await Jobs(provider)
            .ApplyAsync(vacancyId, _adaId, Saying("Circumstances changed."));

        Assert.Equal(2, second.Application!.ApplicationCount);
        Assert.Equal(second.Application.SubmittedAt, second.Application.LatestApplicationAt);
    }

    // ── the company's own questions ──────────────────────────────────────────
    //
    // The same form an outside applicant fills in, because it is the same form. A
    // colleague applying for a role answers the questions HR wrote for it, and the rule
    // that checks their answers is the one the careers link uses — two readings of one
    // form would disagree the first time anybody edited either.

    [SkippableFact]
    public async Task TheFormHrBuiltIsOnTheBoard()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await VacancyAsync();

        await FormAsync(
            vacancyId,
            new ApplicationFormField
            {
                Id = "notice",
                Type = FormFieldType.ShortText,
                Label = "Notice period in your current team",
                Required = true,
            });

        InternalJobDto job = Assert.Single(await Jobs(provider).OpeningsAsync(_adaId));

        ApplicationFormField asked = Assert.Single(job.ApplicationForm!);

        Assert.Equal("Notice period in your current team", asked.Label);
        Assert.True(asked.Required);
    }

    [SkippableFact]
    public async Task AColleaguesAnswersLandOnTheirCandidateRecord()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await VacancyAsync();

        await FormAsync(
            vacancyId,
            new ApplicationFormField
            {
                Id = "notice",
                Type = FormFieldType.ShortText,
                Label = "Notice period",
                Required = true,
            },
            new ApplicationFormField
            {
                Id = "stack",
                Type = FormFieldType.Checkboxes,
                Label = "Which of these have you shipped?",
                Options = ["C#", "Go", "Rust"],
            });

        InternalApplicationResult applied = await Jobs(provider).ApplyAsync(
            vacancyId,
            _adaId,
            new InternalApplicationRequest
            {
                Statement = "I have been covering this work already.",
                Answers =
                [
                    new PublicApplicationAnswerRequest
                    {
                        FieldId = "notice",
                        Value = "One month",
                    },
                    new PublicApplicationAnswerRequest
                    {
                        FieldId = "stack",
                        Values = ["C#", "Rust"],
                    },
                ],
            });

        Assert.True(applied.Succeeded, applied.Refusal.ToString());

        List<ApplicationAnswer> answers =
            [.. await AnswersAsync(applied.Application!.CandidateId!.Value)];

        Assert.Equal(2, answers.Count);
        Assert.Equal("Notice period", answers[0].Label);
        Assert.Equal("One month", answers[0].Value);
        Assert.Equal(["C#", "Rust"], answers[1].Values);
    }

    [SkippableFact]
    public async Task ARequiredQuestionLeftBlankRefusesTheApplication()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await VacancyAsync();

        await FormAsync(
            vacancyId,
            new ApplicationFormField
            {
                Id = "notice",
                Type = FormFieldType.ShortText,
                Label = "Notice period",
                Required = true,
            });

        InternalApplicationResult refused = await Jobs(provider)
            .ApplyAsync(vacancyId, _adaId, Saying("Keen."));

        Assert.Equal(InternalApplicationRefusal.AnswerRefused, refused.Refusal);
        Assert.Contains("Notice period", refused.Reason!, StringComparison.Ordinal);

        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        Assert.Empty(await read.InternalApplications.ToListAsync());
    }

    // A role with no questions still takes an application. Most roles have none, and the
    // form is an addition to the statement rather than a replacement for it.
    [SkippableFact]
    public async Task ARoleWithNoQuestionsStillTakesAnApplication()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await VacancyAsync();

        InternalApplicationResult applied = await Jobs(provider)
            .ApplyAsync(vacancyId, _adaId, Saying("Keen."));

        Assert.True(applied.Succeeded, applied.Refusal.ToString());
        Assert.Empty(await AnswersAsync(applied.Application!.CandidateId!.Value));
    }

    // HR reads the board, not the internal application. The card is reused when somebody
    // re-applies — one person, one shortlist entry — which meant a card that had been
    // rejected and come back looked exactly like one nobody had ever decided on. These
    // two fields are what tells them apart, and they were only on the employee's own view.
    [SkippableFact]
    public async Task HrsBoardSaysHowManyTimesSomebodyHasApplied()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await VacancyAsync();

        InternalApplicationResult first = await Jobs(provider)
            .ApplyAsync(vacancyId, _adaId, Saying("First go."));

        Guid candidateId = first.Application!.CandidateId!.Value;

        CandidateDto once = (await Resolve<ICandidateService>(provider)
            .GetAsync(candidateId))!;

        Assert.Equal(1, once.ApplicationCount);

        await Jobs(provider).WithdrawAsync(first.Application.Id, _adaId);

        _clock.Advance(TimeSpan.FromDays(3));

        await Jobs(provider).ApplyAsync(vacancyId, _adaId, Saying("Circumstances changed."));

        CandidateDto twice = (await Resolve<ICandidateService>(provider)
            .GetAsync(candidateId))!;

        Assert.Equal(2, twice.ApplicationCount);
        Assert.Equal(_clock.GetUtcNow(), twice.LatestApplicationAt);
    }

    // An outside applicant has no internal application behind them at all, and that is
    // not the same as having applied zero times.
    [SkippableFact]
    public async Task AnOutsideApplicantCountsAsHavingAppliedOnce()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await VacancyAsync();
        Guid candidateId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.Candidates.Add(new Candidate
            {
                Id = candidateId,
                TenantId = _tenantId,
                VacancyId = vacancyId,
                FirstName = "Bola",
                LastName = "Adeyemi",
                Email = "bola@example.com",
                AppliedAt = _clock.GetUtcNow(),
                UpdatedAt = _clock.GetUtcNow(),
            });

            await seed.SaveChangesAsync();
        }

        CandidateDto card = (await Resolve<ICandidateService>(provider)
            .GetAsync(candidateId))!;

        Assert.Equal(1, card.ApplicationCount);
        Assert.Equal(card.AppliedAt, card.LatestApplicationAt);
    }

    // ── the files an application names ───────────────────────────────────────
    //
    // A file reference is a read grant. The public link checks a file came from that
    // link; a colleague has a session, so the question here is whether they uploaded it
    // themselves — which is what stops one employee attaching another's medical note to
    // their own application by naming its id.

    [SkippableFact]
    public async Task AColleagueCanAttachTheirOwnCvAndItKeepsItsName()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await VacancyAsync();
        Guid userId = await AccountAsync(_adaId);
        Guid fileId = await FileAsync(userId, "ada-cv.pdf");

        await FormAsync(
            vacancyId,
            new ApplicationFormField
            {
                Id = "portfolio",
                Type = FormFieldType.File,
                Label = "Portfolio",
                Required = true,
            });

        InternalApplicationResult applied = await Jobs(provider).ApplyAsync(
            vacancyId,
            _adaId,
            new InternalApplicationRequest
            {
                CvFileId = fileId,
                Answers =
                [
                    new PublicApplicationAnswerRequest
                    {
                        FieldId = "portfolio",
                        Value = fileId.ToString(),
                    },
                ],
            });

        Assert.True(applied.Succeeded, applied.Refusal.ToString());

        // The name, not the guid. Only the CV was ever looked up before, so a file
        // answering one of HR's own questions reached the shortlist as a bare id.
        ApplicationAnswer answer =
            Assert.Single(await AnswersAsync(applied.Application!.CandidateId!.Value));

        Assert.Equal("ada-cv.pdf", answer.FileName);
    }

    [SkippableFact]
    public async Task AnApplicationCannotNameSomebodyElsesFile()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await VacancyAsync();
        await AccountAsync(_adaId);

        // Uploaded by a colleague, named by Ada.
        Guid theirUserId = await AccountAsync(_salesPersonId);
        Guid theirFile = await FileAsync(theirUserId, "chidi-fit-note.pdf");

        InternalApplicationResult refused = await Jobs(provider).ApplyAsync(
            vacancyId, _adaId, new InternalApplicationRequest { CvFileId = theirFile });

        Assert.Equal(InternalApplicationRefusal.UnknownFile, refused.Refusal);

        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        Assert.Empty(await read.InternalApplications.ToListAsync());
    }

    [SkippableFact]
    public async Task AnApplicationCannotNameAFileThatDoesNotExist()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await VacancyAsync();
        await AccountAsync(_adaId);

        InternalApplicationResult refused = await Jobs(provider).ApplyAsync(
            vacancyId, _adaId, new InternalApplicationRequest { CvFileId = Guid.NewGuid() });

        Assert.Equal(InternalApplicationRefusal.UnknownFile, refused.Refusal);
    }

    private async Task<Guid> AccountAsync(Guid employeeId)
    {
        Guid userId = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.Users.Add(new Motee.Infrastructure.Identity.ApplicationUser
        {
            Id = userId,
            Email = $"{userId:N}@acme.com",
            UserName = $"{userId:N}@acme.com",
            NormalizedEmail = $"{userId:N}@ACME.COM",
            NormalizedUserName = $"{userId:N}@ACME.COM",
            SecurityStamp = Guid.NewGuid().ToString(),
            FirstName = "Staff",
            LastName = "Member",
        });

        seed.TenantMemberships.Add(new Motee.Domain.Tenants.TenantMembership
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            UserId = userId,
            EmployeeId = employeeId,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();

        return userId;
    }

    private async Task<Guid> FileAsync(Guid uploadedByUserId, string name)
    {
        Guid id = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.StoredFiles.Add(new Motee.Domain.Files.StoredFile
        {
            Id = id,
            TenantId = _tenantId,
            Purpose = Motee.Domain.Files.FilePurpose.CandidateDocument,
            FileName = name,
            ContentType = "application/pdf",
            SizeBytes = 2048,
            StorageKey = $"{_tenantId:N}/candidates/{id:N}.pdf",
            UploadedByUserId = uploadedByUserId,
            UploadedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();

        return id;
    }

    private async Task FormAsync(Guid vacancyId, params ApplicationFormField[] fields)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        Vacancy vacancy = await seed.Vacancies.FirstAsync(row => row.Id == vacancyId);

        vacancy.ApplicationForm = [.. fields];

        await seed.SaveChangesAsync();
    }

    private async Task<IReadOnlyList<ApplicationAnswer>> AnswersAsync(Guid candidateId)
    {
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        return (await read.Candidates.AsNoTracking()
            .FirstAsync(row => row.Id == candidateId)).Answers;
    }

    private async Task<CandidateStatus> CandidateStatusAsync(Guid candidateId)
    {
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        return (await read.Candidates.FirstAsync(row => row.Id == candidateId)).Status;
    }

    private async Task<InternalApplicationStatus> StatusAsync(Guid employeeId)
    {
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        return (await read.InternalApplications
            .FirstAsync(row => row.EmployeeId == employeeId)).Status;
    }

    // By application rather than by person, for the cases that deliberately have two.
    private async Task<InternalApplicationStatus> StatusOfAsync(Guid applicationId)
    {
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        return (await read.InternalApplications
            .FirstAsync(row => row.Id == applicationId)).Status;
    }
}
